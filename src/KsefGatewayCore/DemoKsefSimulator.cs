using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Dapper;
using InvoiceOS.Domain.Billing;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.KsefContracts;

namespace InvoiceOS.KsefGateway;

/// <summary>
/// Synthetic KSeF simulator for DEMO companies (InvoiceOS "DEMO", not the Ministry's pre-production environment of the same name).
/// It never contacts KSeF and never produces documents that could pass as official: KSeF numbers start with "DEMO-", UPO documents are
/// marked as demonstration confirmations, and status descriptions start with "[DEMO]". Status codes reuse the official SDK constants so the
/// rest of the system exercises its real mapping. State lives in the sim schema (role invoiceos_sim) under RLS per tenant/company.
///
/// Fault injection (DEMO only), triggered by a marker anywhere in the invoice XML (e.g. a line description):
///   [DEMO-FAULT:UNKNOWN] — the invoice is registered but the send response is "lost" (outcome unknown → reconciliation finds it by hash)
///   [DEMO-FAULT:LOST]    — the request is "lost" before registration (outcome unknown → reconciliation proves absence)
///   [DEMO-FAULT:REJECT]  — registered with a semantic validation error (status 450)
///   [DEMO-FAULT:SLOW]    — processing takes 2 minutes (status checks report PROCESSING)
/// </summary>
public sealed class DemoKsefSimulator(ScopedDb sim, TimeProvider time) : IKsefAdapter
{
    public const int PageSize = 100;
    public const int PackageLimit = 250;
    private const string Prefix = "[DEMO] ";

    public async Task<bool> PingAsync(CancellationToken ct)
    {
        try { return await sim.WithoutScopeAsync(conn => conn.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", cancellationToken: ct)), ct) == 1; }
        catch (Npgsql.NpgsqlException) { return false; }
    }

    private static string Dir(string subjectType) => subjectType switch { "Subject1" => "OUTGOING", "Subject2" => "INCOMING", _ => "NONE" };

    // ------------------------------------------------------------------ read side

    public async Task<StartExportResponse> StartExportAsync(GatewayCall call, StartExportRequest r, CancellationToken ct)
    {
        var c = call.Connection;
        var reference = "DEMO-EXP-" + Guid.CreateVersion7().ToString("N");
        var now = time.GetUtcNow();
        await sim.InScopeAsync(c.TenantId, c.CompanyId, async (conn, tx) =>
        {
            if (r.SubjectType == "Subject2") await SeedIncomingAsync(conn, tx, c, call.Context.ContextNip, now, ct);
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO sim.exports (tenant_id, company_id, reference_number, subject_type, window_from, window_to, hwm)
                VALUES (@t, @c, @reference, @st, @from, @to, @hwm)
                """, new { t = c.TenantId, c = c.CompanyId, reference, st = r.SubjectType, from = r.From, to = r.To, hwm = now.AddSeconds(-2) }, tx, cancellationToken: ct));
            return 0;
        }, ct);
        return new StartExportResponse(reference);
    }

    private sealed record ExportRow(string SubjectType, DateTimeOffset WindowFrom, DateTimeOffset? WindowTo, DateTimeOffset Hwm);
    private sealed record PackRow(Guid Id, DateTimeOffset Psd);

    private static async Task<(ExportRow Export, List<PackRow> Rows, bool Truncated)> PackageAsync(Npgsql.NpgsqlConnection conn, Npgsql.NpgsqlTransaction tx, string reference, CancellationToken ct)
    {
        var exp = await conn.QuerySingleOrDefaultAsync<ExportRow>(new CommandDefinition(
            "SELECT subject_type, window_from, window_to, hwm FROM sim.exports WHERE reference_number = @reference", new { reference }, tx, cancellationToken: ct))
            ?? throw new GatewayFault(404, "EXPORT_NOT_FOUND", "Export reference is unknown for this connection.");
        var rows = (await conn.QueryAsync<PackRow>(new CommandDefinition("""
            SELECT id, permanent_storage_date AS psd FROM sim.invoices
            WHERE direction = @dir AND status_code = 200 AND permanent_storage_date >= @from AND permanent_storage_date <= @hwm
              AND (@to::timestamptz IS NULL OR permanent_storage_date <= @to)
            ORDER BY permanent_storage_date, id LIMIT @lim
            """, new { dir = Dir(exp.SubjectType), from = exp.WindowFrom, hwm = exp.Hwm, to = exp.WindowTo, lim = PackageLimit + 1 }, tx, cancellationToken: ct))).ToList();
        var truncated = rows.Count > PackageLimit;
        if (truncated) rows.RemoveAt(rows.Count - 1);
        return (exp, rows, truncated);
    }

    public Task<ExportStatusResponse> ExportStatusAsync(GatewayCall call, string reference, CancellationToken ct) =>
        sim.InScopeAsync(call.Connection.TenantId, call.Connection.CompanyId, async (conn, tx) =>
        {
            var (exp, rows, truncated) = await PackageAsync(conn, tx, reference, ct);
            return new ExportStatusResponse("READY", 200, Prefix + "Eksport zakończony", truncated,
                rows.Count > 0 ? rows[^1].Psd : null, exp.Hwm, rows.Count, (rows.Count + PageSize - 1) / PageSize);
        }, ct);

    private sealed record SimInvoice(string KsefNumber, byte[] Xml, string Sha256Hex, string HashB64, DateTimeOffset? PermanentStorageDate);

    public Task<ExportPartResponse> ExportPartAsync(GatewayCall call, string reference, int partIndex, CancellationToken ct) =>
        sim.InScopeAsync(call.Connection.TenantId, call.Connection.CompanyId, async (conn, tx) =>
        {
            var (_, rows, _) = await PackageAsync(conn, tx, reference, ct);
            var ids = rows.Skip(partIndex * PageSize).Take(PageSize).Select(x => x.Id).ToArray();
            if (partIndex < 0 || (ids.Length == 0 && partIndex > 0)) throw new GatewayFault(404, "EXPORT_PART_NOT_FOUND", "Part index out of range.");
            var invoices = (await conn.QueryAsync<SimInvoice>(new CommandDefinition("""
                SELECT ksef_number, xml, sha256_hex, hash_b64, permanent_storage_date FROM sim.invoices WHERE id = ANY(@ids)
                ORDER BY permanent_storage_date, id
                """, new { ids }, tx, cancellationToken: ct))).ToList();
            return new ExportPartResponse(partIndex,
                invoices.Select(i => new ExportedInvoice(i.KsefNumber, Convert.ToBase64String(i.Xml), i.Sha256Hex, i.PermanentStorageDate, i.HashB64)).ToList(),
                invoices.Select(i => i.KsefNumber).ToList(), []);
        }, ct);

    /// <summary>Deterministic synthetic incoming invoices for a demo company (seeded once): three synthetic suppliers, eight invoices over the
    /// last 25 days. All NIPs are synthetic (prefix 99) and all values are fictitious.</summary>
    private async Task SeedIncomingAsync(Npgsql.NpgsqlConnection conn, Npgsql.NpgsqlTransaction tx, ConnectionRef c, string buyerNip, DateTimeOffset now, CancellationToken ct)
    {
        var inserted = await conn.ExecuteAsync(new CommandDefinition(
            "INSERT INTO sim.seeds (tenant_id, company_id) VALUES (@t, @c) ON CONFLICT DO NOTHING", new { t = c.TenantId, c = c.CompanyId }, tx, cancellationToken: ct));
        if (inserted == 0) return;
        var seed = BitConverter.ToInt32(SHA256.HashData(c.CompanyId.ToByteArray()), 0) & 0x7FFFFFFF;
        var rng = new Random(seed);
        string[] suppliers = ["Biuro Rachunkowe DEMO Sp. z o.o.", "Hurtownia Papiernicza DEMO S.A.", "Usługi IT DEMO Sp. j."];
        string[] items = ["Usługi księgowe DEMO", "Papier biurowy A4 (DEMO)", "Abonament oprogramowania DEMO", "Serwis sprzętu DEMO"];
        var buyer = new Party(buyerNip, "Firma DEMO", "PL", "ul. Przykładowa 1", "00-001 Warszawa");
        for (var i = 0; i < 8; i++)
        {
            var s = i % suppliers.Length;
            var sellerNip = Nip.Synthetic(seed % 100000 + s + 7);
            var psd = now.AddDays(-25 + i * 3).AddHours(-rng.Next(1, 20));
            var issue = DateOnly.FromDateTime(psd.UtcDateTime);
            var qty = rng.Next(1, 5);
            var price = Math.Round((decimal)rng.Next(5000, 90000) / 100m, 2);
            var draft = new InvoiceDraft
            {
                Kind = InvoiceKind.Vat,
                Number = $"FZ/DEMO/{i + 1:000}/{issue.Year}",
                IssueDate = issue,
                SaleDate = issue,
                Currency = CurrencyCode.Pln,
                Seller = new Party(sellerNip, suppliers[s], "PL", $"ul. Testowa {s + 1}", "00-950 Warszawa"),
                Buyer = buyer,
                Lines = [new InvoiceLineInput(items[rng.Next(items.Length)], "szt.", qty, price, "23")],
                PaymentDueDate = issue.AddDays(14),
            };
            var built = Fa3Builder.Build(draft, psd);
            await InsertAsync(conn, tx, c, "INCOMING", sellerNip, buyerNip, draft.Number, issue, built.Xml, null, null, false, 200, Prefix + "Faktura przyjęta", psd, psd, ct);
        }
    }

    private static string DemoKsefNumber(string sellerNip, DateTimeOffset at) =>
        $"DEMO-{sellerNip}-{at.UtcDateTime:yyyyMMdd}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(6))}";

    private static async Task<string?> InsertAsync(Npgsql.NpgsqlConnection conn, Npgsql.NpgsqlTransaction tx, ConnectionRef c, string direction, string sellerNip, string? buyerNip,
        string number, DateOnly? issueDate, byte[] xml, string? session, string? element, bool offline, int code, string description, DateTimeOffset received, DateTimeOffset ready,
        CancellationToken ct)
    {
        var ksef = code == 200 ? DemoKsefNumber(sellerNip, ready) : null;
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO sim.invoices (tenant_id, company_id, id, direction, seller_nip, buyer_nip, invoice_number, issue_date, ksef_number, xml, sha256_hex, hash_b64,
              session_reference, element_reference, offline, status_code, status_description, received_at, ready_at, permanent_storage_date)
            VALUES (@t, @c, @id, @direction, @sellerNip, @buyerNip, @number, @issueDate, @ksef, @xml, @sha, @b64, @session, @element, @offline, @code, @description,
              @received, @ready, @psd)
            """, new
        {
            t = c.TenantId, c = c.CompanyId, id = Guid.CreateVersion7(), direction, sellerNip, buyerNip, number, issueDate, ksef, xml,
            sha = Hashing.Sha256Hex(xml), b64 = Hashing.Sha256Base64(xml), session, element, offline, code, description, received, ready,
            psd = code == 200 ? ready : (DateTimeOffset?)null,
        }, tx, cancellationToken: ct));
        return ksef;
    }

    // ------------------------------------------------------------------ write side

    public async Task<SubmitInvoiceResponse> SubmitAsync(GatewayCall call, SubmitInvoiceRequest r, byte[] xml, CancellationToken ct)
    {
        var c = call.Connection;
        var text = Encoding.UTF8.GetString(xml);
        if (text.Contains("[DEMO-FAULT:LOST]", StringComparison.Ordinal)) throw GatewayFault.OutcomeUnknown("[DEMO] simulated connection loss before registration");
        var now = time.GetUtcNow();
        var parsed = Fa3Parser.Parse(xml, call.Context.ContextNip, SourceSystem.Ksef, null);
        var doc = parsed.Document;
        var seller = doc?.IssuerNip.Value;
        var number = doc?.InvoiceNumber.Value ?? "(brak numeru)";
        DateOnly? issue = doc is not null && doc.IssueDate.IsPresent ? doc.IssueDate.Value : null;

        int code; string description;
        if (!parsed.Supported || doc is null) { code = 430; description = Prefix + "Błąd weryfikacji pliku faktury: " + (parsed.UnsupportedReason ?? "nieobsługiwany dokument"); }
        else if (seller != call.Context.ContextNip) { code = 410; description = Prefix + "Sprzedawca na fakturze nie odpowiada kontekstowi połączenia"; }
        else if (text.Contains("[DEMO-FAULT:REJECT]", StringComparison.Ordinal)) { code = 450; description = Prefix + "Symulowany błąd weryfikacji semantyki"; }
        else { code = 200; description = Prefix + "Faktura przyjęta (dokument demonstracyjny)"; }

        var (session, element) = await sim.InScopeAsync(c.TenantId, c.CompanyId, async (conn, tx) =>
        {
            if (code == 200)
            {
                var duplicate = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                    "SELECT EXISTS (SELECT 1 FROM sim.invoices WHERE direction = 'OUTGOING' AND seller_nip = @seller AND invoice_number = @number AND status_code = 200)",
                    new { seller, number }, tx, cancellationToken: ct));
                if (duplicate) { code = 440; description = Prefix + "Duplikat faktury (reguła symulatora: ten sam NIP sprzedawcy i numer)"; }
            }
            var sessionRef = await conn.QuerySingleOrDefaultAsync<string?>(new CommandDefinition("""
                SELECT reference_number FROM sim.sessions WHERE connection_id = @conn AND closed_at IS NULL AND opened_at > now() - interval '30 minutes'
                ORDER BY opened_at DESC LIMIT 1
                """, new { conn = c.ConnectionId }, tx, cancellationToken: ct));
            if (sessionRef is null)
            {
                sessionRef = "DEMO-SES-" + Guid.CreateVersion7().ToString("N");
                await conn.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO sim.sessions (tenant_id, company_id, connection_id, reference_number) VALUES (@t, @c, @conn, @sessionRef)",
                    new { t = c.TenantId, c = c.CompanyId, conn = c.ConnectionId, sessionRef }, tx, cancellationToken: ct));
            }
            var elementRef = "DEMO-EL-" + Guid.CreateVersion7().ToString("N");
            var ready = text.Contains("[DEMO-FAULT:SLOW]", StringComparison.Ordinal) ? now.AddMinutes(2) : now;
            await InsertAsync(conn, tx, c, "OUTGOING", seller ?? call.Context.ContextNip, doc?.BuyerNip.Value, number, issue, xml, sessionRef, elementRef, r.Offline,
                code, description, now, ready, ct);
            return (sessionRef, elementRef);
        }, ct);

        if (text.Contains("[DEMO-FAULT:UNKNOWN]", StringComparison.Ordinal)) throw GatewayFault.OutcomeUnknown("[DEMO] simulated response loss after registration");
        return new SubmitInvoiceResponse("SENT", session, element, 100, Prefix + "Faktura przyjęta do dalszego przetwarzania");
    }

    private sealed record StatusRow(string? KsefNumber, int StatusCode, string StatusDescription, DateTimeOffset ReadyAt, DateTimeOffset ReceivedAt,
        string InvoiceNumber, string SellerNip, string Sha256Hex, string? SessionReference, bool UpoLate);

    /// <summary>[DEMO-FAULT:UPO_LATE]: the confirmation becomes downloadable this long after acceptance.</summary>
    public static readonly TimeSpan DemoUpoLateDelay = TimeSpan.FromMinutes(2);

    public Task<SubmissionStatusResponse> StatusAsync(GatewayCall call, SubmissionStatusRequest r, CancellationToken ct) =>
        sim.InScopeAsync(call.Connection.TenantId, call.Connection.CompanyId, async (conn, tx) =>
        {
            var row = await conn.QuerySingleOrDefaultAsync<StatusRow>(new CommandDefinition("""
                SELECT ksef_number, status_code, status_description, ready_at, received_at, invoice_number, seller_nip, sha256_hex, session_reference,
                       position(convert_to('[DEMO-FAULT:UPO_LATE]', 'UTF8') in xml) > 0 AS upo_late
                FROM sim.invoices WHERE element_reference = @el AND direction = 'OUTGOING'
                """, new { el = r.ElementReference }, tx, cancellationToken: ct));
            if (row is null) return new SubmissionStatusResponse("UNKNOWN", null, Prefix + "Nieznany numer referencyjny", null, null, null);
            if (row.ReadyAt > time.GetUtcNow()) return new SubmissionStatusResponse("PROCESSING", 150, Prefix + "Trwa przetwarzanie", null, null, null);
            var status = KsefStatusMapping.SessionInvoiceStatus(row.StatusCode);
            string? upo = null;
            if (status == "ACCEPTED" && (!row.UpoLate || time.GetUtcNow() >= row.ReadyAt + DemoUpoLateDelay)) upo = Convert.ToBase64String(DemoUpo(row));
            return new SubmissionStatusResponse(status, row.StatusCode, row.StatusDescription, row.KsefNumber, status == "ACCEPTED" ? row.ReadyAt : null, upo);
        }, ct);

    private static byte[] DemoUpo(StatusRow row)
    {
        XNamespace ns = "urn:invoiceos:demo:potwierdzenie:1";
        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement(ns + "DemoPotwierdzenie",
            new XElement(ns + "Uwaga", "DOKUMENT DEMONSTRACYJNY InvoiceOS — nie jest Urzędowym Poświadczeniem Odbioru (UPO) Ministerstwa Finansów."),
            new XElement(ns + "NumerKSeFDemo", row.KsefNumber),
            new XElement(ns + "NumerFaktury", row.InvoiceNumber),
            new XElement(ns + "NipSprzedawcy", row.SellerNip),
            new XElement(ns + "SkrotSHA256", row.Sha256Hex),
            new XElement(ns + "SesjaDemo", row.SessionReference),
            new XElement(ns + "DataPrzyjecia", row.ReadyAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))));
        using var ms = new MemoryStream();
        doc.Save(ms);
        return ms.ToArray();
    }

    public Task<LookupByHashResponse> LookupByHashAsync(GatewayCall call, LookupByHashRequest r, CancellationToken ct) =>
        sim.InScopeAsync(call.Connection.TenantId, call.Connection.CompanyId, async (conn, tx) =>
        {
            var ksef = await conn.QuerySingleOrDefaultAsync<string?>(new CommandDefinition("""
                SELECT ksef_number FROM sim.invoices
                WHERE direction = 'OUTGOING' AND status_code = 200 AND seller_nip = @nip AND sha256_hex = @sha
                  AND (issue_date IS NULL OR issue_date BETWEEN @from::date AND @to::date)
                ORDER BY received_at LIMIT 1
                """, new { nip = r.SellerNip, sha = r.XmlSha256Hex.ToLowerInvariant(), from = r.IssuedFrom.UtcDateTime, to = r.IssuedTo.UtcDateTime }, tx, cancellationToken: ct));
            // The simulator sees all of its own registrations, so a miss is conclusive.
            return ksef is not null ? new LookupByHashResponse(true, true, ksef, null) : new LookupByHashResponse(false, true, null, "DEMO_SIMULATOR_COMPLETE_VIEW");
        }, ct);

    public Task CloseSessionAsync(GatewayCall call, string sessionReference, CancellationToken ct) =>
        sim.InScopeAsync(call.Connection.TenantId, call.Connection.CompanyId, (conn, tx) => conn.ExecuteAsync(new CommandDefinition(
            "UPDATE sim.sessions SET closed_at = now() WHERE reference_number = @sessionReference AND closed_at IS NULL", new { sessionReference }, tx, cancellationToken: ct)), ct);
}
