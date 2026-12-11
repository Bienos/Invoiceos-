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
        Nie jest wizualizacją Ministerstwa Finansów i nie zawiera pól, których InvoiceOS nie odczytuje (np. adnotacji, rozliczenia, warunków transakcji).
        {d.details ? " Adresy i warunki płatności odczytano z oryginału przy otwarciu widoku; numery rachunków są zamaskowane." : ""}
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
        <section><h3>Sprzedawca</h3><p><Val v={d.issuerName} /></p><p>NIP: <Val v={d.issuerNip} /></p><Address a={d.details?.seller} shown={!!d.details} /></section>
        <section><h3>Nabywca</h3><p><Val v={d.buyerName} /></p><p>NIP: <Val v={d.buyerNip} /></p><Address a={d.details?.buyer} shown={!!d.details} /></section>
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
      {d.details && <Payment p={d.details.payment} />}
      <p className="muted vis-foot">* wartość wyliczona przez InvoiceOS z pól źródła (nie występuje w źródle wprost).{d.validationIssues > 0 ? ` Uwagi walidacji źródła: ${d.validationIssues} — szczegóły na stronie dokumentu.` : ""}</p>
    </article>
  );
}

function Address({ a, shown }: { a: S["VisAddress"] | null | undefined; shown: boolean }) {
  if (!shown) return null;
  if (!a) return <p className="vis-missing">Adres: brak w źródle</p>;
  return (
    <address className="vis-address">
      <Val v={a.line1} />
      {a.line2.status !== "NOT_APPLICABLE" && <><br /><Val v={a.line2} /></>}
      <br />Kraj: <Val v={a.countryCode} />
    </address>
  );
}

function Payment({ p }: { p: S["VisPayment"] | null | undefined }) {
  if (!p) return <section className="vis-payment"><h3>Płatność</h3><p className="vis-missing">Źródło nie zawiera warunków płatności.</p></section>;
  const form = p.formCode.status !== "NOT_APPLICABLE"
    ? <>{p.formLabel.status === "PRESENT" ? p.formLabel.value : <Val v={p.formLabel} />} (kod <Val v={p.formCode} />)</>
    : p.otherFormDescription.status !== "NOT_APPLICABLE" ? <>inna: <Val v={p.otherFormDescription} /></> : <span className="vis-missing">brak w źródle</span>;
  return (
    <section className="vis-payment">
      <h3>Płatność</h3>
      <dl>
        <dt>Forma płatności</dt><dd>{form}</dd>
        <dt>Termin płatności</dt>
        <dd>{p.dueDates.length === 0 ? <span className="vis-missing">brak w źródle</span> : p.dueDates.map((t, i) => (
          <span key={i}>{i > 0 && "; "}{t.date.status !== "NOT_APPLICABLE" ? <Val v={t.date} kind="date" /> : t.description.status !== "NOT_APPLICABLE" ? <Val v={t.description} /> : <span className="vis-missing">bez daty</span>}</span>
        ))}</dd>
        {p.paid.status !== "NOT_APPLICABLE" && <><dt>Zapłacono</dt><dd>{p.paid.value === "1" ? "tak" : <Val v={p.paid} />}{p.paidDate.status !== "NOT_APPLICABLE" && <>, <Val v={p.paidDate} kind="date" /></>}</dd></>}
        {p.partialPaymentMarker.status !== "NOT_APPLICABLE" && <><dt>Zapłata częściowa</dt><dd>{p.partialPaymentMarker.value === "1" ? "zapłacono w części" : p.partialPaymentMarker.value === "2" ? "zapłacono w całości (w częściach)" : <Val v={p.partialPaymentMarker} />}</dd></>}
        {p.bankAccountsMasked.length > 0 && <><dt>Rachunek</dt><dd className="mono">{p.bankAccountsMasked.map((a, i) => <span key={i}>{i > 0 && ", "}<Val v={a} /></span>)}</dd></>}
      </dl>
    </section>
  );
}
