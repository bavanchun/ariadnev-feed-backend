using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace AriadnevFeed.Infrastructure.Platform;

internal static class MessagingTelemetry
{
    public const string SourceName = "AriadnevFeed.Platform.Messaging";

    public const string MessagingSystemAttribute = "messaging.system";
    public const string MessagingSystemRabbitMq = "rabbitmq";
    public const string MessagingDestinationNameAttribute = "messaging.destination.name";
    public const string MessagingMessageIdAttribute = "messaging.message.id";
    public const string MessagingOperationTypeAttribute = "messaging.operation.type";
    public const string MessagingOperationSend = "send";
    public const string MessagingOperationProcess = "process";

    public const string PublishActivityName = "send " + BrokerQueues.Deliveries;
    public const string ProcessActivityName = "process " + BrokerQueues.Deliveries;

    public const string OutboxOldestUnpublishedAgeMetric = "ariadnevfeed.outbox.oldest_unpublished_age";
    public const string OutboxParkedMetric = "ariadnevfeed.outbox.parked";
    public const string OutboxPublishFailuresMetric = "ariadnevfeed.outbox.publish_failures";
    public const string InboxRetriesMetric = "ariadnevfeed.inbox.retries";
    public const string InboxDeadLetteredMetric = "ariadnevfeed.inbox.dead_lettered";

    public static readonly ActivitySource ActivitySource = new(SourceName);
    public static readonly Meter Meter = new(SourceName);

    public static readonly Counter<long> OutboxPublishFailures = Meter.CreateCounter<long>(
        OutboxPublishFailuresMetric,
        description: "Number of failed outbox publish attempts.");

    public static readonly Counter<long> InboxRetries = Meter.CreateCounter<long>(
        InboxRetriesMetric,
        description: "Number of inbox deliveries republished to the retry queue.");

    public static readonly Counter<long> InboxDeadLettered = Meter.CreateCounter<long>(
        InboxDeadLetteredMetric,
        description: "Number of inbox deliveries routed to the dead-letter queue.");

    private static readonly Lock MetricsSync = new();
    private static OutboxMetricsRegistration? _activeRegistration;

    private static readonly ObservableGauge<double> OutboxOldestUnpublishedAge = Meter.CreateObservableGauge(
        OutboxOldestUnpublishedAgeMetric,
        ObserveOldestUnpublishedAge,
        unit: "s",
        description: "Age in seconds of the oldest unpublished and unparked outbox row.");

    private static readonly ObservableGauge<long> OutboxParked = Meter.CreateObservableGauge(
        OutboxParkedMetric,
        ObserveParkedCount,
        description: "Number of parked outbox rows.");

    static MessagingTelemetry()
    {
        _ = OutboxOldestUnpublishedAge;
        _ = OutboxParked;
    }

    public static Activity? StartPublishActivity(Guid messageId, ActivityContext parentContext)
    {
        var activity = ActivitySource.StartActivity(PublishActivityName, ActivityKind.Producer, parentContext);
        if (activity is not null && activity.IsAllDataRequested)
        {
            activity.SetTag(MessagingSystemAttribute, MessagingSystemRabbitMq);
            activity.SetTag(MessagingDestinationNameAttribute, BrokerQueues.Deliveries);
            activity.SetTag(MessagingMessageIdAttribute, messageId.ToString("D"));
            activity.SetTag(MessagingOperationTypeAttribute, MessagingOperationSend);
        }

        return activity;
    }

    public static Activity? StartProcessActivity(Guid messageId, ActivityContext parentContext)
    {
        var activity = ActivitySource.StartActivity(ProcessActivityName, ActivityKind.Consumer, parentContext);
        if (activity is not null && activity.IsAllDataRequested)
        {
            activity.SetTag(MessagingSystemAttribute, MessagingSystemRabbitMq);
            activity.SetTag(MessagingDestinationNameAttribute, BrokerQueues.Deliveries);
            activity.SetTag(MessagingMessageIdAttribute, messageId.ToString("D"));
            activity.SetTag(MessagingOperationTypeAttribute, MessagingOperationProcess);
        }

        return activity;
    }

    public static IDisposable RegisterOutboxMetrics(Func<OutboxMetricsSnapshot?> reader)
    {
        var registration = new OutboxMetricsRegistration(reader);
        lock (MetricsSync)
        {
            _activeRegistration = registration;
        }

        return registration;
    }

    private static IEnumerable<Measurement<double>> ObserveOldestUnpublishedAge()
    {
        var snapshot = ReadSnapshot(forAge: true);
        if (snapshot is null)
        {
            return [];
        }

        return [new Measurement<double>(snapshot.OldestUnpublishedAgeSeconds)];
    }

    private static IEnumerable<Measurement<long>> ObserveParkedCount()
    {
        var snapshot = ReadSnapshot(forAge: false);
        if (snapshot is null)
        {
            return [];
        }

        return [new Measurement<long>(snapshot.ParkedCount)];
    }

    private static OutboxMetricsSnapshot? ReadSnapshot(bool forAge)
    {
        OutboxMetricsRegistration? registration;
        lock (MetricsSync)
        {
            registration = _activeRegistration;
        }

        return registration?.Read(forAge);
    }

    internal sealed record OutboxMetricsSnapshot(double OldestUnpublishedAgeSeconds, long ParkedCount);

    private sealed class OutboxMetricsRegistration(Func<OutboxMetricsSnapshot?> reader) : IDisposable
    {
        private readonly Lock _sync = new();
        private OutboxMetricsSnapshot? _cached;
        private bool _ageConsumed = true;
        private bool _parkedConsumed = true;
        private bool _disposed;

        public OutboxMetricsSnapshot? Read(bool forAge)
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return null;
                }

                var needsRefresh = _cached is null || (forAge ? _ageConsumed : _parkedConsumed);
                if (needsRefresh)
                {
                    _cached = reader();
                    _ageConsumed = forAge;
                    _parkedConsumed = !forAge;
                }
                else if (forAge)
                {
                    _ageConsumed = true;
                }
                else
                {
                    _parkedConsumed = true;
                }

                return _cached;
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                _cached = null;
            }

            lock (MetricsSync)
            {
                if (ReferenceEquals(_activeRegistration, this))
                {
                    _activeRegistration = null;
                }
            }
        }
    }
}
