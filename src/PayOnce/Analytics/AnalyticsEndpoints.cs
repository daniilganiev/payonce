using Microsoft.Extensions.Options;

namespace PayOnce.Analytics;

public static class AnalyticsEndpoints
{
    public const string AiRateLimitPolicy = "ai";

    public static IEndpointRouteBuilder MapAnalyticsApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/product", (IOptions<ProductOptions> product, PayOnce.Payments.IPaymentProvider payments) =>
            new { product.Value.Title, product.Value.PriceKopecks, payments.IsTestMode });

        var api = app.MapGroup("/api/analytics");

        api.MapGet("/", (int? days, AnalyticsService analytics, CancellationToken ct) =>
            analytics.GetSummaryAsync(days ?? 30, ct));

        // Every call costs money at the LLM provider, so the endpoint is rate limited.
        api.MapPost("/ai", async (int? days, AnalyticsService analytics, AiInsightsService ai, CancellationToken ct) =>
            {
                var summary = await analytics.GetSummaryAsync(days ?? 30, ct);
                return new { configured = ai.IsConfigured, text = await ai.AnalyzeAsync(summary, ct) };
            })
            .RequireRateLimiting(AiRateLimitPolicy);

        return app;
    }
}
