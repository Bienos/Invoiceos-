import { useState } from "react";
import { Link, useNavigate, useParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { fromInput, LinesEditor, toInput, type LineDraft } from "../components/LinesEditor";
import { QrCode } from "../components/QrCode";
import { Badge, DataTable, Dialog, ErrorBox, Field, Hash, Issues, KeyValue, Notice, Page, Q, Section, Tag } from "../components/ui";
import { useCompany, useCompanyScope } from "../app/data";
import { date, dateTime, money, todayIso } from "../lib/format";
import { issuanceModes } from "../lib/labels";

interface Totals { net: number; vat: number; gross: number; perRate: { rateCode: string; net: number; vat: number }[] }
interface Issue { code: string; path: string | null; message: string }
function json<T>(s: string | null | undefined): T | null { if (!s) return null; try { return JSON.parse(s) as T; } catch { return null; } }

export default function InvoicePage() {
  const { officeId, companyId } = useCompanyScope();
  const { invoiceId = "" } = useParams();
  const q = useQuery({
    queryKey: ["c", companyId, "invoice", invoiceId],
    queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/invoices/{id}", { params: { path: { officeId, companyId, id: invoiceId } } })),
    refetchInterval: (qq) => (["Queued", "Submitting", "Submitted", "SubmittedUnknown"].includes(qq.state.data?.invoice.status ?? "") ? 3000 : false),
  });
  return <Q q={q}>{(d) => <InvoiceView d={d} />}</Q>;
}

function InvoiceView({ d }: { d: S["InvoiceDetail"] }) {
  const { officeId, companyId } = useCompanyScope();
  const { company } = useCompany();
  const navigate = useNavigate();
  const inv = d.invoice;
  const base = `/o/${officeId}/c/${companyId}/billing`;
  const path = { officeId, companyId, id: inv.id };
  const inval = [["c", companyId], ["o", officeId]];
  const current = d.versions.find((v) => v.version === d.currentVersion) ?? d.versions[d.versions.length - 1];
  const totals = json<Totals>(current?.totals);
  const issues = json<Issue[]>(current?.validationIssues) ?? [];
  const lastAttempt = d.attempts[d.attempts.length - 1];
  const [confirm, setConfirm] = useState<null | "approve" | "submit" | "offline" | "cancel" | "resubmit" | "correct">(null);
  const [reason, setReason] = useState("");
  const rv = { rowVersion: inv.rowVersion };

  const validate = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/invoices/{id}/validate", { params: { path }, body: rv })),
    { success: (r) => (r.valid ? "Faktura poprawna — gotowa do zatwierdzenia." : "Walidacja wykazała błędy."), invalidate: inval },
  );
  const approve = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/invoices/{id}/approve", { params: { path }, body: { xmlSha256: current!.xmlSha256!, rowVersion: inv.rowVersion } })),
    { success: "Zatwierdzono tę wersję faktury.", invalidate: inval, onSuccess: () => setConfirm(null) },
  );
  const submit = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/invoices/{id}/submit", { params: { path }, body: rv })),
    { success: "Faktura w kolejce do wysyłki.", invalidate: inval, onSuccess: () => setConfirm(null) },
  );
  const resubmit = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/invoices/{id}/resubmit", { params: { path }, body: rv })),
    { success: "Zlecono ponowną wysyłkę.", invalidate: inval, onSuccess: () => setConfirm(null) },
  );
  const offline = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/invoices/{id}/offline", { params: { path }, body: rv })),
    { success: "Wystawiono w trybie offline. Pilnuj terminu dosłania do KSeF.", invalidate: inval, onSuccess: () => setConfirm(null) },
  );
  const cancel = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/invoices/{id}/cancel", { params: { path }, body: { rowVersion: inv.rowVersion, reason: reason.trim() } })),
    { success: "Anulowano fakturę.", invalidate: inval, onSuccess: () => { setConfirm(null); setReason(""); } },
  );

  const s = inv.status;
  const editable = ["Draft", "Validated", "Approved", "Rejected", "Failed"].includes(s);
  const canValidate = ["Draft", "Rejected", "Failed"].includes(s);
  const canCancel = editable && !d.attempts.some((a) => a.state !== "Rejected" && a.state !== "ProvedAbsent");
  const provedAbsent = s === "Approved" && lastAttempt?.state === "ProvedAbsent";

  return (
    <Page title={`${inv.kind === "Correction" ? "Korekta" : "Faktura"} ${inv.number ?? "(szkic)"}`}
      description={<><Badge kind="invoice" code={s} /> · {inv.customerName ?? "brak nabywcy"} · {inv.ksefEnvironment ? <Badge kind="env" code={inv.ksefEnvironment} /> : "środowisko ustalane przy wysyłce"}</>}
      actions={<Link to={base}>← Faktury</Link>}>
      {company?.killSwitch && <Notice tone="bad" title="Zapisy wstrzymane">Wyłącznik awaryjny firmy jest włączony — wysyłki są zablokowane.</Notice>}
      {s === "SubmittedUnknown" && (
        <Notice tone="warn" title="Wynik wysyłki nieznany">
          Odpowiedź KSeF nie dotarła. System sprawdza w KSeF, czy faktura została przyjęta (wyszukiwanie po skrócie dokumentu). Nie wystawiaj faktury ponownie — duplikat w KSeF jest nieodwracalny.
        </Notice>
      )}
      {provedAbsent && <Notice tone="info" title="Potwierdzono brak faktury w KSeF">Poprzednia próba nie dotarła do KSeF (sprawdzono po upływie okna pewności). Możesz bezpiecznie wysłać ponownie.</Notice>}
      {s === "OfflineIssued" && <Notice tone="warn" title="Faktura offline">Termin dosłania do KSeF: <strong>{date(inv.offlineDeadline)}</strong>. Podstawa: {d.offlineBasis ?? "—"}.</Notice>}
      {s === "Rejected" && lastAttempt && <Notice tone="bad" title="KSeF odrzucił fakturę">{lastAttempt.statusCode ?? ""} {lastAttempt.statusDescription ?? ""}. Popraw treść, zwaliduj i zatwierdź ponownie.</Notice>}

      <div className="toolbar" role="toolbar" aria-label="Akcje faktury">
        {editable && <Link className="button" to={`${base}/${inv.id}/edit`}>Edytuj</Link>}
        {canValidate && <button type="button" className="primary" disabled={validate.isPending} onClick={() => validate.mutate(undefined)}>Waliduj (FA(3) + XSD)</button>}
        {s === "Validated" && <button type="button" className="primary" onClick={() => setConfirm("approve")}>Zatwierdź…</button>}
        {s === "Approved" && !provedAbsent && inv.issuanceMode === "Online" && <button type="button" className="primary" onClick={() => setConfirm("submit")}>Wyślij do KSeF…</button>}
        {s === "Approved" && !provedAbsent && inv.issuanceMode !== "Online" && <button type="button" className="primary" onClick={() => setConfirm("offline")}>Wystaw offline…</button>}
        {s === "OfflineIssued" && <button type="button" className="primary" onClick={() => setConfirm("submit")}>Doślij do KSeF…</button>}
        {provedAbsent && <button type="button" className="primary" onClick={() => setConfirm("resubmit")}>Wyślij ponownie…</button>}
        {s === "Accepted" && <button type="button" onClick={() => setConfirm("correct")}>Wystaw korektę…</button>}
        {current?.xmlObjectId && <a className="button" href={`/api/o/${officeId}/c/${companyId}/invoices/${inv.id}/xml`} download>Pobierz XML</a>}
        {d.upoObjectId && <a className="button" href={`/api/o/${officeId}/c/${companyId}/invoices/${inv.id}/upo`} download>Pobierz UPO</a>}
        {canCancel && <button type="button" className="danger" onClick={() => setConfirm("cancel")}>Anuluj…</button>}
      </div>
      {validate.error && <ErrorBox error={validate.error} />}
      {validate.data && !validate.data.valid && <Issues title="Faktura zawiera błędy." issues={validate.data.issues} />}

      <div className="grid two">
        <Section title="Podsumowanie">
          <KeyValue items={[
            ["Numer", inv.number ?? "nadawany przy walidacji"],
            ["Numer KSeF", inv.ksefNumber ? <span className="mono">{inv.ksefNumber}</span> : "—"],
            ["Data wystawienia", date(inv.issueDate)],
            ["Tryb wystawienia", issuanceModes.find(([k]) => k === inv.issuanceMode)?.[1] ?? inv.issuanceMode],
            ["Waluta", inv.currency],
            ["Źródło", inv.source],
            ["Wersja", `${d.currentVersion}`],
            ["Korekta faktury", d.correctionOfInvoiceId ? <Link key="c" to={`${base}/${d.correctionOfInvoiceId}`}>pokaż fakturę pierwotną</Link> : "—"],
          ]} />
        </Section>
        <Section title="Kwoty (obliczone przez serwer)">
          {totals ? (
            <>
              <table className="table compact"><caption className="sr-only">Podsumowanie stawek</caption>
                <thead><tr><th scope="col">Stawka</th><th scope="col" className="num">Netto</th><th scope="col" className="num">VAT</th></tr></thead>
                <tbody>{totals.perRate.map((r) => <tr key={r.rateCode}><td>{r.rateCode}</td><td className="num">{money(r.net, inv.currency)}</td><td className="num">{money(r.vat, inv.currency)}</td></tr>)}</tbody>
                <tfoot><tr><th scope="row">Razem</th><td className="num">{money(totals.net, inv.currency)}</td><td className="num">{money(totals.vat, inv.currency)}</td></tr>
                  <tr><th scope="row">Brutto</th><td className="num" colSpan={2}><strong>{money(totals.gross, inv.currency)}</strong></td></tr></tfoot>
              </table>
              <p className="muted">Zasady podatkowe: {current?.taxRuleVersion ?? "—"}</p>
            </>
          ) : <p className="muted">Kwoty pojawią się po walidacji.</p>}
        </Section>
      </div>

      {(d.verificationUrl || d.verificationNote) && (
        <Section title="Kod weryfikacyjny (KOD I)">
          {d.verificationUrl ? <QrCode value={d.verificationUrl} label="Kod QR weryfikacji faktury" /> : <p className="muted">{d.verificationNote}</p>}
        </Section>
      )}

      <Section title="Zatwierdzenie">
        {d.approval ? (
          <KeyValue items={[["Wersja", `${d.approval.version}`], ["Skrót XML", <Hash key="h" value={d.approval.xmlSha256} />], ["Zatwierdzono", dateTime(d.approval.approvedAt)],
            ["Stan", d.approval.invalidatedAt ? <Tag key="i" tone="neutral">unieważnione: {d.approval.invalidationReason ?? "zmiana treści"}</Tag> : <Tag key="v" tone="ok">ważne</Tag>]]} />
        ) : <p className="muted">Brak zatwierdzenia. Zatwierdzenie dotyczy dokładnie jednej wersji (skrót SHA-256 XML) — każda zmiana je unieważnia.</p>}
      </Section>

      <Section title="Próby wysyłki">
        {d.attempts.length === 0 ? <p className="muted">Faktura nie była wysyłana.</p> : (
          <DataTable<S["SubmissionAttemptDto"]> caption="Próby wysyłki do KSeF" rows={d.attempts} rowKey={(a) => a.id} columns={[
            { key: "n", header: "#", cell: (a) => a.attemptNo },
            { key: "v", header: "Wersja", cell: (a) => a.version },
            { key: "s", header: "Stan", cell: (a) => <Badge kind="attempt" code={a.state} /> },
            { key: "k", header: "Wynik pewny", cell: (a) => (a.outcomeKnown ? "tak" : <Tag tone="warn">nie</Tag>) },
            { key: "c", header: "Kod KSeF", cell: (a) => (a.statusCode === null ? "—" : `${a.statusCode} ${a.statusDescription ?? ""}`) },
            { key: "ks", header: "Numer KSeF", cell: (a) => (a.ksefNumber ? <span className="mono">{a.ksefNumber}</span> : "—") },
            { key: "r", header: "Uzgodnienie", cell: (a) => a.reconciliationNote ?? "—" },
            { key: "t", header: "Rozpoczęto", cell: (a) => dateTime(a.startedAt) },
          ]} />
        )}
      </Section>

      <Section title="Wersje">
        <DataTable<S["InvoiceVersionDto"]> caption="Wersje faktury" rows={[...d.versions].reverse()} rowKey={(v) => String(v.version)} columns={[
          { key: "v", header: "Wersja", cell: (v) => v.version },
          { key: "x", header: "Schemat", cell: (v) => (v.schemaValid === null ? "nie walidowano" : v.schemaValid ? <Tag tone="ok">zgodny</Tag> : <Tag tone="bad">błędy</Tag>) },
          { key: "h", header: "SHA-256 XML", cell: (v) => <Hash value={v.xmlSha256} /> },
          { key: "t", header: "Zasady", cell: (v) => v.taxRuleVersion ?? "—" },
          { key: "c", header: "Utworzono", cell: (v) => dateTime(v.createdAt) },
        ]} />
        <Issues title="Błędy walidacji bieżącej wersji" issues={issues} />
      </Section>

      <Dialog open={confirm === "approve"} title="Zatwierdź fakturę" onClose={() => setConfirm(null)} footer={<>
        <button type="button" onClick={() => setConfirm(null)}>Anuluj</button>
        <button type="button" className="primary" disabled={approve.isPending || !current?.xmlSha256} onClick={() => approve.mutate(undefined)}>Zatwierdzam tę wersję</button>
      </>}>
        <p>Zatwierdzasz wersję <strong>{current?.version}</strong> faktury <strong>{inv.number}</strong> na kwotę brutto <strong>{totals ? money(totals.gross, inv.currency) : "—"}</strong>.</p>
        <p>Skrót SHA-256 XML: <code className="hash-full">{current?.xmlSha256}</code></p>
        <p className="muted">Wysłana zostanie dokładnie ta treść. Każda późniejsza zmiana unieważnia zatwierdzenie.</p>
        {approve.error && <ErrorBox error={approve.error} />}
      </Dialog>

      <Dialog open={confirm === "submit" || confirm === "resubmit"} title="Wyślij do KSeF" onClose={() => setConfirm(null)} footer={<>
        <button type="button" onClick={() => setConfirm(null)}>Anuluj</button>
        <button type="button" className="primary" disabled={submit.isPending || resubmit.isPending} onClick={() => (confirm === "resubmit" ? resubmit : submit).mutate(undefined)}>Wyślij</button>
      </>}>
        <p>Faktura zostanie wysłana przez bramkę zapisu do środowiska skonfigurowanego dla firmy.
          {company?.isDemo ? " Firma demonstracyjna — wysyłka trafia wyłącznie do symulatora DEMO." : " Wysyłka produkcyjna wymaga osobno zatwierdzonego włączenia (Automatyzacje → Wysyłka produkcyjna)."}</p>
        <p className="muted">Jeśli odpowiedź nie dotrze, faktura otrzyma status „wynik nieznany” i zostanie uzgodniona — nigdy nie jest wysyłana ponownie automatycznie.</p>
        {(submit.error ?? resubmit.error) && <ErrorBox error={submit.error ?? resubmit.error} />}
      </Dialog>

      <Dialog open={confirm === "offline"} title="Wystaw w trybie offline" onClose={() => setConfirm(null)} footer={<>
        <button type="button" onClick={() => setConfirm(null)}>Anuluj</button>
        <button type="button" className="primary" disabled={offline.isPending} onClick={() => offline.mutate(undefined)}>Wystaw offline</button>
      </>}>
        <p>Tryb: <strong>{issuanceModes.find(([k]) => k === inv.issuanceMode)?.[1] ?? inv.issuanceMode}</strong>. Serwer wyznaczy termin dosłania i sprawdzi podstawę trybu (dla niedostępności i trybu awaryjnego — zarejestrowany komunikat).</p>
        {offline.error && <ErrorBox error={offline.error} />}
      </Dialog>

      <Dialog open={confirm === "cancel"} title="Anuluj fakturę" onClose={() => setConfirm(null)} footer={<>
        <button type="button" onClick={() => setConfirm(null)}>Wróć</button>
        <button type="button" className="danger" disabled={cancel.isPending || !reason.trim()} onClick={() => cancel.mutate(undefined)}>Anuluj fakturę</button>
      </>}>
        <p>Anulować można tylko fakturę, która nie trafiła do KSeF. Numer pozostaje w historii serii.</p>
        <Field label="Powód">{(id) => <input id={id} required maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} />}</Field>
        {cancel.error && <ErrorBox error={cancel.error} />}
      </Dialog>

      {confirm === "correct" && current && <CorrectionDialog original={inv} draft={current.draft} onClose={() => setConfirm(null)} onCreated={(id) => navigate(`${base}/${id}`)} />}
    </Page>
  );
}

function CorrectionDialog({ original, draft, onClose, onCreated }: { original: S["InvoiceListItem"]; draft: string; onClose: () => void; onCreated: (id: string) => void }) {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const series = useQuery({ queryKey: ["c", companyId, "series"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/series", { params: { path } })) });
  const parsed = json<{ lines?: { description: string; unit: string; quantity: number; unitNetPrice: number; vatRateCode: string }[] }>(draft);
  const [lines, setLines] = useState<LineDraft[]>(() => (parsed?.lines ?? []).map(fromInput));
  const [seriesId, setSeriesId] = useState("");
  const [issueDate, setIssueDate] = useState(todayIso());
  const [reason, setReason] = useState("");
  const [type, setType] = useState("1");
  const input = toInput(lines);
  const save = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/invoices/corrections", { params: { path }, body: {
      originalInvoiceId: original.id, seriesId, issueDate, reason: reason.trim(), correctionType: Number(type), linesAfter: input!,
    } })),
    { success: "Utworzono szkic korekty.", invalidate: [["c", companyId]], onSuccess: (r) => onCreated(r.id) },
  );
  return (
    <Dialog open title={`Korekta faktury ${original.number ?? ""}`} onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="submit" form="correction-form" className="primary" disabled={save.isPending || !input || !seriesId || !reason.trim()}>Utwórz szkic korekty</button>
    </>}>
      <form id="correction-form" className="stack" onSubmit={(e) => { e.preventDefault(); save.mutate(undefined); }}>
        <p className="muted">Podaj pozycje <strong>po korekcie</strong>. Pozycje przed korektą i różnice ustala serwer na podstawie przyjętej wersji faktury pierwotnej.</p>
        <div className="grid two">
          <Field label="Seria korekt">{(id) => <select id={id} required value={seriesId} onChange={(e) => setSeriesId(e.target.value)}><option value="">— wybierz —</option>{series.data?.filter((x) => x.active && x.kind === "Correction").map((x) => <option key={x.id} value={x.id}>{x.name}</option>)}</select>}</Field>
          <Field label="Data wystawienia">{(id) => <input id={id} type="date" required value={issueDate} onChange={(e) => setIssueDate(e.target.value)} />}</Field>
        </div>
        <Field label="Przyczyna korekty">{(id) => <input id={id} required maxLength={256} value={reason} onChange={(e) => setReason(e.target.value)} />}</Field>
        <Field label="Typ skutku korekty (pole TypKorekty)" hint="Wybór ma skutki podatkowe — decyzję podejmuje księgowy.">{(id, dd) => (
          <select id={id} aria-describedby={dd} value={type} onChange={(e) => setType(e.target.value)}>
            <option value="1">1 — w dacie ujęcia faktury pierwotnej</option>
            <option value="2">2 — w dacie wystawienia faktury korygującej</option>
            <option value="3">3 — w dacie innej (także gdy daty różnią się dla pozycji)</option>
          </select>)}
        </Field>
        <LinesEditor lines={lines.length ? lines : []} onChange={setLines} />
        {save.error && <ErrorBox error={save.error} />}
      </form>
    </Dialog>
  );
}
