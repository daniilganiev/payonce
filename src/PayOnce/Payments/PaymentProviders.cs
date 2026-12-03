using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using PayOnce.Data;

namespace PayOnce.Payments;

public enum PaymentMode
{
    /// <summary>Built-in test provider: the buyer picks the outcome, no money moves.</summary>
    Test,

    /// <summary>A real provider. Requires an IPaymentProvider and an IPaymentWebhookReader for it.</summary>
    Live,
}

/// <summary>
/// The provider-specific half of a payment: where the buyer pays. Everything after the provider
/// reports the result (deduplication, outbox, access) does not depend on the provider.
/// </summary>
public interface IPaymentProvider
{
    bool IsTestMode { get; }

    /// <summary>Checkout link for the order; null in test mode, where the bot shows outcome buttons instead.</summary>
    Task<string?> CreatePaymentLinkAsync(Order order, CancellationToken ct);
}

public sealed record WebhookReadResult(bool Authentic, PaymentNotificationDto? Notification)
{
    public static readonly WebhookReadResult Rejected = new(false, null);
}

/// <summary>The other provider-specific half: verifies a webhook really comes from the provider and maps it to our model.</summary>
public interface IPaymentWebhookReader
{
    Task<WebhookReadResult> ReadAsync(HttpRequest request, CancellationToken ct);
}

/// <summary>Reads webhooks signed with HMAC-SHA256 over "{timestamp}.{body}" (the test provider's format).</summary>
public sealed class SignedJsonWebhookReader(IOptions<PaymentOptions> options, TimeProvider time) : IPaymentWebhookReader
{
    public async Task<WebhookReadResult> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        // The signature covers the exact bytes sent, so the raw body is read before any parsing.
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(ct);

        var authentic = WebhookSignature.IsValid(
            options.Value.WebhookSecret,
            request.Headers[WebhookSignature.TimestampHeader],
            request.Headers[WebhookSignature.SignatureHeader],
            body,
            time.GetUtcNow(),
            options.Value.SignatureTolerance);

        if (!authentic)
            return WebhookReadResult.Rejected;

        try
        {
            return new WebhookReadResult(true, JsonSerializer.Deserialize<PaymentNotificationDto>(body, JsonSerializerOptions.Web));
        }
        catch (JsonException)
        {
            return new WebhookReadResult(true, null);
        }
    }
}

public static class PaymentRegistration
{
    public static IServiceCollection AddPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<PaymentNotificationHandler>();

        var mode = configuration.GetSection(PaymentOptions.Section).Get<PaymentOptions>()?.Mode ?? PaymentMode.Test;
        if (mode == PaymentMode.Live)
        {
            // Deliberately loud: running "live" without a real provider would take orders nobody can pay.
            throw new InvalidOperationException(
                "Payments:Mode is Live, but no real payment provider is connected. Implement IPaymentProvider and " +
                "IPaymentWebhookReader for your provider and register them here (see README, \"Переход на реальные платежи\").");
        }

        services.AddSingleton<TestPaymentProvider>();
        services.AddSingleton<IPaymentProvider>(sp => sp.GetRequiredService<TestPaymentProvider>());
        services.AddHostedService(sp => sp.GetRequiredService<TestPaymentProvider>());
        services.AddScoped<IPaymentWebhookReader, SignedJsonWebhookReader>();
        services.AddHttpClient(TestPaymentProvider.HttpClientName, (sp, http) =>
        {
            http.BaseAddress = new Uri(sp.GetRequiredService<IOptions<PaymentOptions>>().Value.ProviderCallbackBaseUrl);
            http.Timeout = TimeSpan.FromSeconds(10);
        });
        return services;
    }
}
