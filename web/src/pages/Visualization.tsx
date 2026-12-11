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
        Nie jest wizualizacją Ministerstwa Finansów i nie zawiera wszystkich pól FA(3) (pominięte m.in.: podmioty trzecie, szczegóły transportu
        i nowych środków transportu, załącznik, zaliczki, dodatkowe dane pozycji).
        {d.details ? " Adresy, adnotacje, rozliczenie, płatność, warunki transakcji i stopkę odczytano z oryginału przy otwarciu widoku; numery rachunków są zamaskowane." : ""}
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
      {d.details?.correction && (
        <section className="vis-block"><h3>Korekta</h3><dl>
          <dt>Przyczyna</dt><dd><Val v={d.details.correction.reason} /></dd>
          <dt>Typ skutku korekty</dt><dd>{d.details.correction.typeCode.status === "NOT_APPLICABLE" ? <Val v={d.details.correction.typeCode} /> : <><Val v={d.details.correction.typeLabel} /> (kod <Val v={d.details.correction.typeCode} />)</>}</dd>
        </dl></section>
      )}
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
      {d.details && <Annotations a={d.details.annotations} />}
      {d.details?.settlement && <Settlement s={d.details.settlement} cur={cur} />}
      {d.details && <Payment p={d.details.payment} />}
      {d.details?.terms && <Terms t={d.details.terms} />}
      {d.details && d.details.additionalDescriptions.length > 0 && (
        <section className="vis-block"><h3>Dodatkowy opis</h3><dl>
          {d.details.additionalDescriptions.map((k, i) => (
            <div key={i} className="vis-row"><dt><Val v={k.key} />{k.lineNo.status === "PRESENT" && <> (poz. {k.lineNo.value})</>}</dt><dd><Val v={k.value} /></dd></div>
          ))}
        </dl></section>
      )}
      {d.details?.footer && <Footer f={d.details.footer} />}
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

function Annotations({ a }: { a: S["VisAnnotation"][] | null | undefined }) {
  return (
    <section className="vis-block">
      <h3>Adnotacje</h3>
      {!a ? <p className="vis-missing">brak w źródle</p> : a.length === 0 ? <p className="muted">Brak adnotacji (wszystkie znaczniki ustawione na „nie”).</p> : (
        <ul>
          {a.map((x) => (
            <li key={x.element}>
              <Val v={x.text} /> <span className="muted small mono">({x.element})</span>
              {x.details.length > 0 && <ul>{x.details.map((dd, i) => <li key={i}><Val v={dd} /></li>)}</ul>}
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}

function Settlement({ s, cur }: { s: S["VisSettlement"]; cur: string | null | undefined }) {
  const items = (title: string, list: S["VisAmount"][]) => list.map((x, i) => (
    <div key={`${title}${i}`} className="vis-row"><dt>{title}: <Val v={x.reason} /></dt><dd><Val v={x.amount} kind="amount" currency={cur} /></dd></div>
  ));
  return (
    <section className="vis-block">
      <h3>Rozliczenie</h3>
      <dl>
        {items("Obciążenie", s.charges)}
        {s.chargesTotal.status !== "NOT_APPLICABLE" && <div className="vis-row"><dt>Suma obciążeń</dt><dd><Val v={s.chargesTotal} kind="amount" currency={cur} /></dd></div>}
        {items("Odliczenie", s.deductions)}
        {s.deductionsTotal.status !== "NOT_APPLICABLE" && <div className="vis-row"><dt>Suma odliczeń</dt><dd><Val v={s.deductionsTotal} kind="amount" currency={cur} /></dd></div>}
        {s.dueAmount.status !== "NOT_APPLICABLE" && <div className="vis-row"><dt>Do zapłaty (z rozliczeniem)</dt><dd><strong><Val v={s.dueAmount} kind="amount" currency={cur} /></strong></dd></div>}
        {s.overpaidToSettle.status !== "NOT_APPLICABLE" && <div className="vis-row"><dt>Nadpłata do rozliczenia / zwrotu</dt><dd><Val v={s.overpaidToSettle} kind="amount" currency={cur} /></dd></div>}
      </dl>
    </section>
  );
}

function Terms({ t }: { t: S["VisTerms"] }) {
  const refs = (list: S["VisReference"][]) => list.map((r, i) => (
    <span key={i}>{i > 0 && "; "}{r.number.status !== "NOT_APPLICABLE" ? <Val v={r.number} /> : "bez numeru"}{r.date.status !== "NOT_APPLICABLE" && <> z <Val v={r.date} kind="date" /></>}</span>
  ));
  return (
    <section className="vis-block">
      <h3>Warunki transakcji</h3>
      <dl>
        {t.contracts.length > 0 && <div className="vis-row"><dt>Umowy</dt><dd>{refs(t.contracts)}</dd></div>}
        {t.orders.length > 0 && <div className="vis-row"><dt>Zamówienia</dt><dd>{refs(t.orders)}</dd></div>}
        {t.batchNumbers.length > 0 && <div className="vis-row"><dt>Partie towaru</dt><dd>{t.batchNumbers.map((b, i) => <span key={i}>{i > 0 && ", "}<Val v={b} /></span>)}</dd></div>}
        {t.deliveryTerms.status !== "NOT_APPLICABLE" && <div className="vis-row"><dt>Warunki dostawy</dt><dd><Val v={t.deliveryTerms} /></dd></div>}
        {t.contractRate.status !== "NOT_APPLICABLE" && <div className="vis-row"><dt>Kurs umowny</dt><dd><Val v={t.contractRate} kind="qty" /> <Val v={t.contractCurrency} /></dd></div>}
        {t.transportEntries > 0 && <div className="vis-row"><dt>Transport</dt><dd>{t.transportEntries} wpis(y) — szczegóły w oryginale</dd></div>}
      </dl>
    </section>
  );
}

function Footer({ f }: { f: S["VisFooter"] }) {
  return (
    <footer className="vis-block vis-footer">
      {f.texts.map((t, i) => <p key={i}><Val v={t} /></p>)}
      {f.registers.map((r, i) => (
        <p key={`r${i}`} className="small">
          {r.fullName.status !== "NOT_APPLICABLE" && <><Val v={r.fullName} /> · </>}
          {([["KRS", r.krs], ["REGON", r.regon], ["BDO", r.bdo]] as const).filter(([, v]) => v.status !== "NOT_APPLICABLE")
            .map(([k, v], j) => <span key={k}>{j > 0 && " · "}{k}: <Val v={v} /></span>)}
        </p>
      ))}
    </footer>
  );
}
