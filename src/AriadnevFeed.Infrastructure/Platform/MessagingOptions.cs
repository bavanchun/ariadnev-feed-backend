namespace AriadnevFeed.Infrastructure.Platform;

public sealed class MessagingOptions
{
    public TimeSpan OutboxBackoffBase { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan OutboxBackoffCap { get; set; } = TimeSpan.FromMinutes(5);
    public int OutboxMaxAttempts { get; set; } = 10;
    public TimeSpan OutboxPollInterval { get; set; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan InboxRetryDelay { get; set; } = TimeSpan.FromSeconds(30);
    public int InboxMaxDeliveryAttempts { get; set; } = 5;
}
