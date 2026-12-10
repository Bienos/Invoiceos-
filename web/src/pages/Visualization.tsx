import { Link, useParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { DemoTag, Notice, Page, Q } from "../components/ui";
import { useCompanyScope } from "../app/data";
import { date, decimalText } from "../lib/format";
import { directionLabels, sourceLabels } from "../lib/labels";

type V = S["VisValue"];

/** Shows a value with its provenance: missing/invalid are stated, never filled; derived values are marked as computed by InvoiceOS. */
function Val({ v, kind = "text", currency }: { v: V; kind?: "text" | "date" | "amount" | "qty"; currency?: string | null }) {
  if (v.status === "MISSING") return <span className="vis-missing">brak w źródle</span>;
  if (v.status === "INVALID") return <span className="vis-missing">nieprawidłowa wartość w źródle</span>;
  if (v.status === "NOT_APPLICABLE") return <span className="vis-missing">nie dotyczy</span>;
  const text = kind === "date" ? date(v.value) : kind === "amount" ? `${decimalText(v.value, 2)}${currency ? ` ${currency}` : ""}` : kind === "qty" ? decimalText(v.value) : (v.value ?? "");
  return v.status === "DERIVED" ? <span title={`Wyliczone przez InvoiceOS (${v.sourcePath ?? ""})`}>{text}<sup aria-label="wyliczone">*</sup></span> : <>{text}</>;
}

export default function VisualizationPage() {
  const { officeId, companyId } = useCompanyScope();
  const { documentId = "" } = useParams();
  const q = useQuery({
    queryKey: ["c", companyId, "document", documentId, "visualization"],
    queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/documents/{id}/visualization", { params: { path: { officeId, companyId, id: documentId } } })),
  });
  const back = `/o/${officeId}/c/${companyId}/documents/${documentId}`;
  return (
    <Q q={q}>{(d) => (
      <Page title={`Wizualizacja: ${d.invoiceNumber.value ?? "dokument bez numeru"}`}
        actions={<><Link to={back}>← Dokument</Link><button type="button" className="primary" onClick={() => window.print()}>Drukuj / zapisz jako PDF</button></>}>
        <Sheet d={d} />
      </Page>
    )}</Q>
  );
}

function Sheet({ d }: { d: S["DocumentVisualization"] }) {
  const cur = d.currency.status === "PRESENT" ? d.currency.value : null;
  return (
    <article className="vis-sheet" aria-label="Wizualizacja dokumentu">
      <Notice tone="warn" title="To jest wizualizacja, nie faktura">
        Widok InvoiceOS zbudowany wyłącznie z pól odczytanych ze źródła ({sourceLabels[d.source] ?? d.source}, {d.schemaVersion}, parser {d.parserVersion}).
        Nie jest wizualizacją Ministerstwa Finansów i nie zawiera pól, których parser nie odczytuje (np. adresów, płatności, adnotacji).
        Dokumentem jest oryginalny plik źródłowy (SHA-256 <span className="mono">{d.originalSha256}</span>).
      </Notice>
      {d.isDemo && <p><DemoTag /> Dane syntetyczne.</p>}
      <header className="vis-head">
        <div>
          <h2>Faktura nr <Val v={d.invoiceNumber} /></h2>
          <p>Rodzaj: <Val v={d.documentType} /> · Kierunek: {directionLabels[d.direction] ?? d.direction}</p>
          <p>Numer KSeF: <span className="mono"><Val v={d.ksefNumber} /></span></p>
        </div>
        <dl className="vis-dates">
          <dt>Data wystawienia</dt><dd><Val v={d.issueDate} kind="date" /></dd>
          <dt>Data sprzedaży</dt><dd><Val v={d.saleDate} kind="date" /></dd>
          <dt>Waluta</dt><dd><Val v={d.currency} /></dd>
        </dl>
      </header>
      <div className="vis-parties">
        <section><h3>Sprzedawca</h3><p><Val v={d.issuerName} /></p><p>NIP: <Val v={d.issuerNip} /></p></section>
        <section><h3>Nabywca</h3><p><Val v={d.buyerName} /></p><p>NIP: <Val v={d.buyerNip} /></p></section>
      </div>
      {(d.correctedKsefNumbers.length > 0 || d.correctedInvoiceNumbers.length > 0) && (
        <p>Korygowane dokumenty: {[...d.correctedInvoiceNumbers, ...d.correctedKsefNumbers].join(", ")}</p>
      )}
      <table className="vis-lines">
        <caption>Pozycje ({d.lines.length})</caption>
        <thead><tr><th scope="col">Lp.</th><th scope="col">Nazwa</th><th scope="col" className="num">Ilość</th><th scope="col" className="num">Cena netto</th><th scope="col" className="num">Wartość netto</th><th scope="col">Stawka VAT</th></tr></thead>
        <tbody>
          {d.lines.length === 0 ? <tr><td colSpan={6} className="muted">Źródło nie zawiera pozycji.</td></tr> : d.lines.map((l) => (
            <tr key={`${l.lineNo}-${l.beforeCorrection}`}>
              <td>{l.lineNo}{l.beforeCorrection ? " (przed korektą)" : ""}</td>
              <td><Val v={l.description} /></td>
              <td className="num"><Val v={l.quantity} kind="qty" /></td>
              <td className="num"><Val v={l.unitNetPrice} kind="amount" /></td>
              <td className="num"><Val v={l.netAmount} kind="amount" /></td>
              <td><Val v={l.vatRate} /></td>
            </tr>
          ))}
        </tbody>
      </table>
      <dl className="vis-totals">
        <dt>Suma netto</dt><dd><Val v={d.netTotal} kind="amount" currency={cur} /></dd>
        <dt>Suma VAT</dt><dd><Val v={d.vatTotal} kind="amount" currency={cur} /></dd>
        <dt>Do zapłaty (brutto, P_15)</dt><dd><strong><Val v={d.grossTotal} kind="amount" currency={cur} /></strong></dd>
      </dl>
      <p className="muted vis-foot">* wartość wyliczona przez InvoiceOS z pól źródła (nie występuje w źródle wprost).{d.validationIssues > 0 ? ` Uwagi walidacji źródła: ${d.validationIssues} — szczegóły na stronie dokumentu.` : ""}</p>
    </article>
  );
}
