namespace AgendaBuddy.Library.Entities;

[ExcludeFromCodeCoverage]
public class NotificationEntity
{
    public NotificationEntity() { }

    public NotificationEntity(
        string recipientEmail,
        string subject,
        string body,
        NotificationType type,
        string appointmentIdentifier)
    {
        RecipientEmail = recipientEmail;
        Subject = subject;
        Body = body;
        Type = type;
        AppointmentIdentifier = appointmentIdentifier;
    }

    [BsonElement("_id")] public ObjectId Id { get; set; }

    [Required]
    [BsonElement("recipient_email")]
    public string RecipientEmail { get; set => field = Emails.Normalize(value); } = null!;

    [Required]
    [BsonElement("subject")]
    public string Subject { get; set; } = null!;

    [BsonElement("body")]
    public string Body { get; set; } = string.Empty;

    [BsonElement("type")]
    public NotificationType Type { get; set; }

    [BsonElement("appointment_identifier")]
    public string AppointmentIdentifier { get; set; } = string.Empty;

    [BsonElement("created_at")]
    [BsonDateTimeOptions(Kind = DateTimeKind.Utc)]
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    [BsonElement("is_read")]
    public bool IsRead { get; set; } = false;
}

public enum NotificationType
{
    AppointmentBooked,
    AppointmentUpdated,
    AppointmentCancelled,
    AppointmentCompleted,
    PasswordResetRequested,
    EmailConfirmationRequested,

    // Appended, never reordered: the value is persisted as its integer, so inserting anything above would
    // silently reinterpret every notification already stored.

    /// <summary>A customer has asked for a slot and the provider has not accepted it yet.</summary>
    AppointmentRequested,

    /// <summary>The other party sent a message.</summary>
    MessageReceived,

    /// <summary>The provider moved a booked session. The customer had no say and needs to be told.</summary>
    AppointmentRescheduled,

    /// <summary>The customer proposed a new time; the provider owes an answer.</summary>
    RescheduleRequested,

    /// <summary>The proposal was accepted and the session has moved.</summary>
    RescheduleApproved,

    /// <summary>The proposal was refused and the session stands where it was.</summary>
    RescheduleDeclined
}
