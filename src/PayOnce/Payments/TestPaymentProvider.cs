using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace PayOnce.Payments;

public enum TestCard
{
    Success,
    InsufficientFunds,
    Declined,
}

public sealed record ChargeRequest(Guid OrderId, long AmountKopecks, TestCard Card);

/// <summary>
/// Stands in for a real payment provider in test mode: "charges" a test card and reports the
/// result with a signed HTTP webhook, like a real provider. Some notifications are sent twice,
/// concurrently, and failed deliveries are retried, so the service meets real-world behaviour.
/// </summary>
public sealed class TestPaymentProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<PaymentOptions> options,
    IOptions<WorkerOptions> workers,
    TimeProvider time,
    ILogger<TestPaymentProvider> logger) : BackgroundService, IPaymentProvider
{
    public bool IsTestMode => true;

    public Task<string?> CreatePaymentLinkAsync(PayOnce.Data.Order order, CancellationToken ct) => Task.FromResult<string?>(null);

    public const string HttpClientName = "test-payment-provider";
    private const int MaxDeliveryAttempts = 5;

    private readonly Channel<ChargeRequest> _queue = Channel.CreateUnbounded<ChargeRequest>();

    public async ValueTask ChargeAsync(ChargeRequest request, CancellationToken ct)
    {
        // OnRequest hosts stop background work after the response, so the charge happens within the request.
        if (workers.Value.Mode == WorkMode.OnRequest)
            await ProcessAsync(request, ct);
        else
            await _queue.Writer.WriteAsync(request, ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var request in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await ProcessAsync(request, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Test provider failed to process order {OrderId}", request.OrderId);
            }
        }
    }

    private async Task ProcessAsync(ChargeRequest request, CancellationToken ct)
    {
        // The "bank" takes a moment to answer.
        await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(400, 1200)), time, ct);

        var (status, reason) = request.Card switch
        {
            TestCard.Success => (PaymentNotificationDto.Succeeded, null),
            TestCard.InsufficientFunds => (PaymentNotificationDto.Failed, FailureReasons.InsufficientFunds),
            _ => (PaymentNotificationDto.Failed, (string?)FailureReasons.CardDeclined),
        };

        var notification = new PaymentNotificationDto(
            $"evt_{Guid.NewGuid():N}", request.OrderId, status, request.AmountKopecks, reason);
        var body = JsonSerializer.Serialize(notification, JsonSerializerOptions.Web);

        var copies = Random.Shared.NextDouble() < options.Value.DuplicateRate ? 2 : 1;
        await Task.WhenAll(Enumerable.Range(0, copies).Select(_ => DeliverAsync(body, notification.EventId, ct)));
    }

    private async Task DeliverAsync(string body, string eventId, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);

        for (var attempt = 1; attempt <= MaxDeliveryAttempts; attempt++)
        {
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, PaymentWebhookEndpoint.Path)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                var timestamp = time.GetUtcNow().ToUnixTimeSeconds();
                message.Headers.Add(WebhookSignature.TimestampHeader, timestamp.ToString());
                message.Headers.Add(WebhookSignature.SignatureHeader,
                    WebhookSignature.Compute(options.Value.WebhookSecret, timestamp, body));

                using var response = await client.SendAsync(message, ct);
                if (response.IsSuccessStatusCode)
                    return;

                if ((int)response.StatusCode < 500)
                {
                    logger.LogWarning("Webhook {EventId} rejected with {Status}, not retrying", eventId, response.StatusCode);
                    return;
                }

                logger.LogWarning("Webhook {EventId} attempt {Attempt} got {Status}", eventId, attempt, response.StatusCode);
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Webhook {EventId} attempt {Attempt} failed", eventId, attempt);
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), time, ct);
        }

        logger.LogError("Webhook {EventId} not delivered after {Attempts} attempts", eventId, MaxDeliveryAttempts);
    }
}
