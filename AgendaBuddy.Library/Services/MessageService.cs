using System.Linq;

namespace AgendaBuddy.Library.Services;

public class MessageService(IRepository<MessageEntity> repository) : IMessageService
{
    /// <summary>
    /// The longest body the store will accept. Generous enough for a long explanation, bounded because the
    /// thread view renders every body as wrapped text in a 280pt bubble and nothing else caps it.
    /// </summary>
    public const int MaxBodyLength = 4000;

    /// <summary>The most messages one read returns. A limit above it is clamped to it.</summary>
    public const int MaxReadLimit = 200;

    /// <summary>A thread read with no limit returns this many of its newest messages.</summary>
    public const int DefaultThreadLimit = 100;

    /// <summary>
    /// Sorted explicitly: without it the driver answers in natural order, which happens to be insertion order
    /// until something deletes a document — so a thread rendered "message 1, message 2, message 24, message 9".
    /// </summary>
    private static readonly BsonDocument NewestFirst = new BsonDocument { { "sent_at", -1 }, { "_id", -1 } };

    /// <summary>
    /// <paramref name="requested"/> clamped to 1..<see cref="MaxReadLimit"/>. Zero, negative or absent means
    /// "unspecified" and takes <paramref name="fallback"/>.
    /// </summary>
    public static int ClampLimit(int? requested, int fallback) =>
        requested is null or < 1 ? fallback : Math.Min(requested.Value, MaxReadLimit);

    public async Task SendMessageAsync(MessageEntity message)
    {
        message.Id = ObjectId.GenerateNewId();
        message.ThreadId = ThreadIdFor(message.SenderEmail, message.RecipientEmail);
        await repository.InsertAsync(message);
    }

    public async Task<IEnumerable<MessageEntity>> GetThreadAsync(string senderEmail, string recipientEmail, int? limit = null)
    {
        var filter = new BsonDocument("thread_id", ThreadIdFor(senderEmail, recipientEmail));
        return await NewestAsOldestFirstAsync(filter, ClampLimit(limit, DefaultThreadLimit));
    }

    /// <summary>
    /// Every message the caller is a party to, sent or received.
    /// </summary>
    /// <remarks>
    /// Filtering on <c>recipient_email</c> alone made a conversation the caller STARTED invisible to them:
    /// the client groups this flat list into threads, so a thread with no received message had no rows to
    /// group and the inbox drew its "no messages yet" empty state over a live conversation until the other
    /// side replied. A thread has two participants and both of them own it.
    /// <para>
    /// ⚠️ Bounded to the newest <see cref="MaxReadLimit"/> messages by default. The client derives the thread
    /// list from this flat result, so the cap drops the OLDEST conversations from the list once more than that
    /// many messages exist; an unbounded read was a response, and a database scan, that one busy correspondent
    /// could grow without limit. A server-side per-thread summary is the shape that removes the trade-off.
    /// </para>
    /// </remarks>
    public async Task<IEnumerable<MessageEntity>> GetInboxAsync(string participantEmail, int? limit = null)
    {
        var filter = new BsonDocument("$or", new BsonArray
        {
            new BsonDocument("recipient_email", Emails.Normalize(participantEmail)),
            new BsonDocument("sender_email", Emails.Normalize(participantEmail))
        });
        return await NewestAsOldestFirstAsync(filter, ClampLimit(limit, MaxReadLimit));
    }

    // Capped from the newest end in the database, then returned oldest first, the only order the views render.
    private async Task<IEnumerable<MessageEntity>> NewestAsOldestFirstAsync(BsonDocument filter, int limit)
    {
        var newest = await repository.FindAllAsync(filter, NewestFirst, limit);
        return newest.Reverse().ToList();
    }

    /// <remarks>
    /// A targeted <c>$set</c> (ADR-032), not a read followed by <c>UpdateAsync</c> — which replaces the whole
    /// document and would let a concurrent write to any other field be lost to a read that predated it.
    /// <c>is_read: false</c> is part of the filter rather than a preceding check, so marking an already-read
    /// message writes nothing.
    /// </remarks>
    public async Task MarkReadAsync(string messageId)
    {
        if (!ObjectId.TryParse(messageId, out var objectId)) return;

        await repository.FindOneAndUpdateAsync(
            new BsonDocument { { "_id", objectId }, { "is_read", false } },
            new BsonDocument("$set", new BsonDocument("is_read", true)));
    }

    /// <summary>
    /// Marks every message the counterpart sent in this thread as read, and answers how many changed.
    /// </summary>
    /// <remarks>
    /// One multi-document <c>$set</c>, because opening a thread marks its whole unread set read and the
    /// client used to do that with one HTTP round trip — and one read-then-replace — per message. A thread
    /// with 250 unread messages meant 250 sequential requests behind a spinner.
    /// <para>
    /// <c>sender_email</c> is in the filter, so this only ever clears messages the caller RECEIVED: a sender
    /// marking their own message read is meaningless, and the thread id alone would cover both sides.
    /// </para>
    /// </remarks>
    public async Task<long> MarkThreadReadAsync(string callerEmail, string counterpartEmail) =>
        await repository.UpdateManyAsync(
            new BsonDocument
            {
                { "thread_id", ThreadIdFor(callerEmail, counterpartEmail) },
                { "recipient_email", Emails.Normalize(callerEmail) },
                { "is_read", false }
            },
            new BsonDocument("$set", new BsonDocument("is_read", true)));

    /// <summary>
    /// The id both participants derive for the conversation between them.
    /// </summary>
    /// <remarks>
    /// Sorted, so it is the same string whichever side asks — which is what makes a thread between two other
    /// people unrequestable rather than merely refused. Shared by the write and both reads so they cannot
    /// drift.
    /// </remarks>
    private static string ThreadIdFor(string oneEmail, string otherEmail)
    {
        var participants = new[] { Emails.Normalize(oneEmail), Emails.Normalize(otherEmail) }
            .OrderBy(e => e, StringComparer.Ordinal)
            .ToArray();
        return $"{participants[0]}::{participants[1]}";
    }
}
