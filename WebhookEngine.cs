using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;

namespace WebhookPlatform;

// 1. Represents a client who has signed up to receive events
public class WebhookSubscription
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();
    public string EventType { get; set; } = string.Empty; // e.g., "order.created"
    public string TargetUrl { get; set; } = string.Empty; // e.g., "https://client.com"
    public string SecretKey { get; set; } = string.Empty; // Used to sign the payload
    public bool IsActive { get; set; } = true;
}

// 2. Represents the message queue inside our database
public class WebhookOutbox
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();
    public string IdempotencyKey { get; set; } = string.Empty; // Prevents duplicate delivery per target
    public string TargetUrl { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty; // JSON formatted payload
    public int RetryCount { get; set; } = 0;
    public string Status { get; set; } = "Pending"; // Pending, Processing, Sent, Failed
    public DateTime? NextAttemptAt { get; set; } // Delayed delivery / 429 Retry-After backoff
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

// 3. Stores heavy wearable telemetry batches in Primary Cloud so the phone can sleep immediately
public class WearableBatch
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = string.Empty;
    public string ReadingsJson { get; set; } = "[]";
    public int ReadingCount { get; set; }
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    public DateTime? FetchedByPartnerAt { get; set; }
}

// 4. Database Context
public class WebhookDbContext : DbContext
{
    public WebhookDbContext(DbContextOptions<WebhookDbContext> options) : base(options) { }
    
    public DbSet<WebhookSubscription> Subscriptions => Set<WebhookSubscription>();
    public DbSet<WebhookOutbox> Outbox => Set<WebhookOutbox>();
    public DbSet<WearableBatch> WearableBatches => Set<WearableBatch>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WebhookOutbox>()
            .HasIndex(o => new { o.IdempotencyKey, o.TargetUrl })
            .IsUnique();
    }
}
