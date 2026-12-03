using System.Globalization;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using PayOnce.Customers;
using PayOnce.Data;
using PayOnce.Payments;
using ScottPlot;
using ScottPlot.TickGenerators;

namespace PayOnce.Analytics;

public sealed class Reports(AppDbContext db, SegmentService segments)
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
    private const string RubFormat = "#,##0 \"₽\"";

    // Palette sampled from the product cover: graphite, lavender, chrome. Y2K, but readable.
    private static readonly Color Graphite = Color.FromHex("#2f2d30");
    private static readonly Color GraphiteLight = Color.FromHex("#38353b");
    private static readonly Color Lavender = Color.FromHex("#c8b1e7");
    private static readonly Color LavenderBright = Color.FromHex("#e6d9fb");
    private static readonly Color Ink = Color.FromHex("#efeaf5");
    private static readonly Color InkMuted = Color.FromHex("#a9a2b2");

    // Bundled with the app: slim Linux containers have no fonts, and the chart labels are Cyrillic.
    private static readonly string? BundledFont = RegisterBundledFont();

    private static string? RegisterBundledFont()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts");
        var regular = Path.Combine(folder, "Inter-Regular.ttf");
        if (!File.Exists(regular))
            return null;

        ScottPlot.Fonts.AddFontFile("Inter", regular);
        var bold = Path.Combine(folder, "Inter-Bold.ttf");
        if (File.Exists(bold))
            ScottPlot.Fonts.AddFontFile("Inter", bold, bold: true);
        return "Inter";
    }

    /// <summary>Revenue by day as a PNG bar chart, rendered on the server for sending to Telegram.</summary>
    public static byte[] RevenueChart(AnalyticsSummary summary)
    {
        var plot = new Plot();
        if (BundledFont is not null)
            plot.Font.Set(BundledFont);
        else
            plot.Font.Automatic();
        plot.FigureBackground.Color = Graphite;
        plot.DataBackground.Color = GraphiteLight;
        plot.Axes.Color(InkMuted);

        var values = summary.RevenueByDay.Select(d => d.RevenueKopecks / 100.0).ToArray();
        var best = values.Length > 0 ? Array.IndexOf(values, values.Max()) : -1;

        var bars = plot.Add.Bars(values);
        for (var i = 0; i < bars.Bars.Count; i++)
        {
            var bar = bars.Bars[i];
            bar.FillColor = i == best ? LavenderBright : Lavender;
            bar.LineColor = Colors.White.WithAlpha(0.45);
            bar.LineWidth = 1;
        }

        // Only the best day carries a value label: one highlight, not a number on every bar.
        if (best >= 0 && values[best] > 0)
        {
            var label = plot.Add.Text($"{values[best].ToString("#,0", Ru)} ₽", best, values[best]);
            label.LabelFontColor = Ink;
            label.LabelFontSize = 15;
            label.LabelBold = true;
            label.LabelAlignment = Alignment.LowerCenter;
            label.OffsetY = -6;
        }

        // Label about seven days evenly, so the axis stays readable for 7, 30 and 90 days.
        var step = Math.Max(1, summary.RevenueByDay.Count / 7);
        var ticks = summary.RevenueByDay
            .Select((d, i) => (d, i))
            .Where(x => x.i % step == 0)
            .Select(x => new Tick(x.i, x.d.Day.ToString("d MMM", Ru)))
            .ToArray();
        plot.Axes.Bottom.TickGenerator = new NumericManual(ticks);
        plot.Axes.Bottom.MajorTickStyle.Length = 0;
        plot.Axes.Left.MinorTickStyle.Length = 0;
        plot.Axes.Left.MajorTickStyle.Length = 0;
        plot.Axes.Left.TickGenerator = new NumericAutomatic { LabelFormatter = v => (v / 1000).ToString("0", Ru) + " тыс" };
        plot.Axes.Bottom.TickLabelStyle.FontSize = 13;
        plot.Axes.Left.TickLabelStyle.FontSize = 13;
        plot.Axes.Margins(bottom: 0, top: 0.14);
        plot.Grid.XAxisStyle.MajorLineStyle.Width = 0;
        plot.Grid.YAxisStyle.MajorLineStyle.Color = Colors.White.WithAlpha(0.07);
        plot.Axes.Left.FrameLineStyle.Width = 0;
        plot.Axes.Right.FrameLineStyle.Width = 0;
        plot.Axes.Top.FrameLineStyle.Width = 0;
        plot.Axes.Bottom.FrameLineStyle.Color = Lavender.WithAlpha(0.5);

        plot.Title($"Выручка по дням · {(summary.RevenueKopecks / 100m).ToString("#,0", Ru)} ₽ за {summary.Days} дн.");
        plot.Axes.Title.Label.ForeColor = Lavender;
        plot.Axes.Title.Label.FontSize = 22;

        return plot.GetImageBytes(1000, 500, ImageFormat.Png);
    }

    /// <summary>Excel workbook for the period: summary, orders and revenue by day.</summary>
    public async Task<byte[]> ExcelAsync(AnalyticsSummary summary, CancellationToken ct)
    {
        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.CreatedAt >= summary.From && o.CreatedAt <= summary.To)
            .OrderByDescending(o => o.CreatedAt)
            .Select(o => new { o.Id, o.CreatedAt, o.Status, o.AmountKopecks, o.FailedAttempts, o.LastFailureReason, o.PaidAt })
            .ToListAsync(ct);

        using var workbook = new XLWorkbook();

        var s = workbook.Worksheets.Add("Сводка");
        s.Cell(1, 1).Value = $"Продажи с {summary.From:dd.MM.yyyy} по {summary.To:dd.MM.yyyy}";
        s.Cell(1, 1).Style.Font.Bold = true;
        var rows = new (string Name, XLCellValue Value, string? Format)[]
        {
            ("Выручка", summary.RevenueKopecks / 100m, RubFormat),
            ("Оплат", summary.Payments, null),
            ("Спасено после отказа (оплатили со 2-й попытки)", summary.RecoveredRevenueKopecks / 100m, RubFormat),
            ("Спасённых покупок", summary.RecoveredPayments, null),
            ("Успешных платежей", summary.PaymentSuccessRate ?? 0, "0.0%"),
            ("Отсечено дублей уведомлений", summary.DuplicatesBlocked, null),
        };
        var r = 3;
        foreach (var (name, value, format) in rows)
        {
            s.Cell(r, 1).Value = name;
            s.Cell(r, 2).Value = value;
            if (format is not null) s.Cell(r, 2).Style.NumberFormat.Format = format;
            r++;
        }

        r++;
        s.Cell(r, 1).Value = "Шаг воронки";
        s.Cell(r, 2).Value = "Людей";
        s.Cell(r, 3).Value = "Конверсия с прошлого шага";
        s.Range(r, 1, r, 3).Style.Font.Bold = true;
        foreach (var stage in summary.Funnel)
        {
            r++;
            s.Cell(r, 1).Value = stage.Title;
            s.Cell(r, 2).Value = stage.Users;
            if (stage.ConversionFromPrevious is { } c)
            {
                s.Cell(r, 3).Value = c;
                s.Cell(r, 3).Style.NumberFormat.Format = "0.0%";
            }
        }
        s.Columns().AdjustToContents();

        var o = workbook.Worksheets.Add("Заказы");
        string[] headers = ["Заказ", "Создан (UTC)", "Статус", "Сумма", "Неудачных попыток", "Причина последнего отказа", "Оплачен (UTC)"];
        for (var i = 0; i < headers.Length; i++)
            o.Cell(1, i + 1).Value = headers[i];
        var row = 2;
        foreach (var order in orders)
        {
            o.Cell(row, 1).Value = order.Id.ToString("N")[..8];
            o.Cell(row, 2).Value = order.CreatedAt;
            o.Cell(row, 3).Value = order.Status switch
            {
                OrderStatus.Paid => "Оплачен",
                OrderStatus.Failed => "Отказ",
                _ => "Ожидает оплаты",
            };
            o.Cell(row, 4).Value = order.AmountKopecks / 100m;
            o.Cell(row, 5).Value = order.FailedAttempts;
            o.Cell(row, 6).Value = order.LastFailureReason is null ? "" : FailureReasons.Describe(order.LastFailureReason);
            if (order.PaidAt is { } paidAt) o.Cell(row, 7).Value = paidAt;
            row++;
        }
        o.Column(2).Style.DateFormat.Format = "dd.MM.yyyy HH:mm";
        o.Column(7).Style.DateFormat.Format = "dd.MM.yyyy HH:mm";
        o.Column(4).Style.NumberFormat.Format = RubFormat;
        FormatTable(o, headers.Length, row - 1);

        var d = workbook.Worksheets.Add("Выручка по дням");
        d.Cell(1, 1).Value = "День";
        d.Cell(1, 2).Value = "Выручка";
        d.Cell(1, 3).Value = "Оплат";
        row = 2;
        foreach (var day in summary.RevenueByDay)
        {
            d.Cell(row, 1).Value = day.Day.ToDateTime(TimeOnly.MinValue);
            d.Cell(row, 2).Value = day.RevenueKopecks / 100m;
            d.Cell(row, 3).Value = day.Payments;
            row++;
        }
        d.Column(1).Style.DateFormat.Format = "dd.MM.yyyy";
        d.Column(2).Style.NumberFormat.Format = RubFormat;
        FormatTable(d, 3, row - 1);

        CustomersSheet(workbook.Worksheets.Add("Покупатели"), await segments.GetRowsAsync(null, ct));

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    /// <summary>One segment as its own file: the list the seller works through by hand.</summary>
    public async Task<byte[]> CustomersExcelAsync(Segment segment, CancellationToken ct)
    {
        using var workbook = new XLWorkbook();
        CustomersSheet(workbook.Worksheets.Add("Покупатели"), await segments.GetRowsAsync(segment, ct));
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void CustomersSheet(IXLWorksheet sheet, IReadOnlyList<CustomerRow> rows)
    {
        string[] headers = ["Имя", "Username", "Chat id", "Ссылка", "Этап", "Причина отказа", "Доступ до", "Модулей открыто",
            "Заблокировал бота", "Отписан от напоминаний", "Последнее напоминание", "Первый визит (UTC)", "Демо"];
        for (var i = 0; i < headers.Length; i++)
            sheet.Cell(1, i + 1).Value = headers[i];

        var row = 2;
        foreach (var r in rows)
        {
            sheet.Cell(row, 1).Value = r.FirstName ?? "";
            sheet.Cell(row, 2).Value = r.Username is null ? "" : "@" + r.Username;
            sheet.Cell(row, 3).Value = r.ChatId.ToString(CultureInfo.InvariantCulture);
            if (r.Username is not null)
                { sheet.Cell(row, 4).Value = $"t.me/{r.Username}"; sheet.Cell(row, 4).SetHyperlink(new XLHyperlink($"https://t.me/{r.Username}")); }
            sheet.Cell(row, 5).Value = SegmentService.Title(r.Segment);
            sheet.Cell(row, 6).Value = r.FailureReason ?? "";
            if (r.AccessUntil is { } until) sheet.Cell(row, 7).Value = until;
            sheet.Cell(row, 8).Value = r.ModulesUnlocked;
            sheet.Cell(row, 9).Value = r.BlockedAt is null ? "" : "да";
            sheet.Cell(row, 10).Value = r.RemindersOptOut ? "да" : "";
            if (r.LastReminderAt is { } reminded) sheet.Cell(row, 11).Value = reminded;
            sheet.Cell(row, 12).Value = r.CreatedAt;
            sheet.Cell(row, 13).Value = r.IsDemo ? "да" : "";
            row++;
        }

        sheet.Column(7).Style.DateFormat.Format = "dd.MM.yyyy";
        sheet.Column(11).Style.DateFormat.Format = "dd.MM.yyyy HH:mm";
        sheet.Column(12).Style.DateFormat.Format = "dd.MM.yyyy HH:mm";
        FormatTable(sheet, headers.Length, row - 1);
    }

    private static void FormatTable(IXLWorksheet sheet, int columns, int lastRow)
    {
        sheet.Range(1, 1, 1, columns).Style.Font.Bold = true;
        sheet.Range(1, 1, 1, columns).Style.Fill.BackgroundColor = XLColor.FromHtml("#d7e8e5");
        if (lastRow > 1)
            sheet.Range(1, 1, lastRow, columns).SetAutoFilter();
        sheet.SheetView.FreezeRows(1);
        sheet.Columns().AdjustToContents();
    }
}
