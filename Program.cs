using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using WebhookPlatform;

using System.Text;
using System.Security.Cryptography;
using System.Threading.Channels;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// Register DB, HTTP Client infrastructure, System.Threading.Channel, and Pipeline Workers
builder.Services.AddDbContext<WebhookDbContext>(options => options.UseSqlite("Data Source=webhooks.db"));
builder.Services.AddHttpClient();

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
}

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

app.Run();

static string ComputeHmacSha256(string payload, string secret)
{
    var keyBytes = Encoding.UTF8.GetBytes(secret);
    var payloadBytes = Encoding.UTF8.GetBytes(payload);
    using var hmac = new HMACSHA256(keyBytes);
    return Convert.ToHexString(hmac.ComputeHash(payloadBytes)).ToLower();
}

public record WebhookPayload(string Event, DateTime Timestamp, object Data);