import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, DataTable, Dialog, Empty, ErrorBox, Field, Hash, KeyValue, Notice, Page, Q, Section, TabPanel, Tabs, Tag } from "../components/ui";
import { useCapabilities, useCompany, useCompanyScope, useMe } from "../app/data";
import { approvalSubject } from "./Today";
import { date, dateTime, integer, money, monthBounds, monthIso, parseDecimal } from "../lib/format";

type Tab = "rules" | "approvals" | "policy" | "ai";

export default function AutomationsPage() {
  const [tab, setTab] = useState<Tab>("rules");
  return (
    <Page title="Automatyzacje" description="Reguły dekretacji są typowane i ograniczone. Każda zmiana wymaga symulacji na danych historycznych i zatwierdzenia przez drugą osobę; tryb cienia pozwala sprawdzić reguły bez skutków.">
      <Tabs label="Obszar automatyzacji" value={tab} onChange={setTab} tabs={[["rules", "Zestawy reguł"], ["approvals", "Wnioski"], ["policy", "Polityki"], ["ai", "Sugestie AI"]]} />
      <TabPanel id={tab}>{tab === "rules" ? <RuleSets /> : tab === "approvals" ? <Approvals /> : tab === "policy" ? <Policies /> : <Ai />}</TabPanel>
    </Page>
  );
}

// ------------------------------------------------------------------------------------------------ rule sets

const fields: [string, string, string[]][] = [
  ["direction", "Kierunek", ["eq", "in"]], ["counterpartyNip", "NIP kontrahenta", ["eq", "in"]], ["documentType", "Rodzaj dokumentu", ["eq", "in"]],
  ["currency", "Waluta", ["eq", "in"]], ["gross", "Kwota brutto", ["gte", "lte", "between"]], ["net", "Kwota netto", ["gte", "lte", "between"]],
  ["lineDescription", "Opis pozycji", ["contains", "startsWith"]],
];
const opText: Record<string, string> = { eq: "równe", in: "jedno z", gte: "≥", lte: "≤", between: "pomiędzy", contains: "zawiera", startsWith: "zaczyna się od" };
const blankRule = (n: number): S["RuleDefinition"] => ({ key: `regula-${n}`, name: "", priority: 100, lowRisk: false, conditions: [{ field: "direction", op: "eq", values: ["incoming"] }],
  posting: [{ account: "", side: "Dr", amount: "net" }, { account: "", side: "Dr", amount: "vat" }, { account: "", side: "Cr", amount: "gross" }] });

function RuleSets() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const q = useQuery({ queryKey: ["c", companyId, "rule-sets"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/rule-sets", { params: { path } })) });
  const [open, setOpen] = useState<string | "new" | null>(null);
  return (
    <>
      <div className="toolbar"><button type="button" className="primary" onClick={() => setOpen("new")}>Nowa wersja reguł</button></div>
      <Q q={q}>{(rows) => rows.length === 0 ? (
        <Empty title="Brak reguł.">Najpierw zatwierdź plan kont (Księgowość → Plan kont). Reguły mogą odwoływać się wyłącznie do jego aktywnych kont.</Empty>
      ) : (
        <DataTable<S["RuleSetDto"]> caption="Wersje zestawu reguł" rows={rows} rowKey={(r) => r.id} onOpen={(r) => setOpen(r.id)} columns={[
          { key: "v", header: "Wersja", cell: (r) => `v${r.version}` },
          { key: "s", header: "Status", cell: (r) => <Badge kind="ruleSet" code={r.status} /> },
          { key: "n", header: "Reguły", className: "num", cell: (r) => integer(r.ruleCount) },
          { key: "sim", header: "Symulacja", cell: (r) => (r.simulationId ? <Tag tone="ok">wykonana</Tag> : <Tag tone="neutral">brak</Tag>) },
          { key: "e", header: "Obowiązuje od", cell: (r) => date(r.effectiveFrom) },
          { key: "h", header: "Skrót", cell: (r) => <Hash value={r.contentHash} /> },
          { key: "c", header: "Utworzono", cell: (r) => dateTime(r.createdAt) },
          { key: "o", header: "", cell: (r) => <button type="button" onClick={() => setOpen(r.id)}>Otwórz</button> },
        ]} />
      )}</Q>
      {open && <RuleSetDialog id={open === "new" ? null : open} onClose={() => setOpen(null)} />}
    </>
  );
}

function RuleSetDialog({ id, onClose }: { id: string | null; onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const q = useQuery({ queryKey: ["c", companyId, "rule-set", id], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/rule-sets/{id}", { params: { path: { ...path, id: id! } } })), enabled: !!id });
  if (!id) return <RuleSetEditor detail={null} onClose={onClose} />;
  return <Dialog open title="Zestaw reguł" onClose={onClose}><Q q={q}>{(d) => <RuleSetEditor detail={d} onClose={onClose} embedded />}</Q></Dialog>;
}

function RuleSetEditor({ detail, onClose, embedded }: { detail: S["RuleSetDetail"] | null; onClose: () => void; embedded?: boolean }) {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const draft = !detail || detail.ruleSet.status === "DRAFT";
  const [rules, setRules] = useState<S["RuleDefinition"][]>(() => detail?.rules ?? [blankRule(1)]);
  const [notes, setNotes] = useState(detail?.ruleSet.notes ?? "");
  const [dirty, setDirty] = useState(!detail);
  const inval = [["c", companyId], ["o", officeId]];
  const update = (fn: (r: S["RuleDefinition"][]) => S["RuleDefinition"][]) => { setRules(fn); setDirty(true); };
  const save = useAction<void, unknown>(
    () => (detail
      ? call(() => api.PUT("/api/o/{officeId}/c/{companyId}/rule-sets/{id}", { params: { path: { ...path, id: detail.ruleSet.id } }, body: { rules, notes: notes.trim() || null } }))
      : call(() => api.POST("/api/o/{officeId}/c/{companyId}/rule-sets", { params: { path }, body: { rules, notes: notes.trim() || null } }))),
    { success: "Zapisano wersję roboczą. Uruchom symulację przed wysłaniem do zatwierdzenia.", invalidate: inval, onSuccess: () => { setDirty(false); if (!detail) onClose(); } },
  );
  const body = (
    <div className="stack">
      {detail && <KeyValue items={[["Status", <Badge key="s" kind="ruleSet" code={detail.ruleSet.status} />], ["Wersja", `v${detail.ruleSet.version}`], ["Skrót", <Hash key="h" value={detail.ruleSet.contentHash} />],
        ["Zatwierdzono", detail.ruleSet.approvedAt ? dateTime(detail.ruleSet.approvedAt) : "—"], ["Aktywowano", detail.ruleSet.activatedAt ? dateTime(detail.ruleSet.activatedAt) : "—"]]} />}
      {!draft && <Notice>Zatwierdzonych wersji nie można zmieniać — utwórz nową wersję.</Notice>}
      {rules.map((r, i) => (
        <fieldset key={i} className="rule" disabled={!draft}>
          <legend>Reguła {i + 1}: {r.name || r.key}</legend>
          <div className="grid four">
            <Field label="Klucz">{(fid) => <input id={fid} required maxLength={64} value={r.key} onChange={(e) => update((rs) => rs.map((x, j) => (j === i ? { ...x, key: e.target.value } : x)))} />}</Field>
            <Field label="Nazwa">{(fid) => <input id={fid} maxLength={200} value={r.name} onChange={(e) => update((rs) => rs.map((x, j) => (j === i ? { ...x, name: e.target.value } : x)))} />}</Field>
            <Field label="Priorytet" hint="Wyższy wygrywa; równe z różnym dekretem = konflikt.">{(fid, d) => <input id={fid} aria-describedby={d} type="number" min={0} max={10000} value={r.priority} onChange={(e) => update((rs) => rs.map((x, j) => (j === i ? { ...x, priority: Number(e.target.value) } : x)))} />}</Field>
            <div className="field checkbox"><label><input type="checkbox" checked={r.lowRisk} onChange={(e) => update((rs) => rs.map((x, j) => (j === i ? { ...x, lowRisk: e.target.checked } : x)))} /> Niskie ryzyko (może podlegać autozatwierdzaniu)</label></div>
          </div>
          <h4>Warunki (wszystkie muszą być spełnione)</h4>
          {r.conditions.map((c, k) => {
            const ops = fields.find(([f]) => f === c.field)?.[2] ?? [];
            const setC = (p: Partial<S["RuleCondition"]>) => update((rs) => rs.map((x, j) => (j === i ? { ...x, conditions: x.conditions.map((y, m) => (m === k ? { ...y, ...p } : y)) } : x)));
            return (
              <div key={k} className="row">
                <select aria-label={`Pole warunku ${k + 1}`} value={c.field} onChange={(e) => setC({ field: e.target.value, op: fields.find(([f]) => f === e.target.value)?.[2][0] ?? "eq" })}>{fields.map(([f, t]) => <option key={f} value={f}>{t}</option>)}</select>
                <select aria-label={`Operator warunku ${k + 1}`} value={c.op} onChange={(e) => setC({ op: e.target.value })}>{ops.map((o) => <option key={o} value={o}>{opText[o]}</option>)}</select>
                <input aria-label={`Wartości warunku ${k + 1}`} placeholder={c.field === "direction" ? "incoming lub outgoing" : "wartości oddzielone ;"} value={c.values.join("; ")}
                  onChange={(e) => setC({ values: e.target.value.split(";").map((v) => v.trim()).filter((v) => v !== "") })} />
                <button type="button" disabled={r.conditions.length === 1} aria-label={`Usuń warunek ${k + 1}`} onClick={() => update((rs) => rs.map((x, j) => (j === i ? { ...x, conditions: x.conditions.filter((_, m) => m !== k) } : x)))}>Usuń</button>
              </div>
            );
          })}
          <button type="button" onClick={() => update((rs) => rs.map((x, j) => (j === i ? { ...x, conditions: [...x.conditions, { field: "currency", op: "eq", values: ["PLN"] }] } : x)))}>Dodaj warunek</button>
          <h4>Dekret (Wn/Ma; musi się bilansować: brutto = netto + VAT)</h4>
          {r.posting.map((p, k) => {
            const setP = (v: Partial<S["PostingTemplateLine"]>) => update((rs) => rs.map((x, j) => (j === i ? { ...x, posting: x.posting.map((y, m) => (m === k ? { ...y, ...v } : y)) } : x)));
            return (
              <div key={k} className="row">
                <input aria-label={`Konto linii ${k + 1}`} className="mono" placeholder="konto" required value={p.account} onChange={(e) => setP({ account: e.target.value.trim() })} />
                <select aria-label={`Strona linii ${k + 1}`} value={p.side} onChange={(e) => setP({ side: e.target.value })}><option value="Dr">Wn</option><option value="Cr">Ma</option></select>
                <select aria-label={`Kwota linii ${k + 1}`} value={p.amount} onChange={(e) => setP({ amount: e.target.value })}><option value="net">netto</option><option value="vat">VAT</option><option value="gross">brutto</option></select>
                <button type="button" disabled={r.posting.length <= 2} aria-label={`Usuń linię ${k + 1}`} onClick={() => update((rs) => rs.map((x, j) => (j === i ? { ...x, posting: x.posting.filter((_, m) => m !== k) } : x)))}>Usuń</button>
              </div>
            );
          })}
          <div className="buttons">
            <button type="button" onClick={() => update((rs) => rs.map((x, j) => (j === i ? { ...x, posting: [...x.posting, { account: "", side: "Dr", amount: "net" }] } : x)))}>Dodaj linię dekretu</button>
            <button type="button" className="danger" disabled={rules.length === 1} onClick={() => update((rs) => rs.filter((_, j) => j !== i))}>Usuń regułę</button>
          </div>
        </fieldset>
      ))}
      {draft && <button type="button" onClick={() => update((rs) => [...rs, blankRule(rs.length + 1)])}>Dodaj regułę</button>}
      <Field label="Notatki do wersji">{(fid) => <textarea id={fid} rows={2} maxLength={2000} disabled={!draft} value={notes} onChange={(e) => { setNotes(e.target.value); setDirty(true); }} />}</Field>
      {save.error && <ErrorBox error={save.error} />}
      {draft && <div className="buttons"><button type="button" className="primary" disabled={save.isPending || !dirty} onClick={() => save.mutate(undefined)}>Zapisz wersję roboczą</button></div>}
      {detail && <RuleSetActions detail={detail} dirty={dirty} />}
    </div>
  );
  return embedded ? body : <Dialog open title="Nowa wersja reguł" onClose={onClose}>{body}</Dialog>;
}

function RuleSetActions({ detail, dirty }: { detail: S["RuleSetDetail"]; dirty: boolean }) {
  const { officeId, companyId } = useCompanyScope();
  const id = detail.ruleSet.id;
  const path = { officeId, companyId, id };
  const inval = [["c", companyId], ["o", officeId]];
  const [from, setFrom] = useState(() => monthBounds(monthIso(new Date(Date.now() - 31 * 864e5))).from);
  const [to, setTo] = useState(() => monthBounds(monthIso(new Date(Date.now() - 31 * 864e5))).to);
  const [mode, setMode] = useState("SHADOW");
  const [effective, setEffective] = useState("");
  const [reason, setReason] = useState("");
  const sims = useQuery({ queryKey: ["c", companyId, "simulations", id], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/rule-sets/{id}/simulations", { params: { path } })) });
  const simulate = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/rule-sets/{id}/simulate", { params: { path }, body: { periodFrom: from, periodTo: to } })),
    { success: (r) => `Symulacja: ${r.items} dokumentów, zmienionych wyników: ${r.changed}.`, invalidate: inval },
  );
  const submit = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/rule-sets/{id}/submit", { params: { path }, body: { mode, effectiveFrom: effective || null, reason: reason.trim() || null } })),
    { success: "Wysłano do zatwierdzenia przez drugą osobę.", invalidate: inval },
  );
  const rollback = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/rule-sets/{id}/rollback", { params: { path }, body: { reason: reason.trim() || null } })),
    { success: "Wysłano wniosek o przywrócenie tej wersji.", invalidate: inval },
  );
  const st = detail.ruleSet.status;
  return (
    <>
      {st === "DRAFT" && (
        <Section title="Symulacja na danych historycznych">
          <div className="filters">
            <Field label="Od">{(fid) => <input id={fid} type="date" value={from} onChange={(e) => setFrom(e.target.value)} />}</Field>
            <Field label="Do">{(fid) => <input id={fid} type="date" value={to} onChange={(e) => setTo(e.target.value)} />}</Field>
            <div className="field"><button type="button" disabled={simulate.isPending || dirty} onClick={() => simulate.mutate(undefined)}>Uruchom symulację</button></div>
          </div>
          {dirty && <p className="muted">Zapisz zmiany przed symulacją.</p>}
          {simulate.error && <ErrorBox error={simulate.error} />}
        </Section>
      )}
      <Q q={sims}>{(rows) => rows.length === 0 ? null : (
        <Section title="Wyniki symulacji">
          {rows.map((s) => <SimulationView key={s.id} s={s} />)}
        </Section>
      )}</Q>
      {st === "DRAFT" && (
        <Section title="Wyślij do zatwierdzenia">
          <div className="filters">
            <Field label="Tryb po zatwierdzeniu">{(fid) => <select id={fid} value={mode} onChange={(e) => setMode(e.target.value)}><option value="SHADOW">Cień — propozycje bez skutków</option><option value="ACTIVE">Aktywny</option></select>}</Field>
            <Field label="Obowiązuje od (opcjonalnie)">{(fid) => <input id={fid} type="date" value={effective} onChange={(e) => setEffective(e.target.value)} />}</Field>
            <Field label="Uzasadnienie">{(fid) => <input id={fid} maxLength={1000} value={reason} onChange={(e) => setReason(e.target.value)} />}</Field>
            <div className="field"><button type="button" className="primary" disabled={submit.isPending || dirty || !detail.ruleSet.simulationId} onClick={() => submit.mutate(undefined)}>Wyślij do zatwierdzenia</button></div>
          </div>
          {!detail.ruleSet.simulationId && <p className="muted">Wymagana jest co najmniej jedna symulacja.</p>}
          {submit.error && <ErrorBox error={submit.error} />}
        </Section>
      )}
      {st === "RETIRED" && detail.ruleSet.activatedAt && (
        <Section title="Przywróć tę wersję">
          <Field label="Uzasadnienie">{(fid) => <input id={fid} maxLength={1000} value={reason} onChange={(e) => setReason(e.target.value)} />}</Field>
          <button type="button" disabled={rollback.isPending} onClick={() => rollback.mutate(undefined)}>Wnioskuj o przywrócenie</button>
          {rollback.error && <ErrorBox error={rollback.error} />}
        </Section>
      )}
    </>
  );
}

function SimulationView({ s }: { s: S["SimulationDto"] }) {
  let r: Record<string, unknown> | null = null;
  try { r = JSON.parse(s.report) as Record<string, unknown>; } catch { /* raw */ }
  const n = (k: string) => (typeof r?.[k] === "number" ? integer(r[k] as number) : "—");
  return (
    <div className="card">
      <p><strong>{date(s.periodFrom)} – {date(s.periodTo)}</strong> · {dateTime(s.createdAt)} · skrót <Hash value={s.reportHash} /></p>
      <KeyValue items={[["Dokumenty", n("total")], ["Propozycje", n("proposals")], ["Brak reguły", n("abstentions")], ["Konflikty", n("conflicts")],
        ["Zmiana względem aktywnej wersji", n("changed")], ["Ocenione wg zatwierdzonych dekretów", n("goldEvaluated")], ["Zgodne", n("goldCorrect")], ["Niezgodne", n("goldIncorrect")]]} />
      <details><summary>Szczegóły (do 500 wierszy ze zmianą, konfliktem lub niezgodnością)</summary><pre className="code" tabIndex={0}>{r ? JSON.stringify(r.rows ?? r, null, 2) : s.report}</pre></details>
    </div>
  );
}

// ------------------------------------------------------------------------------------------------ approvals

function Approvals() {
  const { officeId, companyId } = useCompanyScope();
  const me = useMe();
  const [status, setStatus] = useState("PENDING");
  const q = useQuery({ queryKey: ["o", officeId, "approvals", companyId, status], queryFn: () => call(() => api.GET("/api/o/{officeId}/approvals", { params: { path: { officeId }, query: { companyId, status: status || undefined } } })) });
  const [open, setOpen] = useState<S["ApprovalDto"] | null>(null);
  return (
    <>
      <Notice>Zasada dwóch osób: wniosku nie może zatwierdzić jego autor. Decyzja jest powiązana ze skrótem treści, którą widzisz.</Notice>
      <div className="filters"><Field label="Status">{(id) => (
        <select id={id} value={status} onChange={(e) => setStatus(e.target.value)}><option value="PENDING">Oczekujące</option><option value="">Wszystkie</option><option value="APPROVED">Zatwierdzone</option><option value="REJECTED">Odrzucone</option><option value="STALE">Nieaktualne</option></select>)}
      </Field></div>
      <Q q={q}>{(rows) => rows.length === 0 ? <p className="muted">Brak wniosków.</p> : (
        <DataTable<S["ApprovalDto"]> caption="Wnioski o zatwierdzenie" rows={rows} rowKey={(r) => r.id} onOpen={setOpen} columns={[
          { key: "t", header: "Przedmiot", cell: (r) => approvalSubject(r.subjectType) },
          { key: "b", header: "Wnioskodawca", cell: (r) => <>{r.requestedByName ?? "—"}{r.requestedBy === me.data?.userId && <Tag tone="neutral">Ty</Tag>}</> },
          { key: "a", header: "Złożono", cell: (r) => dateTime(r.requestedAt) },
          { key: "s", header: "Status", cell: (r) => <Badge kind="approval" code={r.status} /> },
          { key: "o", header: "", cell: (r) => <button type="button" onClick={() => setOpen(r)}>Przejrzyj</button> },
        ]} />
      )}</Q>
      {open && <ApprovalDialog a={open} mine={open.requestedBy === me.data?.userId} onClose={() => setOpen(null)} />}
    </>
  );
}

function ApprovalDialog({ a, mine, onClose }: { a: S["ApprovalDto"]; mine: boolean; onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const [reason, setReason] = useState("");
  let payload: unknown = a.payload;
  try { payload = JSON.parse(a.payload); } catch { /* raw */ }
  const decide = useAction(
    (approve: boolean) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/approvals/{id}/decide", { params: { path: { officeId, companyId, id: a.id } }, body: { approve, subjectHash: a.subjectHash, reason: reason.trim() || null } })),
    { success: (_, ok) => (ok ? "Zatwierdzono." : "Odrzucono."), invalidate: [["c", companyId], ["o", officeId]], onSuccess: onClose },
  );
  const pending = a.status === "PENDING";
  return (
    <Dialog open title={`Wniosek: ${approvalSubject(a.subjectType)}`} onClose={onClose} footer={pending ? <>
      <button type="button" onClick={onClose}>Zamknij</button>
      <button type="button" className="danger" disabled={mine || decide.isPending} onClick={() => decide.mutate(false)}>Odrzuć</button>
      <button type="button" className="primary" disabled={mine || decide.isPending} onClick={() => decide.mutate(true)}>Zatwierdź</button>
    </> : undefined}>
      <KeyValue items={[["Firma", a.companyName], ["Wnioskodawca", a.requestedByName ?? "—"], ["Złożono", dateTime(a.requestedAt)], ["Skrót treści", <Hash key="h" value={a.subjectHash} />],
        ["Status", <Badge key="s" kind="approval" code={a.status} />], ["Uzasadnienie", a.reason ?? "—"]]} />
      <h3>Treść wniosku</h3>
      <pre className="code" tabIndex={0}>{typeof payload === "string" ? payload : JSON.stringify(payload, null, 2)}</pre>
      {pending && mine && <Notice tone="warn">To Twój wniosek — musi go rozpatrzyć inna osoba.</Notice>}
      {pending && !mine && <Field label="Komentarz do decyzji">{(id) => <input id={id} maxLength={1000} value={reason} onChange={(e) => setReason(e.target.value)} />}</Field>}
      {decide.error && <ErrorBox error={decide.error} />}
    </Dialog>
  );
}

// ------------------------------------------------------------------------------------------------ policies

function Policies() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const { company } = useCompany();
  const settings = useQuery({ queryKey: ["c", companyId, "settings"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/settings", { params: { path } })) });
  const [enabled, setEnabled] = useState<boolean | null>(null);
  const [cap, setCap] = useState("");
  const [reason, setReason] = useState("");
  const [prodReason, setProdReason] = useState("");
  const inval = [["c", companyId], ["o", officeId]];
  const capVal = cap === "" ? settings.data?.automationMaxGross ?? null : parseDecimal(cap);
  const policy = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/automation-policy", { params: { path }, body: { enabled: enabled ?? settings.data!.automationEnabled, maxGrossForAutoApproval: capVal!, reason: reason.trim() || null } })),
    { success: "Wniosek o zmianę polityki czeka na zatwierdzenie.", invalidate: inval },
  );
  const prod = useAction(
    (on: boolean) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/production-sends", { params: { path }, body: { enabled: on, reason: prodReason.trim() || null } })),
    { success: "Wniosek dotyczący wysyłki produkcyjnej czeka na zatwierdzenie.", invalidate: inval },
  );
  return (
    <Q q={settings}>{(s) => (
      <>
        <Section title="Autozatwierdzanie dekretacji">
          <p>Obecnie: {s.automationEnabled ? <Tag tone="info">włączone</Tag> : <Tag tone="neutral">wyłączone</Tag>} · limit brutto {money(s.automationMaxGross, s.defaultCurrency)}.
            Autozatwierdzane są tylko propozycje z reguł oznaczonych jako niskiego ryzyka, z aktywnego zestawu, poniżej limitu.</p>
          <div className="filters">
            <div className="field checkbox"><label><input type="checkbox" checked={enabled ?? s.automationEnabled} onChange={(e) => setEnabled(e.target.checked)} /> Włącz autozatwierdzanie</label></div>
            <Field label="Limit brutto" error={cap && capVal === null ? "Podaj kwotę" : null}>{(id) => <input id={id} inputMode="decimal" placeholder={String(s.automationMaxGross).replace(".", ",")} value={cap} onChange={(e) => setCap(e.target.value)} />}</Field>
            <Field label="Uzasadnienie">{(id) => <input id={id} maxLength={1000} value={reason} onChange={(e) => setReason(e.target.value)} />}</Field>
            <div className="field"><button type="button" disabled={policy.isPending || capVal === null} onClick={() => policy.mutate(undefined)}>Złóż wniosek</button></div>
          </div>
          {policy.error && <ErrorBox error={policy.error} />}
        </Section>
        <Section title="Wysyłka do produkcyjnego KSeF">
          <p>Obecnie: {s.productionSendsEnabled ? <Tag tone="warn">włączona</Tag> : <Tag tone="neutral">wyłączona (domyślnie)</Tag>} · środowisko zapisu: <Badge kind="env" code={s.ksefWriteEnvironment} /></p>
          {company?.isDemo ? <Notice>Firma demonstracyjna nigdy nie wysyła do produkcyjnego KSeF.</Notice> : (
            <>
              <Notice tone="warn">Włączenie wymaga zatwierdzenia przez drugą osobę z uprawnieniem do ustawień firmy oraz aktywnego połączenia KSeF PROD. Wdrożenie musi też zezwalać na środowisko PROD w bramce zapisu.</Notice>
              <div className="filters">
                <Field label="Uzasadnienie">{(id) => <input id={id} maxLength={1000} value={prodReason} onChange={(e) => setProdReason(e.target.value)} />}</Field>
                <div className="field"><button type="button" disabled={prod.isPending} onClick={() => prod.mutate(!s.productionSendsEnabled)}>{s.productionSendsEnabled ? "Wnioskuj o wyłączenie" : "Wnioskuj o włączenie"}</button></div>
              </div>
              {prod.error && <ErrorBox error={prod.error} />}
            </>
          )}
        </Section>
      </>
    )}</Q>
  );
}

// ------------------------------------------------------------------------------------------------ AI

function Ai() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const caps = useCapabilities();
  const ai = caps.data?.filter((c) => c.key.startsWith("ai.")) ?? [];
  const [status, setStatus] = useState("PENDING");
  const q = useQuery({ queryKey: ["c", companyId, "ai", status], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/ai/suggestions", { params: { path, query: { reviewStatus: status || undefined } } })) });
  const review = useAction(
    (v: { id: string; accept: boolean }) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/ai/suggestions/{id}/review", { params: { path: { ...path, id: v.id } }, body: { accept: v.accept } })),
    { success: (_, v) => (v.accept ? "Oznaczono jako przyjętą (to nie tworzy dekretu)." : "Odrzucono sugestię."), invalidate: [["c", companyId]] },
  );
  return (
    <>
      <Notice title="Sugestie AI są tylko podpowiedzią">
        AI jest domyślnie wyłączone. W trybie DEMO działa wyłącznie atrapa na danych syntetycznych. Sugestia nie zmienia dekretu ani podatku; każdą weryfikują niezależne reguły i człowiek.
        {ai.length > 0 && <ul>{ai.map((c) => <li key={c.key}>{c.key === "ai.private" ? "Prywatny model" : "Model DEMO"}: {c.available ? "dostępny" : "niedostępny"}{c.reason ? ` — ${c.reason}` : ""}</li>)}</ul>}
      </Notice>
      <div className="filters"><Field label="Status">{(id) => (
        <select id={id} value={status} onChange={(e) => setStatus(e.target.value)}><option value="PENDING">Do przeglądu</option><option value="ACCEPTED">Przyjęte</option><option value="REJECTED">Odrzucone</option><option value="">Wszystkie</option></select>)}
      </Field></div>
      <Q q={q}>{(rows) => rows.length === 0 ? <p className="muted">Brak sugestii. Zleć je z listy dokumentów (gdy AI jest włączone w ustawieniach firmy).</p> : (
        <DataTable<S["AiSuggestionDto"]> caption="Sugestie AI" rows={rows} rowKey={(r) => r.id} columns={[
          { key: "d", header: "Dokument", cell: (r) => r.invoiceNumber ?? r.documentId },
          { key: "m", header: "Model", cell: (r) => <>{r.modelId} {r.modelMode === "MOCK_DEMO" && <Tag tone="demo">DEMO</Tag>}</> },
          { key: "v", header: "Wynik walidacji", cell: (r) => (r.verdict === "Valid" ? <Tag tone="ok">zgodna z regułami</Tag> : r.verdict === "Abstained" ? <Tag tone="neutral">brak sugestii</Tag> : <Tag tone="bad">odrzucona przez walidację</Tag>) },
          { key: "a", header: "Konto / kategoria", cell: (r) => `${r.accountCode ?? "—"} / ${r.category ?? "—"}` },
          { key: "c", header: "Pewność", className: "num", cell: (r) => (r.confidence === null ? "—" : `${Math.round(r.confidence * 100)}%`) },
          { key: "r", header: "Powód", cell: (r) => r.reasonCode },
          { key: "s", header: "Status", cell: (r) => r.reviewStatus },
          { key: "x", header: "Decyzja", cell: (r) => (r.reviewStatus === "PENDING" ? <>
            <button type="button" disabled={review.isPending || r.verdict !== "Valid"} onClick={() => review.mutate({ id: r.id, accept: true })}>Przyjmij</button>{" "}
            <button type="button" disabled={review.isPending} onClick={() => review.mutate({ id: r.id, accept: false })}>Odrzuć</button>
          </> : null) },
        ]} />
      )}</Q>
    </>
  );
}
