import { useMemo, useState } from "react";
import { Link } from "react-router";
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { api, call, upload, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, DataTable, Dialog, Empty, ErrorBox, Field, Hash, Loading, LoadMore, Notice, Page, Q, Section, TabPanel, Tabs, Tag } from "../components/ui";
import { useCompanyScope } from "../app/data";
import { date, dateTime, integer, money, monthBounds, monthIso } from "../lib/format";
import { label } from "../lib/labels";

type Tab = "postings" | "chart" | "exports";

export default function AccountingPage() {
  const [tab, setTab] = useState<Tab>("postings");
  return (
    <Page title="Księgowość" description="Propozycje dekretacji z zatwierdzonych reguł, plan kont i eksport do bufora ERP. Nic nie trafia do ERP bez zatwierdzenia, a zaksięgowanie potwierdza dopiero plik zwrotny z ERP.">
      <Tabs label="Obszar księgowości" tabs={[["postings", "Propozycje dekretacji"], ["chart", "Plan kont"], ["exports", "Eksport do ERP"]]} value={tab} onChange={setTab} />
      <TabPanel id={tab}>{tab === "postings" ? <Postings /> : tab === "chart" ? <Chart /> : <Exports />}</TabPanel>
    </Page>
  );
}

interface Line { account: string; side: string; amount: number }
function parseLines(json: string): Line[] | null {
  try {
    const v = JSON.parse(json) as Record<string, unknown>[];
    return v.map((l) => ({ account: String(l.account ?? l.Account ?? ""), side: String(l.side ?? l.Side ?? ""), amount: Number(l.amount ?? l.Amount) }));
  } catch { return null; }
}

const outcomeText: Record<string, string> = { Proposal: "Propozycja", Conflict: "Konflikt reguł", NoMatch: "Brak reguły", ValidationFailed: "Błąd walidacji" };
const decideText: Record<string, string> = {
  APPLIED: "zastosowano", NOT_FOUND: "nie znaleziono", SHADOW_NOT_APPROVABLE: "tryb cienia — nie podlega zatwierdzeniu", NOT_PENDING: "już rozpatrzona",
  HASH_MISMATCH: "treść zmieniła się", NOTHING_TO_APPROVE: "brak dekretacji do zatwierdzenia",
};

function Postings() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const [status, setStatus] = useState("NEEDS_REVIEW");
  const [mode, setMode] = useState("");
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [applyOpen, setApplyOpen] = useState(false);
  const [expanded, setExpanded] = useState<string | null>(null);
  const q = useInfiniteQuery({
    queryKey: ["c", companyId, "postings", status, mode],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) => call(() => api.GET("/api/o/{officeId}/c/{companyId}/postings", { params: { path, query: { status: status || undefined, mode: mode || undefined, cursor: pageParam, size: 50 } } })),
    getNextPageParam: (p) => p.nextCursor ?? undefined,
  });
  const rows = useMemo(() => q.data?.pages.flatMap((p) => p.items) ?? [], [q.data]);
  const chosen = rows.filter((r) => selected.has(r.id));
  const decide = useAction(
    (approve: boolean) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/postings/decide", { params: { path }, body: {
      items: chosen.map((r) => ({ proposalId: r.id, proposalHash: r.proposalHash })), approve, reason: null,
    } })),
    {
      success: (res) => {
        const ok = res.filter((r) => r.outcome === "APPLIED").length;
        const other = res.filter((r) => r.outcome !== "APPLIED").map((r) => decideText[r.outcome] ?? r.outcome);
        return ok === res.length ? `Zastosowano dla ${ok}.` : `Zastosowano dla ${ok} z ${res.length}. Pominięte: ${[...new Set(other)].join(", ")}.`;
      },
      invalidate: [["c", companyId], ["o", officeId]], onSuccess: () => setSelected(new Set()),
    },
  );
  const toggle = (r: S["PostingProposalDto"]) => setSelected((s) => { const n = new Set(s); if (n.has(r.id)) n.delete(r.id); else n.add(r.id); return n; });
  return (
    <>
      <div className="filters">
        <Field label="Status">{(id) => (
          <select id={id} value={status} onChange={(e) => { setStatus(e.target.value); setSelected(new Set()); }}>
            <option value="">Wszystkie</option>
            {["NEEDS_REVIEW", "APPROVED", "AUTO_APPROVED", "REJECTED", "EXPORTED", "POSTING_CONFIRMED", "POSTING_REJECTED", "SUPERSEDED"].map((s) => <option key={s} value={s}>{label("proposal", s)[0]}</option>)}
          </select>)}
        </Field>
        <Field label="Tryb">{(id) => (
          <select id={id} value={mode} onChange={(e) => setMode(e.target.value)}>
            <option value="">Wszystkie</option><option value="ACTIVE">Aktywny</option><option value="SHADOW">Cień (bez skutków)</option>
          </select>)}
        </Field>
      </div>
      <div className="toolbar" role="toolbar" aria-label="Decyzje">
        <span className="muted">Zaznaczono: {chosen.length}</span>
        <button type="button" className="primary" disabled={!chosen.length || chosen.length > 200 || decide.isPending} onClick={() => decide.mutate(true)}>Zatwierdź</button>
        <button type="button" disabled={!chosen.length || chosen.length > 200 || decide.isPending} onClick={() => decide.mutate(false)}>Odrzuć</button>
        <button type="button" onClick={() => setApplyOpen(true)}>Zastosuj reguły do okresu…</button>
      </div>
      {q.isPending ? <Loading /> : q.error ? <ErrorBox error={q.error} onRetry={() => void q.refetch()} /> : rows.length === 0 ? (
        <Empty title="Brak propozycji dla wybranych filtrów.">Propozycje powstają po zastosowaniu aktywnego (lub cieniowego) zestawu reguł do dokumentów z okresu.</Empty>
      ) : (
        <>
          <DataTable caption="Propozycje dekretacji" rows={rows} rowKey={(r) => r.id} selected={selected} onToggle={toggle} onOpen={(r) => setExpanded(expanded === r.id ? null : r.id)} columns={[
            { key: "doc", header: "Dokument", cell: (r) => <Link to={`/o/${officeId}/c/${companyId}/documents/${r.documentId}`}>{r.invoiceNumber ?? r.ksefNumber ?? "dokument"}</Link> },
            { key: "cp", header: "Kontrahent", cell: (r) => r.counterpartyName ?? "brak" },
            { key: "d", header: "Data", cell: (r) => date(r.issueDate) },
            { key: "g", header: "Brutto", className: "num", cell: (r) => money(r.grossTotal, r.currency) },
            { key: "o", header: "Wynik reguł", cell: (r) => <>{outcomeText[r.outcome] ?? r.outcome}{r.ruleKey && <span className="muted"> · {r.ruleKey}</span>}</> },
            { key: "m", header: "Tryb", cell: (r) => (r.mode === "SHADOW" ? <Tag tone="info">cień</Tag> : "aktywny") },
            { key: "s", header: "Status", cell: (r) => <Badge kind="proposal" code={r.status} /> },
            { key: "l", header: "Dekret", cell: (r) => <button type="button" aria-expanded={expanded === r.id} onClick={() => setExpanded(expanded === r.id ? null : r.id)}>{expanded === r.id ? "Ukryj" : "Pokaż"}</button> },
          ]} />
          {expanded && (() => { const r = rows.find((x) => x.id === expanded); if (!r) return null; const lines = parseLines(r.lines); return (
            <Section title={`Dekret: ${r.invoiceNumber ?? r.documentId}`}>
              {lines === null || lines.length === 0 ? <p className="muted">Brak linii dekretu ({r.reasonCode}).</p> : (
                <table className="table compact"><caption className="sr-only">Linie dekretu</caption>
                  <thead><tr><th scope="col">Konto</th><th scope="col">Strona</th><th scope="col" className="num">Kwota</th></tr></thead>
                  <tbody>{lines.map((l, i) => <tr key={i}><td className="mono">{l.account}</td><td>{l.side === "Dr" ? "Wn" : l.side === "Cr" ? "Ma" : l.side}</td><td className="num">{money(l.amount, r.currency)}</td></tr>)}</tbody>
                </table>
              )}
              <p className="muted">Skrót propozycji: <Hash value={r.proposalHash} /> · przyczyna: {r.reasonCode}{r.policyDecision ? ` · polityka: ${r.policyDecision}` : ""}{r.erpReference ? ` · ERP: ${r.erpReference}` : ""}</p>
            </Section>
          ); })()}
          <LoadMore hasMore={!!q.hasNextPage} loading={q.isFetchingNextPage} onMore={() => void q.fetchNextPage()} />
        </>
      )}
      <ApplyDialog open={applyOpen} onClose={() => setApplyOpen(false)} />
    </>
  );
}

function ApplyDialog({ open, onClose }: { open: boolean; onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const b = monthBounds(monthIso());
  const [from, setFrom] = useState(b.from);
  const [to, setTo] = useState(b.to);
  const run = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/postings/apply", { params: { path: { officeId, companyId } }, body: { periodFrom: from, periodTo: to } })),
    { success: "Zlecono zastosowanie reguł. Propozycje pojawią się na liście.", invalidate: [["c", companyId]], onSuccess: onClose },
  );
  return (
    <Dialog open={open} title="Zastosuj reguły do okresu" onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="button" className="primary" disabled={run.isPending} onClick={() => run.mutate(undefined)}>Zastosuj</button>
    </>}>
      <p>Używany jest aktywny zestaw reguł (oraz zestaw w trybie cienia, jeśli istnieje — jego propozycje nie mają skutków).</p>
      <div className="grid two">
        <Field label="Od">{(id) => <input id={id} type="date" value={from} onChange={(e) => setFrom(e.target.value)} />}</Field>
        <Field label="Do">{(id) => <input id={id} type="date" value={to} onChange={(e) => setTo(e.target.value)} />}</Field>
      </div>
      {run.error && <ErrorBox error={run.error} />}
    </Dialog>
  );
}

function Chart() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const charts = useQuery({ queryKey: ["c", companyId, "charts"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/charts", { params: { path } })) });
  const [view, setView] = useState<string | null>(null);
  const [file, setFile] = useState<File | null>(null);
  const [reason, setReason] = useState("");
  const inval = [["c", companyId], ["o", officeId]];
  const uploadCsv = useAction(
    () => { const f = new FormData(); f.append("file", file!); return upload<S["IdResponse"]>(`/api/o/${officeId}/c/${companyId}/charts/csv`, f); },
    { success: "Wczytano wersję roboczą planu kont.", invalidate: inval, onSuccess: (r) => { setFile(null); setView(r.id); } },
  );
  const submit = useAction(
    (id: string) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/charts/{id}/submit", { params: { path: { ...path, id } }, body: { reason: reason.trim() || null } })),
    { success: "Wysłano do zatwierdzenia. Zatwierdzić musi inna osoba (Automatyzacje → Wnioski).", invalidate: inval },
  );
  return (
    <>
      <Section title="Wczytaj plan kont z CSV">
        <form className="filters" onSubmit={(e) => { e.preventDefault(); if (file) uploadCsv.mutate(undefined); }}>
          <Field label="Plik CSV" hint="Kolumny: konto;nazwa[;aktywne]. Maks. 5000 kont.">{(id, d) => <input id={id} aria-describedby={d} type="file" accept=".csv,text/csv" onChange={(e) => setFile(e.target.files?.[0] ?? null)} />}</Field>
          <div className="field"><button type="submit" disabled={!file || uploadCsv.isPending}>Wczytaj</button></div>
        </form>
        {uploadCsv.error && <ErrorBox error={uploadCsv.error} />}
      </Section>
      <Q q={charts}>{(rows) => rows.length === 0 ? (
        <Empty title="Brak planu kont.">Reguły dekretacji mogą używać wyłącznie aktywnych kont z zatwierdzonej wersji planu kont.</Empty>
      ) : (
        <DataTable<S["ChartVersionDto"]> caption="Wersje planu kont" rows={rows} rowKey={(r) => r.id} onOpen={(r) => setView(r.id)} columns={[
          { key: "v", header: "Wersja", cell: (r) => `v${r.version}` },
          { key: "s", header: "Status", cell: (r) => <Badge kind="ruleSet" code={r.status} /> },
          { key: "src", header: "Źródło", cell: (r) => r.source },
          { key: "n", header: "Konta", className: "num", cell: (r) => integer(r.accountCount) },
          { key: "h", header: "Skrót", cell: (r) => <Hash value={r.contentHash} /> },
          { key: "c", header: "Utworzono", cell: (r) => dateTime(r.createdAt) },
          { key: "a", header: "Zatwierdzono", cell: (r) => (r.approvedAt ? dateTime(r.approvedAt) : "—") },
          { key: "act", header: "Akcje", cell: (r) => <>
            <button type="button" onClick={() => setView(r.id)}>Pokaż</button>{" "}
            {r.status === "DRAFT" && <button type="button" disabled={submit.isPending} onClick={() => submit.mutate(r.id)}>Wyślij do zatwierdzenia</button>}
          </> },
        ]} />
      )}</Q>
      <Field label="Uzasadnienie wniosku (opcjonalne)">{(id) => <input id={id} maxLength={1000} value={reason} onChange={(e) => setReason(e.target.value)} />}</Field>
      {view && <ChartView id={view} onClose={() => setView(null)} />}
    </>
  );
}

function ChartView({ id, onClose }: { id: string; onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const q = useQuery({ queryKey: ["c", companyId, "chart", id], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/charts/{id}", { params: { path: { officeId, companyId, id } } })) });
  const [filter, setFilter] = useState("");
  return (
    <Dialog open title="Plan kont" onClose={onClose}>
      <Q q={q}>{(d) => {
        const f = filter.trim().toLowerCase();
        const list = f ? d.accounts.filter((a) => a.code.toLowerCase().startsWith(f) || a.name.toLowerCase().includes(f)) : d.accounts;
        return (
          <div className="stack">
            <p>Wersja v{d.version.version} · <Badge kind="ruleSet" code={d.version.status} /> · {integer(d.accounts.length)} kont</p>
            <Field label="Filtruj konta">{(fid) => <input id={fid} type="search" value={filter} onChange={(e) => setFilter(e.target.value)} />}</Field>
            <div className="scroll">
              <table className="table compact"><caption className="sr-only">Konta</caption>
                <thead><tr><th scope="col">Konto</th><th scope="col">Nazwa</th><th scope="col">Aktywne</th></tr></thead>
                <tbody>{list.slice(0, 500).map((a) => <tr key={a.code}><td className="mono">{a.code}</td><td>{a.name}</td><td>{a.active ? "tak" : "nie"}</td></tr>)}</tbody>
              </table>
            </div>
            {list.length > 500 && <p className="muted">Pokazano 500 z {integer(list.length)} — zawęź filtr.</p>}
          </div>
        );
      }}</Q>
    </Dialog>
  );
}

function Exports() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const q = useQuery({ queryKey: ["c", companyId, "erp-exports"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/postings/exports", { params: { path } })) });
  const create = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/postings/exports", { params: { path } })),
    { success: (r) => `Przygotowano plik bufora: ${r.proposalCount} dekretacji.`, invalidate: [["c", companyId]] },
  );
  return (
    <>
      <Notice title="Jak działa eksport">
        Plik w neutralnym formacie <code>invoiceos.posting-neutral/1</code> trafia do bufora ERP (nie jest księgowany automatycznie).
        Po zaksięgowaniu w ERP zaimportuj plik potwierdzenia (<Link to={`/o/${officeId}/c/${companyId}/integrations`}>Integracje → Import → Potwierdzenie księgowania</Link>).
        Status „zaksięgowano” pojawia się wyłącznie na podstawie tego potwierdzenia.
      </Notice>
      <div className="toolbar"><button type="button" className="primary" disabled={create.isPending} onClick={() => create.mutate(undefined)}>Eksportuj zatwierdzone dekretacje</button></div>
      <Q q={q}>{(rows) => rows.length === 0 ? <p className="muted">Brak eksportów.</p> : (
        <DataTable<S["ErpExportDto"]> caption="Eksporty do bufora ERP" rows={rows} rowKey={(r) => r.id} columns={[
          { key: "c", header: "Utworzono", cell: (r) => dateTime(r.createdAt) },
          { key: "f", header: "Format", cell: (r) => <span className="mono">{r.format}</span> },
          { key: "n", header: "Dekretacje", className: "num", cell: (r) => integer(r.proposalCount) },
          { key: "s", header: "Status", cell: (r) =>
            r.status === "CONFIRMATION_IMPORTED" ? <Tag tone="ok">Potwierdzony w całości</Tag>
            : r.status === "PARTIALLY_CONFIRMED" ? <Tag tone="warn">Potwierdzony częściowo</Tag>
            : r.status === "DOWNLOADED" ? <Tag tone="info">Pobrany</Tag>
            : <Tag tone="warn">Wygenerowany — do pobrania</Tag> },
          { key: "h", header: "SHA-256", cell: (r) => <Hash value={r.contentSha256} /> },
          { key: "d", header: "Plik", cell: (r) => <a href={`/api/o/${officeId}/c/${companyId}/postings/exports/${r.id}/download`} download>Pobierz</a> },
        ]} />
      )}</Q>
    </>
  );
}
