import { useState } from "react";
import { Link, useNavigate, useParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { emptyLine, fromInput, LinesEditor, toInput, type LineDraft } from "../components/LinesEditor";
import { ErrorBox, Field, Notice, Page, Q, Section } from "../components/ui";
import { useCompanyScope } from "../app/data";
import { todayIso } from "../lib/format";
import { issuanceModes } from "../lib/labels";

export default function InvoiceEditorPage() {
  const { officeId, companyId } = useCompanyScope();
  const { invoiceId } = useParams();
  const q = useQuery({
    queryKey: ["c", companyId, "invoice", invoiceId],
    queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/invoices/{id}", { params: { path: { officeId, companyId, id: invoiceId! } } })),
    enabled: !!invoiceId,
  });
  if (!invoiceId) return <Editor existing={null} />;
  return <Q q={q}>{(d) => <Editor existing={d} />}</Q>;
}

interface Form { seriesId: string; customerId: string; issueDate: string; saleDate: string; currency: string; paymentDueDate: string; bankAccount: string;
  exemptionBasis: string; issuanceMode: string; issuePlace: string; annex15: "" | "yes" | "no" }

function initial(d: S["InvoiceDetail"] | null): { form: Form; lines: LineDraft[] } {
  const today = todayIso();
  const blank: Form = { seriesId: "", customerId: "", issueDate: today, saleDate: today, currency: "PLN", paymentDueDate: "", bankAccount: "", exemptionBasis: "", issuanceMode: "Online", issuePlace: "", annex15: "" };
  if (!d) return { form: blank, lines: [emptyLine()] };
  const v = d.versions.find((x) => x.version === d.currentVersion);
  let draft: Partial<S["InvoiceInput"]> = {};
  try { draft = JSON.parse(v?.draft ?? "{}") as Partial<S["InvoiceInput"]>; } catch { /* keep blank */ }
  return {
    form: {
      seriesId: draft.seriesId ?? "", customerId: draft.customerId ?? "", issueDate: draft.issueDate ?? today, saleDate: draft.saleDate ?? today, currency: draft.currency ?? "PLN",
      paymentDueDate: draft.paymentDueDate ?? "", bankAccount: draft.bankAccount ?? "", exemptionBasis: draft.exemptionBasis ?? "", issuanceMode: draft.issuanceMode ?? "Online",
      issuePlace: draft.issuePlace ?? "", annex15: draft.annex15Declared === true ? "yes" : draft.annex15Declared === false ? "no" : "",
    },
    lines: (draft.lines ?? []).map(fromInput),
  };
}

function Editor({ existing }: { existing: S["InvoiceDetail"] | null }) {
  const { officeId, companyId } = useCompanyScope();
  const navigate = useNavigate();
  const path = { officeId, companyId };
  const base = `/o/${officeId}/c/${companyId}/billing`;
  const [{ form: f0, lines: l0 }] = useState(() => initial(existing));
  const [f, setF] = useState<Form>(f0);
  const [lines, setLines] = useState<LineDraft[]>(l0.length ? l0 : [emptyLine()]);
  const customers = useQuery({ queryKey: ["c", companyId, "customers", ""], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/customers", { params: { path, query: {} } })) });
  const series = useQuery({ queryKey: ["c", companyId, "series"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/series", { params: { path } })) });
  const catalog = useQuery({ queryKey: ["c", companyId, "catalog"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/catalog", { params: { path } })) });
  const kind = existing?.invoice.kind ?? "Vat";
  const input = toInput(lines);
  const hasZw = lines.some((l) => l.vatRateCode === "zw");
  const body = (): S["InvoiceInput"] => ({
    seriesId: f.seriesId, customerId: f.customerId, issueDate: f.issueDate, saleDate: f.saleDate, currency: f.currency.trim().toUpperCase(), lines: input!,
    paymentDueDate: f.paymentDueDate || null, bankAccount: f.bankAccount.trim() || null, exemptionBasis: hasZw ? f.exemptionBasis.trim() || null : null,
    issuanceMode: f.issuanceMode, issuePlace: f.issuePlace.trim() || null, annex15Declared: f.annex15 === "" ? null : f.annex15 === "yes",
  });
  const save = useAction<void, string>(
    async () => {
      if (existing) {
        await call(() => api.PUT("/api/o/{officeId}/c/{companyId}/invoices/{id}", { params: { path: { ...path, id: existing.invoice.id } }, body: { invoice: body(), rowVersion: existing.invoice.rowVersion } }));
        return existing.invoice.id;
      }
      return (await call(() => api.POST("/api/o/{officeId}/c/{companyId}/invoices", { params: { path }, body: body() }))).id;
    },
    { success: "Zapisano szkic. Następny krok: walidacja.", invalidate: [["c", companyId], ["o", officeId]], onSuccess: (id) => navigate(`${base}/${id}`) },
  );
  const set = (p: Partial<Form>) => setF({ ...f, ...p });
  const noSeries = series.data && !series.data.some((s) => s.active && s.kind === kind);
  const noCustomers = customers.data && !customers.data.some((c) => c.active);
  return (
    <Page title={existing ? `Edycja: ${existing.invoice.number ?? "szkic"}` : "Nowa faktura"} actions={<Link to={existing ? `${base}/${existing.invoice.id}` : base}>Anuluj</Link>}>
      {existing && existing.invoice.status !== "Draft" && <Notice tone="warn">Zapis zmian utworzy nową wersję i unieważni walidację oraz zatwierdzenie.</Notice>}
      {(noSeries || noCustomers) && (
        <Notice tone="warn" title="Brakuje danych podstawowych">
          {noSeries && <p>Dodaj aktywną serię numeracji ({kind === "Correction" ? "korekt" : "faktur VAT"}) w zakładce Serie numeracji.</p>}
          {noCustomers && <p>Dodaj kontrahenta w zakładce Kontrahenci.</p>}
          <Link to={base}>Przejdź do fakturowania</Link>
        </Notice>
      )}
      <form className="stack" onSubmit={(e) => { e.preventDefault(); save.mutate(undefined); }}>
        <Section title="Nagłówek">
          <div className="grid three">
            <Field label="Seria">{(id) => <select id={id} required value={f.seriesId} onChange={(e) => set({ seriesId: e.target.value })}><option value="">— wybierz —</option>{series.data?.filter((s) => (s.active && s.kind === kind) || s.id === f.seriesId).map((s) => <option key={s.id} value={s.id}>{s.name} ({s.preview ?? s.pattern})</option>)}</select>}</Field>
            <Field label="Nabywca">{(id) => <select id={id} required value={f.customerId} onChange={(e) => set({ customerId: e.target.value })}><option value="">— wybierz —</option>{customers.data?.filter((c) => c.active || c.id === f.customerId).map((c) => <option key={c.id} value={c.id}>{c.name}{c.nip ? ` (${c.nip})` : ""}</option>)}</select>}</Field>
            <Field label="Waluta">{(id) => <input id={id} required maxLength={3} pattern="[A-Za-z]{3}" value={f.currency} onChange={(e) => set({ currency: e.target.value.toUpperCase() })} />}</Field>
            <Field label="Data wystawienia">{(id) => <input id={id} type="date" required value={f.issueDate} onChange={(e) => set({ issueDate: e.target.value })} />}</Field>
            <Field label="Data sprzedaży">{(id) => <input id={id} type="date" required value={f.saleDate} onChange={(e) => set({ saleDate: e.target.value })} />}</Field>
            <Field label="Termin płatności">{(id) => <input id={id} type="date" value={f.paymentDueDate} onChange={(e) => set({ paymentDueDate: e.target.value })} />}</Field>
            <Field label="Rachunek bankowy" hint="Puste — rachunek z ustawień firmy.">{(id, d) => <input id={id} aria-describedby={d} maxLength={34} value={f.bankAccount} onChange={(e) => set({ bankAccount: e.target.value })} />}</Field>
            <Field label="Miejsce wystawienia">{(id) => <input id={id} maxLength={256} value={f.issuePlace} onChange={(e) => set({ issuePlace: e.target.value })} />}</Field>
            <Field label="Tryb wystawienia">{(id) => <select id={id} value={f.issuanceMode} onChange={(e) => set({ issuanceMode: e.target.value })}>{issuanceModes.map(([k, t]) => <option key={k} value={k}>{t}</option>)}</select>}</Field>
          </div>
          <Field label="Towary/usługi z załącznika nr 15 (mechanizm podzielonej płatności)" hint="Powyżej 15 000 PLN brutto wymagana jest jawna deklaracja — brak odpowiedzi nie jest traktowany jako „nie”.">{(id, d) => (
            <select id={id} aria-describedby={d} value={f.annex15} onChange={(e) => set({ annex15: e.target.value as Form["annex15"] })}>
              <option value="">nie określono</option><option value="yes">tak</option><option value="no">nie</option>
            </select>)}
          </Field>
          {hasZw && <Field label="Podstawa zwolnienia z VAT (wymagana dla stawki zw)">{(id) => <input id={id} required maxLength={256} value={f.exemptionBasis} onChange={(e) => set({ exemptionBasis: e.target.value })} />}</Field>}
        </Section>
        <LinesEditor lines={lines} onChange={setLines} catalog={catalog.data} />
        {!input && <p className="muted" role="status">Uzupełnij opis, jednostkę, ilość i cenę w każdej pozycji (liczby z przecinkiem lub kropką).</p>}
        {save.error && <ErrorBox error={save.error} />}
        <div className="buttons"><button type="submit" className="primary" disabled={save.isPending || !input}>Zapisz szkic</button></div>
      </form>
    </Page>
  );
}
