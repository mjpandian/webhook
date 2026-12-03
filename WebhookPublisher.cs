using System.Text.Json;
using System.Threading.Channels;

namespace WebhookPlatform;

public class WebhookPublisher
{
    private readonly ChannelWriter<WebhookQueueItem> _channelWriter;

    public WebhookPublisher(ChannelWriter<WebhookQueueItem> channelWriter)
    {
        _channelWriter = channelWriter;
    }

    /// <summary>
    /// Stage 1: Enqueues the event into the high-throughput in-memory System.Threading.Channel
    /// without blocking the caller on database I/O.
    /// </summary>
    public async Task<string> PublishEventAsync(
        string eventType,
        object data,
        string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        var resolvedKey = string.IsNullOrWhiteSpace(idempotencyKey)
            ? Guid.NewGuid().ToString("N")
            : idempotencyKey;

        var payloadStructure = new
        {
            Event = eventType,
            Timestamp = DateTime.UtcNow,
            IdempotencyKey = resolvedKey,
            Data = data
        };

        var jsonPayload = JsonSerializer.Serialize(payloadStructure);
        var queueItem = new WebhookQueueItem(eventType, jsonPayload, resolvedKey, DateTime.UtcNow);

        await _channelWriter.WriteAsync(queueItem, cancellationToken);
        return resolvedKey;
    }
}
