using System.Text.Json;
using System.Text.Json.Serialization;
using InvoiceOS.Domain.Common;
using InvoiceOS.Domain.Documents;
using InvoiceOS.Infrastructure.Database;

namespace InvoiceOS.Infrastructure.Features.Connect;

public sealed record DocumentToInsert(
    Guid Id,
    string Source,
    Guid? OriginalObjectId,
    byte[] OriginalSha256,
    string? ExternalId,
    NormalizedDocument Doc,
    DateTimeOffset? KsefAcquiredAt = null);

/// <summary>Batch insert of immutable normalized documents (INSERT … SELECT unnest; COPY is unavailable under RLS).</summary>
public static class DocumentWriter
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string DirectionText(DocumentDirection d) => d switch
    {
        DocumentDirection.Outgoing => "OUTGOING",
        DocumentDirection.Incoming => "INCOMING",
        DocumentDirection.ThirdParty => "THIRD_PARTY",
        _ => "UNKNOWN",
    };

    public static string PostingText(ErpPostingState p) => p switch
    {
        ErpPostingState.Buffer => "BUFFER",
        ErpPostingState.Posted => "POSTED",
        _ => "UNKNOWN",
    };

    public static string SourceText(SourceSystem s) => s switch
    {
        SourceSystem.Ksef => "KSEF",
        SourceSystem.ManualXml => "MANUAL_XML",
        SourceSystem.Erp => "ERP",
        _ => "BILLING",
    };

    private static string GrossStatus(FieldValue<decimal> v) => v.Status switch
    {
        FieldStatus.Present => "PRESENT",
        FieldStatus.Invalid => "INVALID",
        FieldStatus.NotApplicable => "NOT_APPLICABLE",
        _ => "MISSING",
    };

    private static T? Val<T>(FieldValue<T> v) where T : class => v.Status == FieldStatus.Present ? v.Value : null;
    private static DateOnly? Date(FieldValue<DateOnly> v) => v.Status == FieldStatus.Present ? v.Value : null;
    private static decimal? Dec(FieldValue<decimal> v) => v.Status == FieldStatus.Present ? v.Value : null;

    private static string? Clip(string? v, int max) => v is null ? null : v.Length <= max ? v : v[..max];

    /// <summary>Inserts documents; duplicates (same KSeF number / same manual source hash / same ERP external id in a snapshot) are
    /// skipped, never overwritten. Returns the ids actually inserted.</summary>
    public static async Task<IReadOnlyList<Guid>> InsertBatchAsync(DbSession s, Guid companyId, Guid snapshotId, IReadOnlyList<DocumentToInsert> docs, bool isDemo)
    {
        if (docs.Count == 0) return [];
        var ids = docs.Select(d => d.Id).ToArray();
        var inserted = await s.QueryAsync<Guid>("""
            INSERT INTO app.documents (tenant_id, company_id, id, source, snapshot_id, original_object_id, original_sha256, external_id, ksef_number, invoice_number,
              document_type, direction, issuer_nip, issuer_name, buyer_nip, buyer_name, issue_date, currency, net_total, vat_total, gross_total, gross_status,
              posting_state, out_of_ksef_scope, corrected_ksef_numbers, schema_version, parser_version, normalized, is_demo, ksef_acquired_at)
            SELECT app.tenant_id(), @companyId, u.id, u.source, @snapshotId, u.obj, u.sha, u.ext, u.ksef, u.num, u.dtype, u.dir, u.inip, u.iname, u.bnip, u.bname,
                   u.idate, u.cur, u.net, u.vat, u.gross, u.gstatus, u.posting, u.oos, ARRAY(SELECT jsonb_array_elements_text(u.corr::jsonb)), u.schema, u.parser,
                   u.norm::jsonb, @isDemo, u.acq
            FROM unnest(@ids, @sources, @objs, @shas, @exts, @ksefs, @nums, @dtypes, @dirs, @inips, @inames, @bnips, @bnames, @idates, @curs, @nets, @vats,
                        @grosses, @gstatuses, @postings, @ooss, @corrs, @schemas, @parsers, @norms, @acqs)
                 AS u(id, source, obj, sha, ext, ksef, num, dtype, dir, inip, iname, bnip, bname, idate, cur, net, vat, gross, gstatus, posting, oos, corr, schema, parser, norm, acq)
            ON CONFLICT DO NOTHING
            RETURNING id
            """, new
        {
            companyId, snapshotId, isDemo, ids,
            sources = docs.Select(d => d.Source).ToArray(),
            objs = docs.Select(d => d.OriginalObjectId).ToArray(),
            shas = docs.Select(d => d.OriginalSha256).ToArray(),
            exts = docs.Select(d => Clip(d.ExternalId, 200)).ToArray(),
            ksefs = docs.Select(d => Clip(Val(d.Doc.KsefNumber), 64)).ToArray(),
            nums = docs.Select(d => Clip(Val(d.Doc.InvoiceNumber), 256)).ToArray(),
            dtypes = docs.Select(d => Clip(Val(d.Doc.DocumentType), 20)).ToArray(),
            dirs = docs.Select(d => DirectionText(d.Doc.Direction)).ToArray(),
            inips = docs.Select(d => Clip(Val(d.Doc.IssuerNip), 32)).ToArray(),
            inames = docs.Select(d => Clip(Val(d.Doc.IssuerName), 512)).ToArray(),
            bnips = docs.Select(d => Clip(Val(d.Doc.BuyerNip), 32)).ToArray(),
            bnames = docs.Select(d => Clip(Val(d.Doc.BuyerName), 512)).ToArray(),
            idates = docs.Select(d => Date(d.Doc.IssueDate)).ToArray(),
            curs = docs.Select(d => Val(d.Doc.Currency) is { } c && CurrencyCode.TryParse(c, out _) ? c : null).ToArray(),
            nets = docs.Select(d => Dec(d.Doc.NetTotalDerived)).ToArray(),
            vats = docs.Select(d => Dec(d.Doc.VatTotalDerived)).ToArray(),
            grosses = docs.Select(d => Dec(d.Doc.GrossTotal)).ToArray(),
            gstatuses = docs.Select(d => GrossStatus(d.Doc.GrossTotal)).ToArray(),
            postings = docs.Select(d => PostingText(d.Doc.PostingState)).ToArray(),
            ooss = docs.Select(d => d.Doc.OutOfKsefScope).ToArray(),
            corrs = docs.Select(d => JsonSerializer.Serialize(d.Doc.CorrectedKsefNumbers)).ToArray(),
            schemas = docs.Select(d => d.Doc.SchemaVersion).ToArray(),
            parsers = docs.Select(d => d.Doc.ParserVersion).ToArray(),
            norms = docs.Select(d => JsonSerializer.Serialize(d.Doc, Json)).ToArray(),
            acqs = docs.Select(d => d.KsefAcquiredAt).ToArray(),
        });
        return inserted.ToList();
    }

    public static NormalizedDocument? Deserialize(string json) => JsonSerializer.Deserialize<NormalizedDocument>(json, Json);
}
