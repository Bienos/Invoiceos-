import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { api, call, upload, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, DataTable, Dialog, Empty, ErrorBox, Field, KeyValue, Notice, Page, Q, Section, TabPanel, Tabs, Tag } from "../components/ui";
import { useCapabilities, useCompany, useCompanyScope } from "../app/data";
import { ago, date, dateTime, integer } from "../lib/format";
import { fileToBase64, textToBase64 } from "../lib/base64";
import { label, sourceLabels } from "../lib/labels";
import { ImportTable, importKinds } from "./Billing";

type Tab = "ksef" | "imports" | "snapshots" | "status";

export default function IntegrationsPage() {
  const [tab, setTab] = useState<Tab>("ksef");
  const caps = useCapabilities();
  return (
    <Page title="Integracje" description="Połączenia z KSeF, importy plików i stan pokrycia źródeł. Niedostępne funkcje są wyraźnie oznaczone — nic nie jest symulowane po cichu.">
      <Q q={caps}>{(c) => (
        <details className="capabilities">
          <summary>Dostępność funkcji w tym wdrożeniu ({c.filter((x) => !x.available).length} niedostępnych)</summary>
          <ul>{c.map((x) => <li key={x.key}>{x.available ? <Tag tone="ok">dostępne</Tag> : <Tag tone="neutral">niedostępne</Tag>} <code>{x.key}</code> ({x.mode}){x.reason ? ` — ${x.reason}` : ""}</li>)}</ul>
        </details>
      )}</Q>
      <Tabs label="Obszar integracji" value={tab} onChange={setTab} tabs={[["ksef", "Połączenia KSeF"], ["status", "Synchronizacja"], ["imports", "Importy"], ["snapshots", "Zrzuty źródeł"]]} />
      <TabPanel id={tab}>{tab === "ksef" ? <Connections /> : tab === "status" ? <SyncStatus /> : tab === "imports" ? <Imports /> : <Snapshots />}</TabPanel>
    </Page>
  );
}

function Connections() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const q = useQuery({ queryKey: ["c", companyId, "connections"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/connections", { params: { path } })) });
  const [adding, setAdding] = useState(false);
  const [cred, setCred] = useState<S["ConnectionDto"] | null>(null);
  const [revoke, setRevoke] = useState<S["ConnectionDto"] | null>(null);
  const sync = useAction(
    (id: string) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/connections/{id}/sync", { params: { path: { ...path, id } } })),
    { success: "Zlecono synchronizację. Postęp w zakładce Synchronizacja.", invalidate: [["c", companyId], ["o", officeId]] },
  );
  return (
    <>
      <div className="toolbar"><button type="button" className="primary" onClick={() => setAdding(true)}>Dodaj połączenie</button></div>
      <Q q={q}>{(rows) => rows.length === 0 ? (
        <Empty title="Brak połączeń z KSeF.">Połączenie do odczytu pobiera faktury (synchronizacja przyrostowa z pokryciem), do zapisu — wysyła wystawione faktury.</Empty>
      ) : (
        <DataTable<S["ConnectionDto"]> caption="Połączenia KSeF" rows={rows} rowKey={(r) => r.id} columns={[
          { key: "n", header: "Nazwa", cell: (r) => r.displayName },
          { key: "k", header: "Rodzaj", cell: (r) => (r.kind === "KSEF_READ" ? "Odczyt" : "Zapis") },
          { key: "e", header: "Środowisko", cell: (r) => <Badge kind="env" code={r.environment} /> },
          { key: "s", header: "Stan", cell: (r) => <><Badge kind="connection" code={r.status} />{r.statusReason ? <span className="muted"> {r.statusReason}</span> : null}</> },
          { key: "a", header: "Poświadczenie", cell: (r) => (r.authMethod ? <>{r.authMethod}{r.credentialFingerprint ? <span className="mono muted"> {r.credentialFingerprint.slice(0, 24)}</span> : null}{r.expiresAt ? ` · do ${date(r.expiresAt)}` : ""}</> : "—") },
          { key: "l", header: "Ostatni sukces", cell: (r) => (r.lastSuccessAt ? ago(r.lastSuccessAt) : "—") },
          { key: "err", header: "Ostatni błąd", cell: (r) => r.lastErrorCode ?? "—" },
          { key: "x", header: "Akcje", cell: (r) => (
            <span className="buttons">
              {r.kind === "KSEF_READ" && r.status === "ACTIVE" && <button type="button" disabled={sync.isPending} onClick={() => sync.mutate(r.id)}>Synchronizuj</button>}
              {r.environment !== "DEMO" && ["PENDING", "ACTIVE", "EXPIRED"].includes(r.status) && <button type="button" onClick={() => setCred(r)}>Poświadczenie…</button>}
              {r.status !== "REVOKED" && <button type="button" className="danger" onClick={() => setRevoke(r)}>Odwołaj…</button>}
            </span>
          ) },
        ]} />
      )}</Q>
      {adding && <AddConnection onClose={() => setAdding(false)} />}
      {cred && <CredentialDialog c={cred} onClose={() => setCred(null)} />}
      {revoke && <RevokeDialog c={revoke} onClose={() => setRevoke(null)} />}
    </>
  );
}

function AddConnection({ onClose }: { onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const { company } = useCompany();
  const demo = company?.isDemo ?? false;
  const [kind, setKind] = useState("KSEF_READ");
  const [env, setEnv] = useState(demo ? "DEMO" : "TEST");
  const [name, setName] = useState("");
  const [from, setFrom] = useState("");
  const run = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/connections", { params: { path: { officeId, companyId } }, body: { kind, environment: env, displayName: name.trim() || `${kind === "KSEF_READ" ? "Odczyt" : "Zapis"} ${env}`, syncFrom: kind === "KSEF_READ" && from ? from : null } })),
    { success: env === "DEMO" ? "Połączenie DEMO aktywne." : "Połączenie utworzone — wgraj poświadczenie.", invalidate: [["c", companyId], ["o", officeId]], onSuccess: onClose },
  );
  return (
    <Dialog open title="Nowe połączenie KSeF" onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="submit" form="conn-form" className="primary" disabled={run.isPending}>Utwórz</button>
    </>}>
      <form id="conn-form" className="stack" onSubmit={(e) => { e.preventDefault(); run.mutate(undefined); }}>
        <Field label="Rodzaj">{(id) => <select id={id} value={kind} onChange={(e) => setKind(e.target.value)}><option value="KSEF_READ">Odczyt (pobieranie faktur)</option><option value="KSEF_WRITE">Zapis (wysyłka faktur)</option></select>}</Field>
        <Field label="Środowisko">{(id) => (
          <select id={id} value={env} onChange={(e) => setEnv(e.target.value)}>
            {demo ? <option value="DEMO">DEMO — symulator (dane syntetyczne)</option> : <><option value="TEST">KSeF TEST</option><option value="PROD">KSeF produkcja</option></>}
          </select>)}
        </Field>
        {!demo && <Notice tone="warn">Połączenia TEST/PROD wymagają prawdziwego poświadczenia KSeF. W tym środowisku deweloperskim poświadczeń nie ma — połączenie pozostanie w stanie „oczekuje”.</Notice>}
        <Field label="Nazwa">{(id) => <input id={id} maxLength={200} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
        {kind === "KSEF_READ" && <Field label="Synchronizuj od (opcjonalnie)" hint="Pierwsza synchronizacja zaczyna od tej daty.">{(id, d) => <input id={id} aria-describedby={d} type="date" value={from} onChange={(e) => setFrom(e.target.value)} />}</Field>}
        {run.error && <ErrorBox error={run.error} />}
      </form>
    </Dialog>
  );
}

function CredentialDialog({ c, onClose }: { c: S["ConnectionDto"]; onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const [type, setType] = useState("KSEF_TOKEN");
  const [token, setToken] = useState("");
  const [file, setFile] = useState<File | null>(null);
  const [password, setPassword] = useState("");
  const run = useAction(
    async () => {
      const secretBase64 = type === "KSEF_TOKEN" ? textToBase64(token.trim()) : await fileToBase64(file!);
      return call(() => api.POST("/api/o/{officeId}/c/{companyId}/connections/{id}/credential", { params: { path: { officeId, companyId, id: c.id } }, body: { type, secretBase64, password: type === "CERTIFICATE_PKCS12" ? password : null } }));
    },
    { success: "Poświadczenie zapisane w bramce (zaszyfrowane, poza bazą aplikacji).", invalidate: [["c", companyId]], onSuccess: () => { setToken(""); setPassword(""); setFile(null); onClose(); } },
  );
  const ready = type === "KSEF_TOKEN" ? token.trim().length >= 16 : !!file;
  return (
    <Dialog open title={`Poświadczenie: ${c.displayName}`} onClose={() => { setToken(""); setPassword(""); onClose(); }} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="submit" form="cred-form" className="primary" disabled={run.isPending || !ready}>Zapisz w bramce</button>
    </>}>
      <form id="cred-form" className="stack" autoComplete="off" onSubmit={(e) => { e.preventDefault(); run.mutate(undefined); }}>
        <Notice>Poświadczenie trafia bezpośrednio do bramki KSeF ({c.kind === "KSEF_READ" ? "odczytu" : "zapisu"}), która je szyfruje. Aplikacja przechowuje tylko odcisk (fingerprint) i datę ważności.</Notice>
        <Field label="Typ">{(id) => <select id={id} value={type} onChange={(e) => setType(e.target.value)}><option value="KSEF_TOKEN">Token KSeF</option><option value="CERTIFICATE_PKCS12">Certyfikat (PKCS#12 / .p12 / .pfx)</option></select>}</Field>
        {type === "KSEF_TOKEN" ? (
          <Field label="Token">{(id) => <input id={id} type="password" autoComplete="off" spellCheck={false} value={token} onChange={(e) => setToken(e.target.value)} />}</Field>
        ) : (
          <>
            <Field label="Plik certyfikatu">{(id) => <input id={id} type="file" accept=".p12,.pfx,application/x-pkcs12" onChange={(e) => setFile(e.target.files?.[0] ?? null)} />}</Field>
            <Field label="Hasło do pliku">{(id) => <input id={id} type="password" autoComplete="off" value={password} onChange={(e) => setPassword(e.target.value)} />}</Field>
          </>
        )}
        {run.error && <ErrorBox error={run.error} />}
      </form>
    </Dialog>
  );
}

function RevokeDialog({ c, onClose }: { c: S["ConnectionDto"]; onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const [reason, setReason] = useState("");
  const run = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/connections/{id}/revoke", { params: { path: { officeId, companyId, id: c.id } }, body: { reason: reason.trim() } })),
    { success: "Połączenie odwołane: zapisane poświadczenie usunięto, zadania w kolejce anulowano.", invalidate: [["c", companyId], ["o", officeId]], onSuccess: onClose },
  );
  return (
    <Dialog open title={`Odwołaj: ${c.displayName}`} onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="button" className="danger" disabled={run.isPending || !reason.trim()} onClick={() => run.mutate(undefined)}>Odwołaj połączenie</button>
    </>}>
      <p>Odwołanie jest natychmiastowe i nieodwracalne: zaszyfrowane poświadczenie zostaje usunięte, zadania w kolejce anulowane, a zadania w toku odrzucone przez bramkę (zmiana epoki połączenia). Aby wznowić, utwórz nowe połączenie.</p>
      <Field label="Powód">{(id) => <input id={id} required maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} />}</Field>
      {run.error && <ErrorBox error={run.error} />}
    </Dialog>
  );
}

function SyncStatus() {
  const { officeId, companyId } = useCompanyScope();
  const q = useQuery({ queryKey: ["c", companyId, "sync-status"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/sync-status", { params: { path: { officeId, companyId } } })),
    refetchInterval: (qq) => (qq.state.data?.runs.some((r) => ["REQUESTED", "PROCESSING", "DOWNLOADED"].includes(r.status)) ? 3000 : false) });
  const subj: Record<string, string> = { Subject1: "Sprzedaż (podmiot 1)", Subject2: "Zakup (podmiot 2)", Subject3: "Podmiot 3", SubjectAuthorized: "Podmiot upoważniony" };
  return (
    <Q q={q}>{(d) => (
      <>
        <Notice>„Kompletne do” to granica, do której wszystkie paczki zostały pobrane i zapisane. Dane po tej dacie mogą być niepełne — uzgodnienia to uwzględniają.</Notice>
        <Section title="Kursory synchronizacji">
          {d.cursors.length === 0 ? <p className="muted">Brak — uruchom synchronizację połączenia do odczytu.</p> : (
            <DataTable<S["SyncCursorDto"]> caption="Kursory" rows={d.cursors} rowKey={(r) => r.connectionId + r.subjectType} columns={[
              { key: "s", header: "Zakres", cell: (r) => subj[r.subjectType] ?? r.subjectType },
              { key: "c", header: "Kompletne do", cell: (r) => (r.completeUpTo ? dateTime(r.completeUpTo) : <Tag tone="warn">brak</Tag>) },
              { key: "h", header: "Ostatni HWM", cell: (r) => dateTime(r.lastHwm) },
              { key: "p", header: "Punkt kontynuacji", cell: (r) => dateTime(r.continuationPoint) },
              { key: "l", header: "Ostatni przebieg", cell: (r) => (r.lastRunAt ? ago(r.lastRunAt) : "—") },
              { key: "n", header: "Najwcześniej kolejny", cell: (r) => dateTime(r.nextAllowedAt) },
            ]} />
          )}
        </Section>
        <Section title="Eksporty KSeF (ostatnie)">
          {d.runs.length === 0 ? <p className="muted">Brak przebiegów.</p> : (
            <DataTable<S["ExportRunDto"]> caption="Przebiegi eksportu" rows={d.runs} rowKey={(r) => r.id} columns={[
              { key: "c", header: "Zlecono", cell: (r) => dateTime(r.createdAt) },
              { key: "s", header: "Zakres", cell: (r) => subj[r.subjectType] ?? r.subjectType },
              { key: "w", header: "Od", cell: (r) => dateTime(r.windowFrom) },
              { key: "st", header: "Stan", cell: (r) => <Badge kind="exportRun" code={r.status} /> },
              { key: "n", header: "Faktury", className: "num", cell: (r) => (r.invoiceCount === null ? "—" : integer(r.invoiceCount)) },
              { key: "t", header: "Obcięty", cell: (r) => (r.isTruncated === null ? "—" : r.isTruncated ? <Tag tone="info">tak — kolejna paczka</Tag> : "nie") },
              { key: "e", header: "Błąd", cell: (r) => r.errorCode ?? "—" },
            ]} />
          )}
        </Section>
      </>
    )}</Q>
  );
}

const kindHelp: Record<string, string> = {
  MANUAL_XML: "Pojedynczy plik XML faktury FA lub archiwum ZIP z plikami XML (bezpiecznie rozpakowywane, z limitami).",
  ERP_NEUTRAL: "CSV w formacie invoiceos.erp-neutral/1 (średnik, UTF-8) oraz manifest JSON z okresem, kompletnością, liczbą rekordów i mapowaniem kolumn. Wymagane kolumny: externalId, invoiceNumber, currency, grossTotal, issueDate.",
  BANK_CAMT053: "Wyciąg ISO 20022 camt.053 (wpisy zaksięgowane). Inicjowanie płatności nie jest obsługiwane.",
  BANK_CSV: "CSV invoiceos.bank-neutral/1: externalRef;bookingDate;amount;currency;counterpartyName;remittance.",
  POSTING_CONFIRMATION: "CSV z ERP: proposal_id;proposal_hash;result (POSTED/REJECTED)[;erp_reference]. Tylko ta informacja zmienia status na „zaksięgowano”.",
  ORDERS_CSV: "Zamówienia → szkice faktur (zob. Fakturowanie → Zamówienia CSV).",
};

function Imports() {
  const { officeId, companyId } = useCompanyScope();
  const [kind, setKind] = useState("MANUAL_XML");
  const [file, setFile] = useState<File | null>(null);
  const [manifest, setManifest] = useState<File | null>(null);
  const [formKey, setFormKey] = useState(0);
  const q = useQuery({ queryKey: ["c", companyId, "imports"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/imports", { params: { path: { officeId, companyId } } })),
    refetchInterval: (qq) => (qq.state.data?.some((i) => i.status === "QUEUED" || i.status === "RUNNING") ? 3000 : false) });
  const send = useAction(
    () => { const f = new FormData(); f.append("kind", kind); f.append("file", file!); if (manifest) f.append("manifest", manifest); return upload<S["IdResponse"]>(`/api/o/${officeId}/c/${companyId}/imports`, f); },
    { success: "Plik przyjęty i zaszyfrowany. Przetwarzanie w tle — wynik pojawi się na liście.", invalidate: [["c", companyId], ["o", officeId]], onSuccess: () => { setFile(null); setManifest(null); setFormKey((k) => k + 1); } },
  );
  const accept = kind === "MANUAL_XML" ? ".xml,.zip,application/xml,application/zip" : kind === "BANK_CAMT053" ? ".xml,application/xml" : ".csv,text/csv";
  return (
    <>
      <Section title="Nowy import">
        <form key={formKey} className="stack" onSubmit={(e) => { e.preventDefault(); if (file) send.mutate(undefined); }}>
          <div className="filters">
            <Field label="Rodzaj">{(id) => <select id={id} value={kind} onChange={(e) => setKind(e.target.value)}>{Object.entries(importKinds).map(([k, t]) => <option key={k} value={k}>{t}</option>)}</select>}</Field>
            <Field label="Plik" hint="Maks. 200 MB.">{(id, d) => <input id={id} aria-describedby={d} type="file" accept={accept} onChange={(e) => setFile(e.target.files?.[0] ?? null)} />}</Field>
            {kind === "ERP_NEUTRAL" && <Field label="Manifest (JSON)">{(id) => <input id={id} type="file" accept=".json,application/json" onChange={(e) => setManifest(e.target.files?.[0] ?? null)} />}</Field>}
            <div className="field"><button type="submit" className="primary" disabled={!file || (kind === "ERP_NEUTRAL" && !manifest) || send.isPending}>Importuj</button></div>
          </div>
          <p className="muted">{kindHelp[kind]}</p>
          {kind === "ERP_NEUTRAL" && <p className="muted">Formaty producentów ERP (np. natywne eksporty) nie są obsługiwane bez licencjonowanej specyfikacji — użyj formatu neutralnego.</p>}
          {send.error && <ErrorBox error={send.error} />}
        </form>
      </Section>
      <Section title="Historia importów"><Q q={q}>{(rows) => <ImportTable rows={rows} />}</Q></Section>
    </>
  );
}

function Snapshots() {
  const { officeId, companyId } = useCompanyScope();
  const [source, setSource] = useState("");
  const q = useQuery({ queryKey: ["c", companyId, "snapshots", source], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/snapshots", { params: { path: { officeId, companyId }, query: { source: source || undefined } } })) });
  return (
    <>
      <div className="filters"><Field label="Źródło">{(id) => (
        <select id={id} value={source} onChange={(e) => setSource(e.target.value)}><option value="">Wszystkie</option>{["KSEF", "MANUAL_XML", "ERP", "BANK", "BILLING"].map((s) => <option key={s} value={s}>{sourceLabels[s]}</option>)}</select>)}
      </Field></div>
      <Q q={q}>{(rows) => rows.length === 0 ? <p className="muted">Brak zrzutów.</p> : (
        <DataTable<S["SnapshotDto"]> caption="Zrzuty źródeł danych" rows={rows} rowKey={(r) => r.id} columns={[
          { key: "c", header: "Utworzono", cell: (r) => dateTime(r.createdAt) },
          { key: "s", header: "Źródło", cell: (r) => `${sourceLabels[r.source] ?? r.source}${r.sourceSystem ? ` · ${r.sourceSystem}` : ""}` },
          { key: "p", header: "Okres", cell: (r) => (r.periodFrom ? `${date(r.periodFrom)} – ${date(r.periodTo)}` : "—") },
          { key: "d", header: "Zakres", cell: (r) => [...r.directions, ...r.postingStates].join(", ") || "—" },
          { key: "v", header: "Pokrycie", cell: (r) => <><Badge kind="coverage" code={r.coverageStatus} />{r.coverageReason ? <span className="muted"> {r.coverageReason}</span> : null}</> },
          { key: "n", header: "Rekordy (zadeklarowane)", className: "num", cell: (r) => `${r.recordCount ?? "?"}${r.declaredCount !== null ? ` (${r.declaredCount})` : ""}` },
        ]} />
      )}</Q>
      <KeyValue items={[["Zasada", "Brak dokumentu w niepełnym zrzucie nie jest traktowany jako potwierdzony brak."], ["Status pokrycia", label("coverage", "COMPLETE")[0] + " wymaga zgodnej liczby rekordów i deklaracji kompletności."]]} />
    </>
  );
}
