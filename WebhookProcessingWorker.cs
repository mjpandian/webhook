using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;

namespace WebhookPlatform;

public class WebhookProcessingWorker : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<WebhookProcessingWorker> _logger;
    private readonly ConcurrentDictionary<string, ResiliencePipeline<HttpResponseMessage>> _hostPipelines = new();

    public WebhookProcessingWorker(
        IServiceProvider serviceProvider,
        IHttpClientFactory httpClientFactory,
        ILogger<WebhookProcessingWorker> logger)
    {
        _serviceProvider = serviceProvider;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    private ResiliencePipeline<HttpResponseMessage> GetPipelineForHost(string host)
    {
        return _hostPipelines.GetOrAdd(host, key =>
            new ResiliencePipelineBuilder<HttpResponseMessage>()
                // Outer retry for transient network / 5xx errors (skip 429 so we delay delivery instead of hammering)
                .AddRetry(new RetryStrategyOptions<HttpResponseMessage>
                {
                    ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                        .Handle<HttpRequestException>()
                        .HandleResult(res => (int)res.StatusCode >= 500),
                    MaxRetryAttempts = 3,
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    Delay = TimeSpan.FromSeconds(2)
                })
                // Inner circuit breaker per target host covering 5xx, 429, and network failures
                .AddCircuitBreaker(new CircuitBreakerStrategyOptions<HttpResponseMessage>
                {
                    ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                        .Handle<HttpRequestException>()
                        .HandleResult(res => (int)res.StatusCode >= 500 || res.StatusCode == HttpStatusCode.TooManyRequests),
                    FailureRatio = 0.5,
                    MinimumThroughput = 3,
                    SamplingDuration = TimeSpan.FromSeconds(30),
                    BreakDuration = TimeSpan.FromSeconds(30),
                    OnOpened = args =>
                    {
                        _logger.LogWarning("Circuit OPENED for host {Host} for {BreakDuration}s.", key, args.BreakDuration.TotalSeconds);
                        return ValueTask.CompletedTask;
                    },
                    OnClosed = _ =>
                    {
                        _logger.LogInformation("Circuit CLOSED for host {Host}.", key);
                        return ValueTask.CompletedTask;
                    },
                    OnHalfOpened = _ =>
                    {
                        _logger.LogInformation("Circuit HALF-OPEN for host {Host}.", key);
                        return ValueTask.CompletedTask;
                    }
                })
                .Build());
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<WebhookDbContext>();
                var now = DateTime.UtcNow;

                // Fetch pending items whose delayed NextAttemptAt window has arrived
                var jobs = await dbContext.Outbox
                    .Where(o => o.Status == "Pending"
                        && o.RetryCount < 5
                        && (o.NextAttemptAt == null || o.NextAttemptAt <= now))
                    .OrderBy(o => o.CreatedAt)
                    .Take(20)
                    .ToListAsync(stoppingToken);

                if (jobs.Count == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }

                var client = _httpClientFactory.CreateClient();

                foreach (var job in jobs)
                {
                    job.Status = "Processing";
                    await dbContext.SaveChangesAsync(stoppingToken);

                    var signature = ComputeSignature(job.Payload, job.SecretKey);
                    var host = Uri.TryCreate(job.TargetUrl, UriKind.Absolute, out var uri) ? uri.Host : job.TargetUrl;
                    var pipeline = GetPipelineForHost(host);

                    try
                    {
                        var response = await pipeline.ExecuteAsync(async token =>
                        {
                            using var request = new HttpRequestMessage(HttpMethod.Post, job.TargetUrl)
                            {
                                Content = new StringContent(job.Payload, Encoding.UTF8, "application/json")
                            };
                            request.Headers.Add("X-Webhook-Signature", signature);
                            if (!string.IsNullOrEmpty(job.IdempotencyKey))
                            {
                                request.Headers.Add("X-Webhook-Idempotency-Key", job.IdempotencyKey);
                            }

                            return await client.SendAsync(request, token);
                        }, stoppingToken);

                        if (response.IsSuccessStatusCode)
                        {
                            job.Status = "Sent";
                            job.NextAttemptAt = null;
                        }
                        else if (response.StatusCode == HttpStatusCode.TooManyRequests)
                        {
                            var delay = GetRetryAfterDelay(response, job.RetryCount);
                            ScheduleDelayedRetry(job, delay, $"HTTP 429 rate-limited; delaying {delay.TotalSeconds:F0}s");
                        }
                        else
                        {
                            HandleFailure(job, $"HTTP {(int)response.StatusCode}");
                        }
                    }
                    catch (BrokenCircuitException)
                    {
                        var delay = TimeSpan.FromSeconds(30);
                        ScheduleDelayedRetry(job, delay, "Circuit open; delaying 30s");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        HandleFailure(job, ex.Message);
                    }

                    await dbContext.SaveChangesAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Error processing webhook outbox batch.");
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }

    private static TimeSpan GetRetryAfterDelay(HttpResponseMessage response, int retryCount)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
        {
            return delta;
        }
        if (retryAfter?.Date is DateTimeOffset date)
        {
            var until = date - DateTimeOffset.UtcNow;
            if (until > TimeSpan.Zero) return until;
        }

        // Exponential cooldown fallback: 15s, 30s, 60s...
        return TimeSpan.FromSeconds(15 * Math.Pow(2, Math.Min(retryCount, 4)));
    }

    private void ScheduleDelayedRetry(WebhookOutbox job, TimeSpan delay, string reason)
    {
        job.RetryCount++;
        job.Status = job.RetryCount >= 5 ? "Failed" : "Pending";
        job.NextAttemptAt = job.Status == "Pending" ? DateTime.UtcNow.Add(delay) : null;
        _logger.LogWarning("Job {JobId} ({TargetUrl}) delayed: {Reason} (Retry {RetryCount}/5).",
            job.Id, job.TargetUrl, reason, job.RetryCount);
    }

    private void HandleFailure(WebhookOutbox job, string reason)
    {
        job.RetryCount++;
        job.Status = job.RetryCount >= 5 ? "Failed" : "Pending";
        job.NextAttemptAt = job.Status == "Pending" ? DateTime.UtcNow.AddSeconds(5 * job.RetryCount) : null;
        _logger.LogWarning("Job {JobId} ({TargetUrl}) failed: {Reason} (Retry {RetryCount}/5).",
            job.Id, job.TargetUrl, reason, job.RetryCount);
    }

    private static string ComputeSignature(string payload, string secret)
    {
        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        using var hmac = new HMACSHA256(keyBytes);
        return Convert.ToHexString(hmac.ComputeHash(payloadBytes)).ToLower();
    }
}
