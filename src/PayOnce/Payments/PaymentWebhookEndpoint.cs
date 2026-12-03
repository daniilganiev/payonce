namespace PayOnce.Payments;

public static class PaymentWebhookEndpoint
{
    public const string Path = "/webhooks/payments";

    public static IEndpointRouteBuilder MapPaymentWebhook(this IEndpointRouteBuilder app)
    {
        app.MapPost(Path, HandleAsync);
        return app;
    }

    private static async Task<IResult> HandleAsync(
        HttpRequest request,
        IPaymentWebhookReader reader,
        PaymentNotificationHandler handler,
        Hosting.WorkDrainer drainer,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var read = await reader.ReadAsync(request, ct);
        if (!read.Authentic)
        {
            loggerFactory.CreateLogger(typeof(PaymentWebhookEndpoint)).LogWarning("Webhook rejected: invalid or expired signature");
            return Results.Unauthorized();
        }

        if (read.Notification is not { IsWellFormed: true } notification)
            return Results.BadRequest();

        // 2xx tells the provider to stop retrying. A duplicate is answered with 200: it is already applied.
        // Notifications we will never accept get 422, so the provider does not retry them forever.
        var outcome = await handler.HandleAsync(notification, ct);
        await drainer.DrainIfOnRequestAsync(ct);
        return outcome switch
        {
            NotificationOutcome.Applied or NotificationOutcome.Duplicate => Results.Ok(),
            _ => Results.UnprocessableEntity(),
        };
    }
}
