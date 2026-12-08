import { useState } from "react";
import { Link } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, DataTable, ErrorBox, Field, Hash, Notice, Page, Q, Section } from "../components/ui";
import { useCompanyScope } from "../app/data";
import { dateTime, integer, monthBounds, monthIso } from "../lib/format";

const checkText: Record<string, [string, string]> = {
  KSEF_COVERAGE: ["Pokrycie KSeF", "reconciliation"], ERP_COVERAGE: ["Pokrycie ERP", "integrations"], RECONCILIATION: ["Uzgodnienie okresu", "reconciliation"],
  OPEN_FINDINGS: ["Otwarte wyjątki", "exceptions"], POSTINGS_PENDING: ["Dekretacje do decyzji lub potwierdzenia", "accounting"],
  BANK_UNMATCHED: ["Nierozliczone transakcje bankowe", "reconciliation"], ISSUANCE_UNCONFIRMED: ["Faktury bez potwierdzenia KSeF", "billing"],
};
const exportKinds: [string, string][] = [["DOCUMENTS_CSV", "Dokumenty (CSV)"], ["FINDINGS_CSV", "Wyjątki z historią (CSV)"], ["INVOICE_XML_ZIP", "Faktury XML (ZIP)"], ["OFFBOARDING", "Pełny eksport firmy (offboarding)"]];

export default function MonthEndPage() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const [period, setPeriod] = useState(() => monthIso(new Date(Date.now() - 20 * 864e5)));
  const valid = /^\d{4}-\d{2}$/.test(period);
  const readiness = useQuery({ queryKey: ["c", companyId, "month-end", period], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/month-end/{period}", { params: { path: { ...path, period } } })), enabled: valid });
  const reports = useQuery({ queryKey: ["c", companyId, "month-end-reports"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/month-end-reports", { params: { path } })) });
  const generate = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/month-end/{period}/reports", { params: { path: { ...path, period } } })),
    { success: (r) => `Wygenerowano raport (${r.readiness === "READY" ? "gotowe" : "z zastrzeżeniami"}).`, invalidate: [["c", companyId]] },
  );
  const base = `/o/${officeId}/c/${companyId}`;
  return (
    <Page title="Zamknięcie miesiąca" description="Gotowość okresu wynika z pokrycia źródeł, uzgodnień i otwartych spraw. „Nie da się ocenić” nie oznacza „w porządku”.">
      <div className="filters">
        <Field label="Okres">{(id) => <input id={id} type="month" value={period} onChange={(e) => setPeriod(e.target.value)} />}</Field>
        <span className="muted">{valid ? `${monthBounds(period).from} – ${monthBounds(period).to}` : ""}</span>
      </div>
      <Q q={readiness}>{(r) => (
        <Section title="Gotowość" actions={<button type="button" className="primary" disabled={generate.isPending} onClick={() => generate.mutate(undefined)}>Generuj raport zamknięcia</button>}>
          <p className="readiness"><Badge kind="readiness" code={r.readiness} /> <span className="muted">obliczono {dateTime(r.computedAt)}</span></p>
          {r.readiness !== "READY" && <Notice tone={r.readiness === "UNKNOWN" ? "warn" : "bad"}>Raport można wygenerować zawsze — będzie zawierał ten sam stan gotowości i listę blokad.</Notice>}
          <DataTable<S["ReadinessCheck"]> caption="Kontrole gotowości" rows={r.checks} rowKey={(c) => c.code} columns={[
            { key: "c", header: "Kontrola", cell: (c) => checkText[c.code]?.[0] ?? c.code },
            { key: "s", header: "Wynik", cell: (c) => <Badge kind="readiness" code={c.status} /> },
            { key: "n", header: "Liczba", className: "num", cell: (c) => (c.count === null ? "—" : integer(c.count)) },
            { key: "d", header: "Szczegóły", cell: (c) => c.detail },
            { key: "g", header: "", cell: (c) => (c.status !== "OK" && checkText[c.code] ? <Link to={checkText[c.code]![1] === "exceptions" ? `/o/${officeId}/exceptions?company=${companyId}` : `${base}/${checkText[c.code]![1]}`}>Przejdź</Link> : null) },
          ]} />
          {generate.error && <ErrorBox error={generate.error} />}
        </Section>
      )}</Q>
      <Section title="Raporty zamknięcia">
        <Q q={reports}>{(rows) => rows.length === 0 ? <p className="muted">Brak raportów.</p> : (
          <DataTable<S["MonthEndReportDto"]> caption="Raporty zamknięcia miesiąca" rows={rows} rowKey={(r) => r.id} columns={[
            { key: "p", header: "Okres", cell: (r) => r.period },
            { key: "r", header: "Gotowość", cell: (r) => <Badge kind="readiness" code={r.readiness} /> },
            { key: "h", header: "Skrót raportu", cell: (r) => <Hash value={r.reportHash} /> },
            { key: "c", header: "Utworzono", cell: (r) => dateTime(r.createdAt) },
            { key: "d", header: "Plik", cell: (r) => (r.exportObjectId ? <a href={`/api/o/${officeId}/c/${companyId}/month-end-reports/${r.id}/download`} download>Pobierz</a> : "—") },
          ]} />
        )}</Q>
      </Section>
      <DataExports />
    </Page>
  );
}

function DataExports() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const [kind, setKind] = useState("DOCUMENTS_CSV");
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const q = useQuery({ queryKey: ["c", companyId, "exports"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/exports", { params: { path } })),
    refetchInterval: (qq) => (qq.state.data?.some((e) => e.status === "QUEUED" || e.status === "RUNNING") ? 3000 : false) });
  const run = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/exports", { params: { path }, body: { kind, from: from || null, to: to || null } })),
    { success: "Zlecono eksport. Plik będzie dostępny do pobrania przez ograniczony czas.", invalidate: [["c", companyId]] },
  );
  return (
    <Section title="Eksport danych">
      <form className="filters" onSubmit={(e) => { e.preventDefault(); run.mutate(undefined); }}>
        <Field label="Zakres">{(id) => <select id={id} value={kind} onChange={(e) => setKind(e.target.value)}>{exportKinds.map(([k, t]) => <option key={k} value={k}>{t}</option>)}</select>}</Field>
        <Field label="Od">{(id) => <input id={id} type="date" value={from} onChange={(e) => setFrom(e.target.value)} />}</Field>
        <Field label="Do">{(id) => <input id={id} type="date" value={to} onChange={(e) => setTo(e.target.value)} />}</Field>
        <div className="field"><button type="submit" disabled={run.isPending}>Eksportuj</button></div>
      </form>
      {run.error && <ErrorBox error={run.error} />}
      <Q q={q}>{(rows) => rows.length === 0 ? <p className="muted">Brak eksportów.</p> : (
        <DataTable<S["DataExportDto"]> caption="Eksporty danych" rows={rows} rowKey={(r) => r.id} columns={[
          { key: "k", header: "Zakres", cell: (r) => exportKinds.find(([k]) => k === r.kind)?.[1] ?? r.kind },
          { key: "s", header: "Status", cell: (r) => <Badge kind="job" code={r.status} /> },
          { key: "n", header: "Wiersze", className: "num", cell: (r) => (r.rowCount === null ? "—" : integer(r.rowCount)) },
          { key: "c", header: "Zlecono", cell: (r) => dateTime(r.requestedAt) },
          { key: "e", header: "Wygasa", cell: (r) => dateTime(r.expiresAt) },
          { key: "d", header: "Plik", cell: (r) => (r.status === "READY" ? <a href={`/api/o/${officeId}/c/${companyId}/exports/${r.id}/download`} download>Pobierz</a> : r.errorCode ?? "—") },
        ]} />
      )}</Q>
    </Section>
  );
}
