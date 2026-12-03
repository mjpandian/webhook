using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;

namespace WebhookPlatform;

public record WebhookQueueItem(
    string EventType,
    string PayloadJson,
    string IdempotencyKey,
    DateTime CreatedAt);

/// <summary>
/// Stage 2: Drains events from the high-throughput in-memory System.Threading.Channel
/// and persists deduplicated Outbox rows to SQLite for durability.
/// </summary>
public class WebhookChannelIngestor : BackgroundService
{
    private readonly ChannelReader<WebhookQueueItem> _channelReader;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<WebhookChannelIngestor> _logger;

    public WebhookChannelIngestor(
        ChannelReader<WebhookQueueItem> channelReader,
        IServiceProvider serviceProvider,
        ILogger<WebhookChannelIngestor> logger)
    {
        _channelReader = channelReader;
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var item in _channelReader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<WebhookDbContext>();

                var subscribers = await db.Subscriptions
                    .Where(s => s.EventType == item.EventType && s.IsActive)
                    .ToListAsync(stoppingToken);

                if (subscribers.Count == 0)
                {
                    continue;
                }

                foreach (var sub in subscribers)
                {
                    // Idempotency guard: skip if this event was already queued for this target
                    bool alreadyQueued = await db.Outbox.AnyAsync(
                        o => o.IdempotencyKey == item.IdempotencyKey && o.TargetUrl == sub.TargetUrl,
                        stoppingToken);

                    if (alreadyQueued)
                    {
                        continue;
                    }

                    db.Outbox.Add(new WebhookOutbox
                    {
                        IdempotencyKey = item.IdempotencyKey,
                        TargetUrl = sub.TargetUrl,
                        SecretKey = sub.SecretKey,
                        Payload = item.PayloadJson,
                        Status = "Pending",
                        CreatedAt = item.CreatedAt
                    });
                }

                await db.SaveChangesAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to persist webhook event {IdempotencyKey} to Outbox.", item.IdempotencyKey);
            }
        }
    }
}
