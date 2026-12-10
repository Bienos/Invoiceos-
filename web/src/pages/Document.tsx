import { Link, useParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { Badge, DataTable, DemoTag, Hash, KeyValue, Notice, Page, Q, Section } from "../components/ui";
import { useCompanyScope } from "../app/data";
import { date, dateTime, integer, money } from "../lib/format";
import { directionLabels, label, reasonText, sourceLabels } from "../lib/labels";

export default function DocumentPage() {
  const { officeId, companyId } = useCompanyScope();
  const { documentId = "" } = useParams();
  const q = useQuery({
    queryKey: ["c", companyId, "document", documentId],
    queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/documents/{id}", { params: { path: { officeId, companyId, id: documentId } } })),
  });
  return <Q q={q}>{(d) => <DocumentView officeId={officeId} companyId={companyId} d={d} />}</Q>;
}

function DocumentView({ officeId, companyId, d }: { officeId: string; companyId: string; d: S["DocumentDetail"] }) {
  const s = d.summary;
  let normalized: unknown = d.normalizedJson;
  try { normalized = JSON.parse(d.normalizedJson); } catch { /* shown verbatim */ }
  const base = `/o/${officeId}/c/${companyId}`;
  return (
    <Page title={`${s.invoiceNumber ?? "Dokument bez numeru"}`} description={<>{sourceLabels[s.source] ?? s.source} · {directionLabels[s.direction] ?? s.direction} · wczytano {dateTime(s.ingestedAt)} {s.isDemo && <DemoTag />}</>}
      actions={<><Link to={`${base}/documents`}>← Dokumenty</Link><Link to={`${base}/documents/${s.id}/visualization`}>Wizualizacja / PDF</Link></>}>
      {d.snapshotCoverage !== "COMPLETE" && (
        <Notice tone="warn" title="Zrzut źródła nie jest kompletny">
          Pokrycie: {label("coverage", d.snapshotCoverage)[0]}{d.snapshotCoverageReason ? ` (${d.snapshotCoverageReason})` : ""}. Wnioski o brakach w tym okresie są niepewne.
        </Notice>
      )}
      <div className="grid two">
        <Section title="Dane dokumentu">
          <KeyValue items={[
            ["Numer KSeF", s.ksefNumber ? <span className="mono">{s.ksefNumber}</span> : "brak"],
            ["Rodzaj", s.documentType ?? "brak"],
            ["Wystawca", `${s.issuerName ?? "brak"}${s.issuerNip ? ` (NIP ${s.issuerNip})` : ""}`],
            ["Nabywca", `${s.buyerName ?? "brak"}${s.buyerNip ? ` (NIP ${s.buyerNip})` : ""}`],
            ["Data wystawienia", date(s.issueDate)],
            ["Brutto", s.grossStatus === "PRESENT" || s.grossStatus === "DERIVED" ? money(s.grossTotal, s.currency) : <Badge key="g" kind="gross" code={s.grossStatus} />],
            ["Status kwoty", <Badge key="gs" kind="gross" code={s.grossStatus} />],
            ["Księgowanie w ERP", <Badge key="p" kind="posting" code={s.postingState} />],
            ["Zakres KSeF", s.outOfKsefScope ? "Poza zakresem KSeF (zadeklarowane)" : "W zakresie"],
          ]} />
        </Section>
        <Section title="Pochodzenie">
          <KeyValue items={[
            ["Zrzut źródła", <span key="sn" className="mono">{d.snapshotId}</span>],
            ["SHA-256 oryginału", <Hash key="h" value={d.originalSha256} />],
            ["Rozmiar oryginału", d.originalSize === null ? "—" : `${integer(d.originalSize)} B`],
            ["Wersja schematu", d.schemaVersion],
            ["Wersja parsera", d.parserVersion],
          ]} />
          {d.originalObjectId && (
            <p><a href={`/api/o/${officeId}/c/${companyId}/documents/${s.id}/original`} download>Pobierz oryginał (niezmieniony plik źródłowy)</a></p>
          )}
        </Section>
      </div>
      <Section title={`Wyjątki (${d.findings.length})`}>
        {d.findings.length === 0 ? <p className="muted">Brak wyjątków dla tego dokumentu.</p> : (
          <DataTable caption="Wyjątki dokumentu" rows={d.findings} rowKey={(r) => r.id} columns={[
            { key: "code", header: "Rodzaj", cell: (r) => <Link to={`/o/${officeId}/exceptions/${companyId}/${r.id}`}>{label("findingCode", r.code)[0]}</Link> },
            { key: "sev", header: "Waga", cell: (r) => <Badge kind="severity" code={r.severity} /> },
            { key: "st", header: "Status", cell: (r) => <Badge kind="review" code={r.reviewStatus} /> },
            { key: "why", header: "Przyczyna", cell: (r) => reasonText(r.reasonCode) },
          ]} />
        )}
      </Section>
      <Section title={`Płatności (${d.payments.length})`}>
        {d.payments.length === 0 ? <p className="muted">Brak powiązanych płatności.</p> : (
          <DataTable caption="Płatności dokumentu" rows={d.payments} rowKey={(r) => r.linkId} columns={[
            { key: "d", header: "Data księgowania", cell: (r) => date(r.bookingDate) },
            { key: "a", header: "Przypisana kwota", className: "num", cell: (r) => money(r.allocatedAmount, r.currency) },
            { key: "s", header: "Status", cell: (r) => r.status },
            { key: "l", header: "", cell: () => <Link to={`${base}/reconciliation`}>Bank</Link> },
          ]} />
        )}
      </Section>
      <Section title={`Propozycje dekretacji (${d.postings.length})`}>
        {d.postings.length === 0 ? <p className="muted">Brak propozycji dekretacji.</p> : (
          <DataTable caption="Dekretacje dokumentu" rows={d.postings} rowKey={(r) => r.id} columns={[
            { key: "m", header: "Tryb", cell: (r) => (r.mode === "SHADOW" ? "Cień (bez skutków)" : "Aktywny") },
            { key: "o", header: "Wynik reguł", cell: (r) => r.outcome },
            { key: "r", header: "Reguła", cell: (r) => r.ruleKey ?? "—" },
            { key: "s", header: "Status", cell: (r) => <Badge kind="proposal" code={r.status} /> },
          ]} />
        )}
      </Section>
      <Section title="Dane znormalizowane">
        <details>
          <summary>Pokaż JSON (pola z typem pochodzenia; brak wartości ≠ zero)</summary>
          <pre className="code" tabIndex={0}>{typeof normalized === "string" ? normalized : JSON.stringify(normalized, null, 2)}</pre>
        </details>
      </Section>
    </Page>
  );
}
