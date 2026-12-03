using System.ClientModel;
using System.Text.Json.Serialization;
using PayOnce;
using PayOnce.Analytics;
using PayOnce.Bot;
using PayOnce.Customers;
using PayOnce.Data;
using PayOnce.Delivery;
using PayOnce.Hosting;
using PayOnce.Payments;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OpenAI;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddValidatedOptions<ProductOptions>(builder.Configuration, ProductOptions.Section);
builder.Services.AddValidatedOptions<PaymentOptions>(builder.Configuration, PaymentOptions.Section);
builder.Services.AddValidatedOptions<BotOptions>(builder.Configuration, BotOptions.Section);
builder.Services.AddValidatedOptions<AiOptions>(builder.Configuration, AiOptions.Section);
builder.Services.AddValidatedOptions<ReminderOptions>(builder.Configuration, ReminderOptions.Section);
builder.Services.AddValidatedOptions<DashboardOptions>(builder.Configuration, DashboardOptions.Section);
builder.Services.AddValidatedOptions<WorkerOptions>(builder.Configuration, WorkerOptions.Section);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddValidatedOptions<DatabaseOptions>(builder.Configuration, DatabaseOptions.Section);
builder.Services.AddSingleton<SqliteSnapshotStore>();
builder.Services.AddSingleton<SnapshotDirtyInterceptor>();
builder.Services.AddDbContext<AppDbContext>((sp, o) => o
    .UseSqlite(builder.Configuration.GetConnectionString("Default"))
    .AddInterceptors(sp.GetRequiredService<SnapshotDirtyInterceptor>()));
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks();

builder.Services.AddPayments(builder.Configuration);

// Delivery
builder.Services.AddScoped<OutboxProcessor>();
builder.Services.AddHostedService<OutboxWorker>();
builder.Services.AddTelegramBot(builder.Configuration);

// Analytics and AI
builder.Services.AddScoped<AnalyticsService>();
builder.Services.AddScoped<DemoDataSeeder>();
builder.Services.AddScoped<Reports>();
builder.Services.AddScoped<SegmentService>();
builder.Services.AddScoped<ReminderService>();
builder.Services.AddScoped<CustomerTracker>();
builder.Services.AddScoped<OrderService>();
builder.Services.AddSingleton<OwnerAccess>();
builder.Services.AddSingleton<PayOnce.Hosting.WorkDrainer>();
builder.Services.AddScoped<AiInsightsService>();
var ai = builder.Configuration.GetSection(AiOptions.Section).Get<AiOptions>() ?? new AiOptions();
if (!string.IsNullOrWhiteSpace(ai.ApiKey))
{
    // OpenRouter speaks the OpenAI protocol, so the official OpenAI client is pointed at it.
    builder.Services.AddSingleton<IChatClient>(new OpenAIClient(
            new ApiKeyCredential(ai.ApiKey),
            new OpenAIClientOptions { Endpoint = new Uri(ai.Endpoint) })
        .GetChatClient(ai.Model)
        .AsIChatClient());
}

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddFixedWindowLimiter(AnalyticsEndpoints.AiRateLimitPolicy, w =>
    {
        w.PermitLimit = 5;
        w.Window = TimeSpan.FromMinutes(1);
    });
});

var app = builder.Build();

var snapshots = app.Services.GetRequiredService<SqliteSnapshotStore>();
snapshots.Restore();
await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    if (app.Services.GetRequiredService<IOptions<WorkerOptions>>().Value.SeedDemoData)
        await scope.ServiceProvider.GetRequiredService<DemoDataSeeder>().SeedIfEmptyAsync(CancellationToken.None);
}
await snapshots.SaveIfDirtyAsync(CancellationToken.None);

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseRateLimiter();

if (app.Services.GetRequiredService<IOptions<DashboardOptions>>().Value.Enabled)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
    app.MapAnalyticsApi();
}

app.MapPaymentWebhook();
app.MapServerlessEndpoints();
app.MapHealthChecks("/health");

app.Run();

public partial class Program;

internal static class OptionsRegistration
{
    public static void AddValidatedOptions<T>(this IServiceCollection services, IConfiguration configuration, string section)
        where T : class =>
        services.AddOptions<T>().Bind(configuration.GetSection(section)).ValidateDataAnnotations().ValidateOnStart();
}
