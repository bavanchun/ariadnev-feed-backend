namespace AriadnevFeed.Domain.Platform;

public static class MessageId
{
    public static Guid Create(DateTimeOffset createdAt) => Guid.CreateVersion7(createdAt);
}
