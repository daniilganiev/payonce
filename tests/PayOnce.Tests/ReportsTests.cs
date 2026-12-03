using ClosedXML.Excel;
using Microsoft.Extensions.DependencyInjection;
using PayOnce.Analytics;
using PayOnce.Tests.Infrastructure;

namespace PayOnce.Tests;

public sealed class ReportsTests : IAsyncLifetime
{
    private readonly TestApp _app = new();

    public Task InitializeAsync()
    {
        _app.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task Chart_is_a_png_and_excel_has_summary_orders_daily_and_customers_sheets()
    {
        await _app.CreateOrderAsync();

        await using var scope = _app.Services.CreateAsyncScope();
        var summary = await scope.ServiceProvider.GetRequiredService<AnalyticsService>().GetSummaryAsync(7, CancellationToken.None);

        var png = Reports.RevenueChart(summary);
        Assert.Equal([0x89, (byte)'P', (byte)'N', (byte)'G'], png[..4]);

        var xlsx = await scope.ServiceProvider.GetRequiredService<Reports>().ExcelAsync(summary, CancellationToken.None);
        using var workbook = new XLWorkbook(new MemoryStream(xlsx));
        Assert.Equal(["Сводка", "Заказы", "Выручка по дням", "Покупатели"], workbook.Worksheets.Select(w => w.Name));
        Assert.Equal(2, workbook.Worksheet("Заказы").LastRowUsed()!.RowNumber());
        Assert.Equal(8, workbook.Worksheet("Выручка по дням").LastRowUsed()!.RowNumber());
    }
}
