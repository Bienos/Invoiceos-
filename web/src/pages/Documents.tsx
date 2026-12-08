import { useMemo, useState } from "react";
import { Link, useNavigate } from "react-router";
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, DataTable, DemoTag, Empty, ErrorBox, Field, Loading, LoadMore, Page, Tag } from "../components/ui";
import { useCompanyScope } from "../app/data";
import { date, integer, money } from "../lib/format";
import { directionLabels, sourceLabels } from "../lib/labels";

export default function DocumentsPage() {
  const { officeId, companyId } = useCompanyScope();
  const navigate = useNavigate();
  const [source, setSource] = useState("");
  const [direction, setDirection] = useState("");
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [search, setSearch] = useState("");
  const [applied, setApplied] = useState("");
  const [withFindings, setWithFindings] = useState(false);
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const settings = useQuery({ queryKey: ["c", companyId, "settings"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/settings", { params: { path: { officeId, companyId } } })) });

  const query = { Source: source || undefined, Direction: direction || undefined, From: from || undefined, To: to || undefined, Search: applied || undefined, WithOpenFindings: withFindings || undefined };
  const q = useInfiniteQuery({
    queryKey: ["c", companyId, "documents", query],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) => call(() => api.GET("/api/o/{officeId}/c/{companyId}/documents", { params: { path: { officeId, companyId }, query: { ...query, Cursor: pageParam, Size: 50 } } })),
    getNextPageParam: (p) => p.nextCursor ?? undefined,
  });
  const rows = useMemo(() => q.data?.pages.flatMap((p) => p.items) ?? [], [q.data]);
  const total = q.data?.pages[0]?.totalEstimate;
  const ai = settings.data?.aiEnabled === true;

  const suggest = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/ai/suggestions", { params: { path: { officeId, companyId } }, body: { documentIds: [...selected] } })),
    { success: "Zlecono sugestie AI. Wyniki pojawią się w Automatyzacjach → Sugestie AI.", invalidate: [["c", companyId]], onSuccess: () => setSelected(new Set()) },
  );
  const toggle = (r: S["DocumentListItem"]) => setSelected((s) => { const n = new Set(s); if (n.has(r.id)) n.delete(r.id); else n.add(r.id); return n; });

  return (
    <Page title="Dokumenty" description={total !== null && total !== undefined ? `Około ${integer(total)} dokumentów. Oryginały są niezmienne; widok pokazuje dane znormalizowane z oznaczeniem źródła.` : undefined}
      actions={<Link to={`/o/${officeId}/c/${companyId}/integrations`}>Importuj dane…</Link>}>
      <form className="filters" aria-label="Filtry dokumentów" onSubmit={(e) => { e.preventDefault(); setApplied(search.trim()); }}>
        <Field label="Szukaj">{(id) => <input id={id} type="search" data-search value={search} onChange={(e) => setSearch(e.target.value)} placeholder="Numer, numer KSeF, NIP, kontrahent" />}</Field>
        <Field label="Źródło">{(id) => (
          <select id={id} value={source} onChange={(e) => setSource(e.target.value)}>
            <option value="">Wszystkie</option>
            {["KSEF", "MANUAL_XML", "ERP", "BILLING"].map((s) => <option key={s} value={s}>{sourceLabels[s]}</option>)}
          </select>)}
        </Field>
        <Field label="Kierunek">{(id) => (
          <select id={id} value={direction} onChange={(e) => setDirection(e.target.value)}>
            <option value="">Wszystkie</option>
            {["INCOMING", "OUTGOING", "THIRD_PARTY", "UNKNOWN"].map((s) => <option key={s} value={s}>{directionLabels[s]}</option>)}
          </select>)}
        </Field>
        <Field label="Data od">{(id) => <input id={id} type="date" value={from} onChange={(e) => setFrom(e.target.value)} />}</Field>
        <Field label="Data do">{(id) => <input id={id} type="date" value={to} onChange={(e) => setTo(e.target.value)} />}</Field>
        <div className="field checkbox"><label><input type="checkbox" checked={withFindings} onChange={(e) => setWithFindings(e.target.checked)} /> Tylko z otwartymi wyjątkami</label></div>
        <div className="field"><button type="submit">Szukaj</button></div>
      </form>
      {ai && (
        <div className="toolbar" role="toolbar" aria-label="Akcje na zaznaczonych dokumentach">
          <span className="muted">Zaznaczono: {selected.size}</span>
          <button type="button" disabled={!selected.size || selected.size > 100 || suggest.isPending} onClick={() => suggest.mutate(undefined)}>Poproś o sugestie AI</button>
          {settings.data?.aiMode === "MOCK_DEMO" && <Tag tone="demo">AI DEMO (atrapa)</Tag>}
        </div>
      )}
      {q.isPending ? <Loading /> : q.error ? <ErrorBox error={q.error} onRetry={() => void q.refetch()} /> : rows.length === 0 ? (
        <Empty title="Brak dokumentów dla wybranych filtrów." action={<Link to={`/o/${officeId}/c/${companyId}/integrations`}>Połącz KSeF lub zaimportuj plik</Link>}>
          Dokumenty pojawiają się po synchronizacji KSeF, imporcie XML lub ERP oraz po wystawieniu faktur.
        </Empty>
      ) : (
        <>
          <DataTable caption="Dokumenty firmy" rows={rows} rowKey={(r) => r.id} selected={ai ? selected : undefined} onToggle={ai ? toggle : undefined}
            onOpen={(r) => navigate(`/o/${officeId}/c/${companyId}/documents/${r.id}`)} columns={[
              { key: "src", header: "Źródło", cell: (r) => <>{sourceLabels[r.source] ?? r.source}{r.isDemo && <> <DemoTag /></>}</> },
              { key: "no", header: "Numer", cell: (r) => <Link to={`/o/${officeId}/c/${companyId}/documents/${r.id}`}>{r.invoiceNumber ?? "brak numeru"}</Link> },
              { key: "ksef", header: "Numer KSeF", cell: (r) => (r.ksefNumber ? <span className="mono">{r.ksefNumber}</span> : <span className="muted">—</span>) },
              { key: "dir", header: "Kierunek", cell: (r) => directionLabels[r.direction] ?? r.direction },
              { key: "party", header: "Kontrahent", cell: (r) => (r.direction === "INCOMING" ? r.issuerName ?? r.issuerNip : r.buyerName ?? r.buyerNip) ?? "brak" },
              { key: "date", header: "Data wyst.", cell: (r) => date(r.issueDate) },
              { key: "gross", header: "Brutto", className: "num", cell: (r) => (r.grossStatus === "PRESENT" || r.grossStatus === "DERIVED" ? money(r.grossTotal, r.currency) : <Badge kind="gross" code={r.grossStatus} />) },
              { key: "post", header: "Księgowanie", cell: (r) => <Badge kind="posting" code={r.postingState} /> },
              { key: "f", header: "Wyjątki", className: "num", cell: (r) => (r.openFindings ? <Tag tone="warn">{r.openFindings}</Tag> : <span className="muted">0</span>) },
              { key: "scope", header: "", cell: (r) => (r.outOfKsefScope ? <Tag tone="neutral">poza KSeF</Tag> : null) },
            ]} />
          <LoadMore hasMore={!!q.hasNextPage} loading={q.isFetchingNextPage} onMore={() => void q.fetchNextPage()} />
        </>
      )}
    </Page>
  );
}
