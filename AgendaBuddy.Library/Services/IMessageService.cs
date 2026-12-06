namespace AgendaBuddy.Library.Services;

public interface IMessageService
{
    Task SendMessageAsync(MessageEntity message);
    /// <summary>The newest <paramref name="limit"/> messages of the thread, oldest first. Clamped, never rejected.</summary>
    Task<IEnumerable<MessageEntity>> GetThreadAsync(string senderEmail, string recipientEmail, int? limit = null);

    /// <summary>
    /// The newest <paramref name="limit"/> messages <paramref name="participantEmail"/> is a party to — sent as
    /// well as received — oldest first. Clamped, never rejected.
    /// </summary>
    Task<IEnumerable<MessageEntity>> GetInboxAsync(string participantEmail, int? limit = null);
    Task MarkReadAsync(string messageId);

    /// <summary>
    /// Marks every message <paramref name="counterpartEmail"/> sent to <paramref name="callerEmail"/> in their
    /// shared thread as read, and answers how many changed.
    /// </summary>
    /// <remarks>
    /// One write for the whole thread. Opening a conversation marks its unread set read, and doing that one
    /// message at a time is a request per message.
    /// </remarks>
    Task<long> MarkThreadReadAsync(string callerEmail, string counterpartEmail);
}
