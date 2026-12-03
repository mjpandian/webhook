using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});

var app = builder.Build();
app.UseCors();

var insights = new ConcurrentQueue<PartnerTelemetryInsight>();

app.MapPost("/api/receive-webhook", async (
    HttpContext context,
    IConfiguration config,
    IHttpClientFactory httpClientFactory,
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

    Console.WriteLine($"[SECURE] Verified event: {verifiedPayload?.Event}");

    // Cloud Push Pattern: hand off heavy backend-to-backend batch fetch + AI analysis to background task
    if (string.Equals(verifiedPayload?.Event, "wearable_update", StringComparison.OrdinalIgnoreCase)
        && verifiedPayload?.Data is JsonElement dataEl
        && dataEl.TryGetProperty("batchId", out var batchIdProp)
        && Guid.TryParse(batchIdProp.GetString(), out var batchId))
    {
        string userId = dataEl.TryGetProperty("userId", out var uProp) ? (uProp.GetString() ?? "unknown") : "unknown";
        string primaryCloudBase = config["PrimaryCloud:BaseUrl"] ?? "http://127.0.0.1:5213";

        _ = Task.Run(async () =>
        {
            try
            {
                var client = httpClientFactory.CreateClient();
                var batch = await client.GetFromJsonAsync<PartnerBatchResponse>(
                    $"{primaryCloudBase}/api/partner/telemetry-batches/{batchId}");

                if (batch?.Readings is { Count: > 0 })
                {
                    var insight = AnalyzeWearableBatch(userId, batchId, batch.Readings);
                    insights.Enqueue(insight);
                    while (insights.Count > 20) insights.TryDequeue(out _);

                    Console.WriteLine($"[AI COACH] User {userId} | Avg: {insight.AvgValue:F1} bpm | Trend: {insight.Trend} | {insight.CoachingTip}");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[PARTNER ERROR] Failed backend-to-backend fetch for batch {batchId}: {ex.Message}");
            }
        });
    }

    return Results.Ok(new { message = "Webhook verified successfully!" });
});

app.MapGet("/api/partner/insights", () => Results.Ok(insights.Reverse().ToList()));

app.Run();

static PartnerTelemetryInsight AnalyzeWearableBatch(string userId, Guid batchId, List<WearableReading> readings)
{
    var values = readings.Select(r => r.Value).ToList();
    double avg = values.Average();
    int min = values.Min();
    int max = values.Max();
    int delta = values[^1] - values[0];

    string trend = delta > 15 ? "Rising" : delta < -15 ? "Falling" : "Stable";
    bool peak = max >= 145;
    bool low = min <= 55;

    string tip = (peak, low, trend) switch
    {
        (true, _, _) => $"High-intensity activity peak detected (max {max} bpm). Schedule a cool-down & recovery window.",
        (_, true, _) => $"Low resting sensor reading detected (min {min} bpm). Confirm wearable fit & recovery status.",
        (_, _, "Rising") => $"Activity rate trending upward (+{delta} bpm). Stay hydrated during exertion.",
        (_, _, "Falling") => $"Activity rate trending downward ({delta} bpm). Good recovery transition.",
        _ => $"Wearable telemetry steady (avg {avg:F0} bpm, range {min}-{max}). Baseline looks balanced!"
    };

    return new PartnerTelemetryInsight(
        batchId,
        userId,
        readings.Count,
        Math.Round(avg, 1),
        min,
        max,
        trend,
        peak,
        low,
        tip,
        DateTime.UtcNow,
        values);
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
public record PartnerBatchResponse(Guid BatchId, string UserId, int ReadingCount, List<WearableReading> Readings);
public record PartnerTelemetryInsight(
    Guid BatchId,
    string UserId,
    int ReadingCount,
    double AvgValue,
    int MinValue,
    int MaxValue,
    string Trend,
    bool PeakDetected,
    bool LowDetected,
    string CoachingTip,
    DateTime AnalyzedAt,
    List<int> Values);
