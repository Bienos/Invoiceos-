import { useMemo, useState } from "react";
import { Link, useNavigate, useSearchParams } from "react-router";
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, DataTable, Dialog, Empty, ErrorBox, Field, Loading, LoadMore, Notice, Page } from "../components/ui";
import { useCompanies, useMe, useScope } from "../app/data";
import { date, money } from "../lib/format";
import { label, resolutionReasons, statusFilters } from "../lib/labels";

const MAX_BULK = 200;

export default function ExceptionsPage() {
  const { officeId } = useScope();
  const navigate = useNavigate();
  const companies = useCompanies(officeId);
  const me = useMe();
  const [params] = useSearchParams();
  const [company, setCompany] = useState(params.get("company") ?? "");
  const [status, setStatus] = useState("");
  const [severity, setSeverity] = useState("");
  const [mine, setMine] = useState(false);
  const [closed, setClosed] = useState(false);
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [bulk, setBulk] = useState<null | "RESOLVED" | "ACCEPTED" | "IN_REVIEW">(null);

  const filters = { CompanyId: company || undefined, ReviewStatus: status || undefined, Severity: severity || undefined, Mine: mine || undefined, IncludeClosed: closed || undefined };
  const q = useInfiniteQuery({
    queryKey: ["o", officeId, "findings", filters],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) => call(() => api.GET("/api/o/{officeId}/findings", { params: { path: { officeId }, query: { ...filters, Cursor: pageParam, Size: 50 } } })),
    getNextPageParam: (p) => p.nextCursor ?? undefined,
  });
  const counts = useQuery({ queryKey: ["o", officeId, "finding-counts"], queryFn: () => call(() => api.GET("/api/o/{officeId}/findings/counts", { params: { path: { officeId } } })) });
  const rows = useMemo(() => q.data?.pages.flatMap((p) => p.items) ?? [], [q.data]);
  const chosen = rows.filter((r) => selected.has(r.id));
  // The server processes at most MAX_BULK findings per request and rejects larger batches.
  const canBulk = chosen.length > 0 && chosen.length <= MAX_BULK;

  const assignMine = useAction(
    () => call(() => api.POST("/api/o/{officeId}/findings/bulk", { params: { path: { officeId } }, body: {
      items: chosen.map((r) => ({ companyId: r.companyId, findingId: r.id, expectedVersion: r.version })), action: "ASSIGN", reasonCode: null, comment: null, assignTo: me.data!.userId,
    } })),
    { success: (r) => summarize(r), invalidate: [["o", officeId]], onSuccess: () => setSelected(new Set()) },
  );

  const toggle = (r: S["FindingListItem"]) => setSelected((s) => { const n = new Set(s); if (n.has(r.id)) n.delete(r.id); else n.add(r.id); return n; });
  const openTotal = (counts.data ?? []).filter((c) => ["OPEN", "IN_REVIEW", "REOPENED"].includes(c.status)).reduce((a, c) => a + c.count, 0);

  return (
    <Page title="Wyjątki" description={counts.data ? `Aktywnych wyjątków: ${openTotal}. Każdy wyjątek ma dowody i pełną historię decyzji.` : undefined}>
      <form className="filters" onSubmit={(e) => e.preventDefault()} aria-label="Filtry wyjątków">
        <Field label="Firma">{(id) => (
          <select id={id} value={company} onChange={(e) => setCompany(e.target.value)}>
            <option value="">Wszystkie</option>
            {companies.data?.filter((c) => c.granted).map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
          </select>)}
        </Field>
        <Field label="Status">{(id) => (
          <select id={id} value={status} onChange={(e) => setStatus(e.target.value)}>
            {statusFilters.map(([v, t]) => <option key={v} value={v}>{t}</option>)}
          </select>)}
        </Field>
        <Field label="Waga">{(id) => (
          <select id={id} value={severity} onChange={(e) => setSeverity(e.target.value)}>
            <option value="">Każda</option>
            {["High", "Medium", "Low", "Info"].map((s) => <option key={s} value={s}>{label("severity", s)[0]}</option>)}
          </select>)}
        </Field>
        <div className="field checkbox"><label><input type="checkbox" checked={mine} onChange={(e) => setMine(e.target.checked)} /> Tylko moje</label></div>
        <div className="field checkbox"><label><input type="checkbox" checked={closed} onChange={(e) => setClosed(e.target.checked)} /> Pokaż zamknięte</label></div>
      </form>

      <div className="toolbar" role="toolbar" aria-label="Akcje zbiorcze">
        <span className="muted">Zaznaczono: {chosen.length}</span>
        {chosen.length > MAX_BULK && <span className="field-error" role="alert">Zaznacz najwyżej {MAX_BULK} pozycji naraz.</span>}
        <button type="button" disabled={!canBulk || assignMine.isPending} onClick={() => assignMine.mutate(undefined)}>Przypisz do mnie</button>
        <button type="button" disabled={!canBulk} onClick={() => setBulk("IN_REVIEW")}>Oznacz „w przeglądzie”</button>
        <button type="button" disabled={!canBulk} onClick={() => setBulk("RESOLVED")}>Rozwiąż…</button>
        <button type="button" disabled={!canBulk} onClick={() => setBulk("ACCEPTED")}>Zaakceptuj odstępstwo…</button>
      </div>

      {q.isPending ? <Loading /> : q.error ? <ErrorBox error={q.error} onRetry={() => void q.refetch()} /> : rows.length === 0 ? (
        <Empty title="Brak wyjątków dla wybranych filtrów.">Wyjątki powstają podczas uzgodnień KSeF ↔ ERP, dopasowań bankowych, synchronizacji i fakturowania.</Empty>
      ) : (
        <>
          <DataTable
            caption="Lista wyjątków"
            rows={rows}
            rowKey={(r) => r.id}
            selected={selected}
            onToggle={toggle}
            onOpen={(r) => navigate(`/o/${officeId}/exceptions/${r.companyId}/${r.id}`)}
            columns={[
              { key: "sev", header: "Waga", cell: (r) => <Badge kind="severity" code={r.severity} /> },
              { key: "code", header: "Rodzaj", cell: (r) => <Link to={`/o/${officeId}/exceptions/${r.companyId}/${r.id}`}>{label("findingCode", r.code)[0]}</Link> },
              { key: "company", header: "Firma", cell: (r) => r.companyName },
              { key: "period", header: "Okres", cell: (r) => (r.periodFrom ? `${date(r.periodFrom)} – ${date(r.periodTo)}` : "—") },
              { key: "delta", header: "Różnica", className: "num", cell: (r) => (r.amountDelta === null ? "—" : money(r.amountDelta, r.currency)) },
              { key: "cov", header: "Pokrycie", cell: (r) => <Badge kind="coverage" code={r.coverageStatus} /> },
              { key: "status", header: "Status", cell: (r) => <Badge kind="review" code={r.reviewStatus} /> },
              { key: "who", header: "Przypisany", cell: (r) => r.assignedToName ?? <span className="muted">nikt</span> },
            ]}
          />
          <LoadMore hasMore={!!q.hasNextPage} loading={q.isFetchingNextPage} onMore={() => void q.fetchNextPage()} />
        </>
      )}
      <BulkDialog officeId={officeId} action={bulk} items={chosen} onClose={() => setBulk(null)} onDone={() => { setBulk(null); setSelected(new Set()); }} />
    </Page>
  );
}

function summarize(r: S["BulkItemResult"][]) {
  const ok = r.filter((x) => x.outcome === "APPLIED").length;
  return ok === r.length ? `Zastosowano dla ${ok} wyjątków.` : `Zastosowano dla ${ok} z ${r.length}; pozostałe pominięto (zmieniły się w międzyczasie lub wymagają indywidualnej decyzji).`;
}

function BulkDialog({ officeId, action, items, onClose, onDone }: { officeId: string; action: null | "RESOLVED" | "ACCEPTED" | "IN_REVIEW"; items: S["FindingListItem"][]; onClose: () => void; onDone: () => void }) {
  const [reason, setReason] = useState("");
  const [comment, setComment] = useState("");
  const high = items.filter((i) => i.severity === "High").length;
  const closing = action === "RESOLVED" || action === "ACCEPTED";
  const run = useAction(
    () => call(() => api.POST("/api/o/{officeId}/findings/bulk", { params: { path: { officeId } }, body: {
      items: items.map((r) => ({ companyId: r.companyId, findingId: r.id, expectedVersion: r.version })), action: action!, reasonCode: closing ? reason : null,
      comment: comment.trim() || null, assignTo: null,
    } })),
    { success: (r) => summarize(r), invalidate: [["o", officeId]], onSuccess: onDone },
  );
  const title = action === "RESOLVED" ? "Rozwiąż wyjątki" : action === "ACCEPTED" ? "Zaakceptuj odstępstwo" : "Oznacz jako „w przeglądzie”";
  return (
    <Dialog open={action !== null} title={title} onClose={onClose} footer={
      <>
        <button type="button" onClick={onClose}>Anuluj</button>
        <button type="button" className="primary" disabled={run.isPending || (closing && !reason)} onClick={() => run.mutate(undefined)}>Zastosuj ({items.length})</button>
      </>
    }>
      {closing && high > 0 && <Notice tone="warn">Wyjątki o wysokiej wadze ({high}) wymagają indywidualnej decyzji — zostaną pominięte.</Notice>}
      {closing && (
        <Field label="Powód">{(id) => (
          <select id={id} value={reason} onChange={(e) => setReason(e.target.value)} required>
            <option value="">— wybierz —</option>
            {resolutionReasons.map(([v, t]) => <option key={v} value={v}>{t}</option>)}
          </select>)}
        </Field>
      )}
      <Field label={action === "ACCEPTED" || reason === "OTHER" ? "Komentarz (wymagany)" : "Komentarz"}>{(id) => (
        <textarea id={id} rows={3} maxLength={4000} value={comment} onChange={(e) => setComment(e.target.value)} />)}
      </Field>
      {run.error && <ErrorBox error={run.error} />}
    </Dialog>
  );
}
