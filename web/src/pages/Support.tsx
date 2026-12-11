import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { DataTable, Dialog, Empty, ErrorBox, Field, KeyValue, Notice, Page, Q, Section, Tag } from "../components/ui";
import { useCompanies, useScope } from "../app/data";
import { dateTime } from "../lib/format";

export const supportCategories: [string, string][] = [
  ["KSEF", "KSeF i synchronizacja"], ["IMPORT", "Import plików (ERP, bank, XML)"], ["RECONCILIATION", "Uzgodnienia i wyjątki"],
  ["BILLING", "Fakturowanie"], ["ACCOUNT", "Konto, biuro, plan"], ["SECURITY", "Bezpieczeństwo i dostęp"], ["OTHER", "Inne"],
];
const categoryLabel = Object.fromEntries(supportCategories);

function StatusTag({ status }: { status: string }) {
  return status === "OPEN" ? <Tag tone="warn">oczekuje</Tag> : status === "ANSWERED" ? <Tag tone="ok">odpowiedziano</Tag> : <Tag tone="neutral">zamknięte</Tag>;
}

export default function SupportPage() {
  const { officeId } = useScope();
  const companies = useCompanies(officeId);
  const q = useQuery({ queryKey: ["o", officeId, "support"], queryFn: () => call(() => api.GET("/api/o/{officeId}/support-requests", { params: { path: { officeId } } })) });
  const [category, setCategory] = useState("KSEF");
  const [company, setCompany] = useState("");
  const [subject, setSubject] = useState("");
  const [message, setMessage] = useState("");
  const [open, setOpen] = useState<S["SupportRequestDto"] | null>(null);
  const create = useAction(
    () => call(() => api.POST("/api/o/{officeId}/support-requests", { params: { path: { officeId } }, body: {
      category, subject: subject.trim(), message: message.trim(), companyId: company || null,
    } })),
    { success: "Wysłano zgłoszenie. Odpowiedź pojawi się na tej stronie.", invalidate: [["o", officeId, "support"]], onSuccess: () => { setSubject(""); setMessage(""); } },
  );
  const companyName = (id: string | null | undefined) => companies.data?.find((c) => c.id === id)?.name ?? "—";
  return (
    <Page title="Pomoc" description="Zgłoś problem zespołowi wsparcia. Widzisz swoje zgłoszenia; właściciel biura widzi wszystkie zgłoszenia biura.">
      <Notice tone="warn" title="Nie wpisuj danych wrażliwych">
        Nie wklejaj treści faktur, numerów rachunków, haseł, tokenów ani kodów logowania. Opisz problem i podaj identyfikator zgłoszenia
        z komunikatu błędu (np. <code>00-…</code>). Otwarcie treści zgłoszenia przez operatora wsparcia jest zapisywane w dzienniku zdarzeń biura.
      </Notice>
      <Section title="Nowe zgłoszenie">
        <form className="stack" onSubmit={(e) => { e.preventDefault(); create.mutate(undefined); }}>
          <div className="filters">
            <Field label="Kategoria">{(id) => <select id={id} value={category} onChange={(e) => setCategory(e.target.value)}>
              {supportCategories.map(([k, t]) => <option key={k} value={k}>{t}</option>)}
            </select>}</Field>
            <Field label="Firma (opcjonalnie)">{(id) => <select id={id} value={company} onChange={(e) => setCompany(e.target.value)}>
              <option value="">— dotyczy całego biura —</option>
              {companies.data?.filter((c) => c.granted).map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
            </select>}</Field>
          </div>
          <Field label="Temat">{(id) => <input id={id} required minLength={3} maxLength={200} value={subject} onChange={(e) => setSubject(e.target.value)} />}</Field>
          <Field label="Opis problemu" hint="Do 4000 znaków. Co próbowałeś zrobić, co się stało, kiedy.">{(id, d) =>
            <textarea id={id} aria-describedby={d} required rows={5} maxLength={4000} value={message} onChange={(e) => setMessage(e.target.value)} />}</Field>
          <div><button type="submit" className="primary" disabled={create.isPending || subject.trim().length < 3 || message.trim().length < 1}>Wyślij zgłoszenie</button></div>
          {create.error && <ErrorBox error={create.error} />}
        </form>
      </Section>
      <Section title="Zgłoszenia">
        <Q q={q}>{(rows) => rows.length === 0 ? <Empty title="Brak zgłoszeń.">Zgłoszenia i odpowiedzi wsparcia pojawią się tutaj.</Empty> : (
          <DataTable<S["SupportRequestDto"]> caption="Zgłoszenia do wsparcia" rows={rows} rowKey={(r) => r.id} onOpen={setOpen} columns={[
            { key: "c", header: "Utworzono", cell: (r) => dateTime(r.createdAt) },
            { key: "t", header: "Temat", cell: (r) => <>{r.subject}{r.mine && <> <Tag tone="neutral">Twoje</Tag></>}</> },
            { key: "k", header: "Kategoria", cell: (r) => categoryLabel[r.category] ?? r.category },
            { key: "s", header: "Status", cell: (r) => <StatusTag status={r.status} /> },
            { key: "o", header: "", cell: (r) => <button type="button" onClick={() => setOpen(r)}>Pokaż</button> },
          ]} />
        )}</Q>
      </Section>
      {open && (
        <Dialog open title={`Zgłoszenie: ${open.subject}`} onClose={() => setOpen(null)}>
          <KeyValue items={[["Status", <StatusTag key="s" status={open.status} />], ["Kategoria", categoryLabel[open.category] ?? open.category],
            ["Firma", companyName(open.companyId)], ["Utworzono", dateTime(open.createdAt)],
            ["Odczytane przez wsparcie", open.readByOperator ? "tak (zapisano w dzienniku zdarzeń)" : "jeszcze nie"]]} />
          <h3>Opis</h3>
          <p className="prewrap">{open.message}</p>
          <h3>Odpowiedź</h3>
          {open.answer ? <><p className="prewrap">{open.answer}</p><p className="muted small">{open.answeredBy} · {open.answeredAt ? dateTime(open.answeredAt) : ""}</p></>
            : <p className="muted">Brak odpowiedzi.</p>}
        </Dialog>
      )}
    </Page>
  );
}
