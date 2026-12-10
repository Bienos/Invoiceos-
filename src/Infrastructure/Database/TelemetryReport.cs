using Dapper;
using Npgsql;

namespace InvoiceOS.Infrastructure.Database;

/// <summary>One line of the aggregate product telemetry report. <see cref="Gauge"/> metrics report their latest value in the window,
/// event metrics the sum of their daily counts.</summary>
public sealed record TelemetryLine(string Metric, long Value, bool Gauge, DateOnly? LastDay);

/// <summary>Operator report over <c>app.telemetry_daily</c> (migrations 0006/0033): aggregate counts only, no office, user or amount.
/// Funnel ratios divide counts of the same window and are not cohort-based: an office created before the window can reach a
/// milestone inside it.</summary>
public static class TelemetryReport
{
    /// <summary>Metrics in funnel order (the order of the report).</summary>
    public static readonly string[] Metrics =
    [
        "office_created", "trial_started", "first_company", "first_connection", "first_import", "first_sync", "first_recon", "first_rule_set",
        "first_invoice", "subscription_activated", "weekly_active_office", "support_request",
    ];

    private static readonly HashSet<string> Gauges = ["weekly_active_office"];

    public static async Task<IReadOnlyList<TelemetryLine>> BuildAsync(string connectionString, int days, DateOnly today, CancellationToken ct)
    {
        if (days is < 1 or > 366) throw new ArgumentOutOfRangeException(nameof(days), "days must be between 1 and 366.");
        await using var c = new NpgsqlConnection(connectionString);
        var rows = (await c.QueryAsync<(string Metric, DateTime Day, long Count)>(new CommandDefinition(
            "SELECT metric, day, count FROM app.telemetry_daily WHERE day > @from AND day <= @today ORDER BY day",
            new { from = today.AddDays(-days), today }, cancellationToken: ct))).ToList();
        return Metrics.Select(m =>
        {
            var mine = rows.Where(r => r.Metric == m).ToList();
            var last = mine.Count == 0 ? (DateOnly?)null : DateOnly.FromDateTime(mine[^1].Day);
            var value = Gauges.Contains(m) ? (mine.Count == 0 ? 0 : mine[^1].Count) : mine.Sum(r => r.Count);
            return new TelemetryLine(m, value, Gauges.Contains(m), last);
        }).ToList();
    }

    /// <summary>Share of <paramref name="numerator"/> in <paramref name="denominator"/>, or null when the denominator is zero
    /// (unknown, not 0 %).</summary>
    public static decimal? Ratio(IReadOnlyList<TelemetryLine> lines, string numerator, string denominator)
    {
        var d = lines.Single(l => l.Metric == denominator).Value;
        return d == 0 ? null : Math.Round(100m * lines.Single(l => l.Metric == numerator).Value / d, 1, MidpointRounding.ToEven);
    }
}
