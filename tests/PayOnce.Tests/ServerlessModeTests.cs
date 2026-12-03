using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using PayOnce.Hosting;
using PayOnce.Tests.Infrastructure;

namespace PayOnce.Tests;

public sealed class ServerlessModeTests : IAsyncLifetime
{
    private const string TickSecret = "tick-secret-0123456789";
    private readonly TestApp _app = new();
    private WebApplicationFactory<Program> _serverless = null!;

    public Task InitializeAsync()
    {
        _serverless = _app.WithWebHostBuilder(b =>
        {
            b.UseSetting("Workers:Mode", "OnRequest");
            b.UseSetting("Workers:TickSecret", TickSecret);
            b.UseSetting("Bot:UpdateMode", "Webhook");
            b.UseSetting("Bot:WebhookSecret", "telegram-secret-0123456789");
        });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _serverless.DisposeAsync();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task Telegram_webhook_without_the_secret_header_does_not_exist()
    {
        var client = _serverless.CreateClient();

        var noHeader = await client.PostAsync(ServerlessEndpoints.TelegramWebhookPath, new StringContent("{}"));
        using var wrong = new HttpRequestMessage(HttpMethod.Post, ServerlessEndpoints.TelegramWebhookPath) { Content = new StringContent("{}") };
        wrong.Headers.Add("X-Telegram-Bot-Api-Secret-Token", "guessed");
        var wrongHeader = await client.SendAsync(wrong);

        Assert.Equal(HttpStatusCode.NotFound, noHeader.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongHeader.StatusCode);
    }

    [Fact]
    public async Task Timer_call_needs_the_tick_secret()
    {
        var client = _serverless.CreateClient();

        var guessed = await client.PostAsync(ServerlessEndpoints.TickPath + "/guessed", null);
        var withSecret = await client.PostAsync(ServerlessEndpoints.TickPath + "/" + TickSecret, null);

        Assert.Equal(HttpStatusCode.NotFound, guessed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withSecret.StatusCode);
    }

    [Fact]
    public async Task In_on_request_mode_access_is_delivered_within_the_payment_request()
    {
        var client = _serverless.CreateClient();
        var order = await _app.CreateOrderAsync();

        var response = await client.SendAsync(TestApp.SignedWebhook(TestApp.Success(order)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, _app.Notifier.Deliveries);
    }
}
