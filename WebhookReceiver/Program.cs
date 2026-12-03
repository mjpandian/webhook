using Microsoft.AspNetCore.Mvc;
using System.Security.Cryptography;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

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
