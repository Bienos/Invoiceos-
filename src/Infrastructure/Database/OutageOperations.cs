using Dapper;
using Npgsql;

namespace InvoiceOS.Infrastructure.Database;

public sealed record OutageRow(Guid Id, string Mode, DateOnly StartDate, DateOnly? EndDate, bool TotalFailure, string OfficialReference,
    string Environment, string Status, string EnteredBy, string? ApprovedBy, string? ClosedBy);

/// <summary>Operator commands for KSeF outage declarations (runbook §7, migration 0025). Connects as invoiceos_owner; four-eyes and
/// validation are enforced by the database functions, not by this class.</summary>
public static class OutageOperations
{
    private static readonly string[] Modes = ["OfflineUnavailability", "Emergency"];
    private static readonly string[] Environments = ["DEMO", "TEST", "PROD"];

    public static string Operator(string? name) =>
        name is { Length: >= 3 and <= 100 } n && n.Trim() == n ? n : throw new InvalidOperationException("--operator must be 3-100 characters without surrounding spaces.");

    public static async Task<Guid> ProposeAsync(string ownerCs, string mode, DateOnly start, DateOnly? end, bool totalFailure, string reference,
        string environment, string op, CancellationToken ct)
    {
        if (!Modes.Contains(mode)) throw new InvalidOperationException("--mode must be OfflineUnavailability or Emergency.");
        if (!Environments.Contains(environment)) throw new InvalidOperationException("--environment must be DEMO, TEST or PROD.");
        await using var c = new NpgsqlConnection(ownerCs);
        return await c.ExecuteScalarAsync<Guid>(new CommandDefinition("SELECT app.outage_propose(@mode, @start, @end, @totalFailure, @reference, @environment, @op)",
            new { mode, start, end, totalFailure, reference, environment, op = Operator(op) }, cancellationToken: ct));
    }

    public static async Task<string> DecideAsync(string ownerCs, Guid id, string op, bool approve, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(ownerCs);
        return await c.ExecuteScalarAsync<string>(new CommandDefinition("SELECT app.outage_decide(@id, @op, @approve)",
            new { id, op = Operator(op), approve }, cancellationToken: ct)) ?? "";
    }

    public static async Task CloseAsync(string ownerCs, Guid id, DateOnly end, string op, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(ownerCs);
        await c.ExecuteAsync(new CommandDefinition("SELECT app.outage_close(@id, @end, @op)", new { id, end, op = Operator(op) }, cancellationToken: ct));
    }

    public static async Task<IReadOnlyList<OutageRow>> ListAsync(string ownerCs, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(ownerCs);
        return (await c.QueryAsync<OutageRow>(new CommandDefinition("""
            SELECT id, mode, start_date AS startdate, end_date AS enddate, total_failure AS totalfailure, official_reference AS officialreference,
                   environment, status, entered_by AS enteredby, approved_by AS approvedby, closed_by AS closedby
            FROM app.outage_declarations ORDER BY entered_at DESC LIMIT 100
            """, cancellationToken: ct))).ToList();
    }
}
