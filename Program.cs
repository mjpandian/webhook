using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebhookPlatform;

using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading.Channels;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// Register DB, HTTP Client infrastructure, System.Threading.Channel, and Pipeline Workers
builder.Services.AddDbContext<WebhookDbContext>(options => options.UseSqlite("Data Source=webhooks.db"));
builder.Services.AddHttpClient();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});

var webhookChannel = Channel.CreateBounded<WebhookQueueItem>(new BoundedChannelOptions(10_000)
{
    FullMode = BoundedChannelFullMode.Wait
});
builder.Services.AddSingleton(webhookChannel);
builder.Services.AddSingleton(webhookChannel.Reader);
builder.Services.AddSingleton(webhookChannel.Writer);

builder.Services.AddScoped<WebhookPublisher>();
builder.Services.AddHostedService<WebhookChannelIngestor>();
builder.Services.AddHostedService<WebhookProcessingWorker>();

var app = builder.Build();

// Ensure the SQLite file, tables, and IdempotencyKey column exist on startup
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<WebhookDbContext>();
    db.Database.EnsureCreated();

    var conn = db.Database.GetDbConnection();
    await conn.OpenAsync();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Outbox') WHERE name = 'IdempotencyKey';";
    if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 0)
    {
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE Outbox ADD COLUMN IdempotencyKey TEXT NOT NULL DEFAULT '';");
    }

    using var nextAttemptCmd = conn.CreateCommand();
    nextAttemptCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Outbox') WHERE name = 'NextAttemptAt';";
    if (Convert.ToInt32(await nextAttemptCmd.ExecuteScalarAsync()) == 0)
    {
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE Outbox ADD COLUMN NextAttemptAt TEXT NULL;");
    }

    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS WearableBatches (
            Id TEXT NOT NULL PRIMARY KEY,
            UserId TEXT NOT NULL,
            ReadingsJson TEXT NOT NULL,
            ReadingCount INTEGER NOT NULL,
            UploadedAt TEXT NOT NULL,
            FetchedByPartnerAt TEXT NULL
        );
        """);
}

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();

// ENDPOINT A: Allows a user to subscribe to an event
app.MapPost("/api/subscriptions", async ([FromBody] WebhookSubscription sub, WebhookDbContext db) =>
{
    db.Subscriptions.Add(sub);
    await db.SaveChangesAsync();
    return Results.Created($"/api/subscriptions/{sub.Id}", sub);
});



// ENDPOINT B: Simulated business event triggering a scalable webhook
app.MapPost("/api/orders/checkout", async (
    [FromServices] WebhookPublisher publisher,
    [FromHeader(Name = "X-Idempotency-Key")] string? idempotencyKey) =>
{
    var orderData = new { OrderId = Guid.NewGuid(), TotalPrice = 129.99, Currency = "USD" };
    
    // Core database change occurs here... Then publish event to System.Threading.Channel:
    var resolvedKey = await publisher.PublishEventAsync("order.created", orderData, idempotencyKey);

    return Results.Ok(new
    {
        message = "Order processed. Webhook queued safely in Channel -> Outbox!",
        idempotencyKey = resolvedKey
    });
});

// ENDPOINT C: Local Webhook Receiver Endpoint for testing HMAC-SHA256 verification
app.MapPost("/api/receive-webhook", async (
    HttpContext context,
    IConfiguration config,
    [FromHeader(Name = "X-Webhook-Signature")] string? expectedSignature) =>
{
    string sharedSecretKey = config["Webhook:SecretKey"] ?? "my_super_secret_key";

    if (string.IsNullOrWhiteSpace(expectedSignature))
    {
        return Results.BadRequest("Missing security signature header.");
    }

    // Read the raw request body exactly as it arrived over the wire
    context.Request.EnableBuffering();
    using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
    string rawRequestBody = await reader.ReadToEndAsync();

    // Compute local signature using the raw payload text
    string computedSignature = ComputeHmacSha256(rawRequestBody, sharedSecretKey);

    // Compare the two signatures in constant time
    var expectedBytes = Encoding.UTF8.GetBytes(expectedSignature.Trim().ToLowerInvariant());
    var computedBytes = Encoding.UTF8.GetBytes(computedSignature);
    if (expectedBytes.Length != computedBytes.Length || !CryptographicOperations.FixedTimeEquals(expectedBytes, computedBytes))
    {
        return Results.Unauthorized();
    }

    // Reset stream position, deserialize, and acknowledge immediately
    context.Request.Body.Position = 0;
    var verifiedPayload = await context.Request.ReadFromJsonAsync<WebhookPayload>();

    Console.WriteLine($"[SECURE] Successfully verified and received event: {verifiedPayload?.Event}");

    return Results.Ok(new { message = "Webhook verified successfully!" });
});

// ENDPOINT D (Cloud Push - Phone Upload): Phone uploads wearable batch once, Primary Cloud queues lightweight webhook
app.MapPost("/api/devices/telemetry-upload", async (
    [FromBody] WearableUploadRequest req,
    WebhookDbContext db,
    [FromServices] WebhookPublisher publisher) =>
{
    var userId = string.IsNullOrWhiteSpace(req.UserId) ? "123" : req.UserId.Trim();
    var readings = (req.Readings is { Count: > 0 })
        ? req.Readings
        : GenerateSampleReadings(req.Scenario);

    var batch = new WearableBatch
    {
        UserId = userId,
        ReadingsJson = JsonSerializer.Serialize(readings),
        ReadingCount = readings.Count,
        UploadedAt = DateTime.UtcNow
    };

    db.WearableBatches.Add(batch);
    await db.SaveChangesAsync();

    // Fire lightweight webhook payload so the phone can drop out immediately
    var lightweightPayload = new
    {
        userId,
        dataType = "wearable_update",
        batchId = batch.Id
    };
    var idempotencyKey = await publisher.PublishEventAsync("wearable_update", lightweightPayload);

    return Results.Accepted($"/api/partner/telemetry-batches/{batch.Id}", new
    {
        message = "Phone upload complete. Device can sleep; lightweight cloud push queued.",
        batchId = batch.Id,
        userId,
        readingCount = batch.ReadingCount,
        idempotencyKey
    });
});

// ENDPOINT E (Partner Backend-to-Backend Fetch): Partner Cloud pulls the full wearable batch after webhook notification
app.MapGet("/api/partner/telemetry-batches/{batchId:guid}", async (Guid batchId, WebhookDbContext db) =>
{
    var batch = await db.WearableBatches.FindAsync(batchId);
    if (batch is null) return Results.NotFound();

    batch.FetchedByPartnerAt ??= DateTime.UtcNow;
    await db.SaveChangesAsync();

    var readings = JsonSerializer.Deserialize<List<WearableReading>>(batch.ReadingsJson) ?? [];
    return Results.Ok(new
    {
        batchId = batch.Id,
        userId = batch.UserId,
        readingCount = batch.ReadingCount,
        uploadedAt = batch.UploadedAt,
        fetchedByPartnerAt = batch.FetchedByPartnerAt,
        readings
    });
});

// ENDPOINT F (Live Dashboard State): Feeds the real-time dashboard UI
app.MapGet("/api/dashboard/state", async (WebhookDbContext db) =>
{
    var outbox = await db.Outbox
        .OrderByDescending(o => o.CreatedAt)
        .Take(15)
        .Select(o => new
        {
            o.Id,
            o.IdempotencyKey,
            o.TargetUrl,
            o.Status,
            o.RetryCount,
            o.NextAttemptAt,
            o.CreatedAt,
            o.Payload
        })
        .ToListAsync();

    var batches = await db.WearableBatches
        .OrderByDescending(b => b.UploadedAt)
        .Take(10)
        .Select(b => new
        {
            b.Id,
            b.UserId,
            b.ReadingCount,
            b.UploadedAt,
            b.FetchedByPartnerAt
        })
        .ToListAsync();

    var subscriptions = await db.Subscriptions
        .Where(s => s.IsActive)
        .Select(s => new { s.Id, s.EventType, s.TargetUrl })
        .ToListAsync();

    var counts = new
    {
        pending = await db.Outbox.CountAsync(o => o.Status == "Pending" || o.Status == "Processing"),
        sent = await db.Outbox.CountAsync(o => o.Status == "Sent"),
        failed = await db.Outbox.CountAsync(o => o.Status == "Failed"),
        batches = await db.WearableBatches.CountAsync(),
        partnerFetched = await db.WearableBatches.CountAsync(b => b.FetchedByPartnerAt != null)
    };

    return Results.Ok(new { counts, batches, outbox, subscriptions });
});

app.Run();

static List<WearableReading> GenerateSampleReadings(string? scenario)
{
    var now = DateTime.UtcNow;
    int[] values = scenario?.ToLowerInvariant() switch
    {
        "peak" => [72, 78, 92, 114, 138, 156, 164, 158, 142, 126, 108, 94],
        "rest" => [76, 72, 68, 64, 58, 54, 52, 53, 56, 60, 64, 67],
        _ => [68, 70, 72, 76, 80, 84, 82, 78, 75, 73, 71, 70]
    };

    return values.Select((v, i) => new WearableReading(now.AddMinutes(-5 * (values.Length - 1 - i)), v)).ToList();
}

static string ComputeHmacSha256(string payload, string secret)
{
    var keyBytes = Encoding.UTF8.GetBytes(secret);
    var payloadBytes = Encoding.UTF8.GetBytes(payload);
    using var hmac = new HMACSHA256(keyBytes);
    return Convert.ToHexString(hmac.ComputeHash(payloadBytes)).ToLower();
}

public record WebhookPayload(string Event, DateTime Timestamp, object Data);
public record WearableReading(DateTime Timestamp, int Value);
public record WearableUploadRequest(string? UserId, string? Scenario, List<WearableReading>? Readings);