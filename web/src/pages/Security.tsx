import { useState } from "react";
import { Link } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { DataTable, Dialog, ErrorBox, Field, KeyValue, Notice, Page, Q, Section, TabPanel, Tabs, Tag } from "../components/ui";
import { useCapabilities, useCompanies, useMe, useScope, useSession } from "../app/data";
import { dateTime } from "../lib/format";
import { Permissions, permissionLabels, roleCeiling, roleLabels, type PermissionName } from "../lib/labels";

type Tab = "members" | "invites" | "kill" | "trust";

export default function SecurityPage() {
  const [tab, setTab] = useState<Tab>("members");
  return (
    <Page title="Bezpieczeństwo" description="Dostęp do danych firmy wymaga jawnego nadania uprawnień w tej firmie. Rola biura wyznacza górny limit uprawnień.">
      <Tabs label="Obszar bezpieczeństwa" value={tab} onChange={setTab} tabs={[["members", "Zespół i uprawnienia"], ["invites", "Zaproszenia"], ["kill", "Wyłącznik awaryjny"], ["trust", "Centrum zaufania"]]} />
      <TabPanel id={tab}>{tab === "members" ? <Members /> : tab === "invites" ? <Invitations /> : tab === "kill" ? <KillSwitch /> : <Trust />}</TabPanel>
    </Page>
  );
}

const permNames = Object.keys(Permissions) as PermissionName[];

function Members() {
  const { officeId } = useScope();
  const me = useMe();
  const q = useQuery({ queryKey: ["o", officeId, "members"], queryFn: () => call(() => api.GET("/api/o/{officeId}/members", { params: { path: { officeId } } })) });
  const [edit, setEdit] = useState<S["MemberDto"] | null>(null);
  const [remove, setRemove] = useState<S["MemberDto"] | null>(null);
  return (
    <>
      <Q q={q}>{(rows) => (
        <DataTable<S["MemberDto"]> caption="Członkowie biura" rows={rows} rowKey={(r) => r.userId} onOpen={setEdit} columns={[
          { key: "n", header: "Osoba", cell: (r) => <>{r.displayName}{r.userId === me.data?.userId && <> <Tag tone="neutral">Ty</Tag></>}<br /><span className="muted small">{r.email}</span></> },
          { key: "r", header: "Rola", cell: (r) => roleLabels[r.role] ?? r.role },
          { key: "s", header: "Stan", cell: (r) => (r.status === "ACTIVE" ? <Tag tone="ok">aktywny</Tag> : <Tag tone="neutral">{r.status}</Tag>) },
          { key: "g", header: "Firmy", cell: (r) => (r.grants.length === 0 ? <span className="muted">brak dostępu do firm</span> : r.grants.map((g) => g.companyName).join(", ")) },
          { key: "a", header: "Akcje", cell: (r) => <span className="buttons">
            <button type="button" onClick={() => setEdit(r)}>Uprawnienia</button>
            {r.userId !== me.data?.userId && r.status === "ACTIVE" && <button type="button" className="danger" onClick={() => setRemove(r)}>Odbierz dostęp</button>}
          </span> },
        ]} />
      )}</Q>
      {edit && <GrantsDialog m={edit} onClose={() => setEdit(null)} />}
      {remove && <RemoveDialog m={remove} onClose={() => setRemove(null)} />}
    </>
  );
}

function GrantEditor({ role, value, onChange }: { role: string; value: number; onChange: (v: number) => void }) {
  const ceiling = roleCeiling[role] ?? 0;
  return (
    <fieldset className="perms">
      <legend className="sr-only">Uprawnienia</legend>
      {permNames.map((p) => {
        const bit = Permissions[p];
        const allowed = (ceiling & bit) !== 0;
        return (
          <label key={p} className={allowed ? undefined : "muted"}>
            <input type="checkbox" disabled={!allowed} checked={(value & bit) !== 0} onChange={(e) => onChange(e.target.checked ? value | bit : value & ~bit)} /> {permissionLabels[p]}
          </label>
        );
      })}
      {ceiling === 0 && <p className="muted">Ta rola nie daje dostępu do danych firm.</p>}
    </fieldset>
  );
}

function GrantsDialog({ m, onClose }: { m: S["MemberDto"]; onClose: () => void }) {
  const { officeId } = useScope();
  const companies = useCompanies(officeId);
  const [company, setCompany] = useState("");
  const current = m.grants.find((g) => g.companyId === company)?.permissions ?? 0;
  const [value, setValue] = useState<number | null>(null);
  const v = value ?? current;
  const save = useAction(
    () => call(() => api.PUT("/api/o/{officeId}/members/{userId}/grants", { params: { path: { officeId, userId: m.userId } }, body: { companyId: company, permissions: v } })),
    { success: v === 0 ? "Odebrano dostęp do firmy." : "Zapisano uprawnienia.", invalidate: [["o", officeId]], onSuccess: () => setValue(null) },
  );
  return (
    <Dialog open title={`Uprawnienia: ${m.displayName} (${roleLabels[m.role] ?? m.role})`} onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Zamknij</button>
      <button type="button" className="primary" disabled={!company || value === null || save.isPending} onClick={() => save.mutate(undefined)}>Zapisz dla firmy</button>
    </>}>
      <Field label="Firma">{(id) => (
        <select id={id} value={company} onChange={(e) => { setCompany(e.target.value); setValue(null); }}>
          <option value="">— wybierz —</option>
          {companies.data?.filter((c) => c.granted).map((c) => <option key={c.id} value={c.id}>{c.name}{m.grants.some((g) => g.companyId === c.id) ? " ✓" : ""}</option>)}
        </select>)}
      </Field>
      {company && <GrantEditor role={m.role} value={v} onChange={setValue} />}
      <p className="muted">Odznaczenie wszystkich pól odbiera dostęp do firmy. Zmiana działa natychmiast, także dla zadań w tle.</p>
      {save.error && <ErrorBox error={save.error} />}
    </Dialog>
  );
}

function RemoveDialog({ m, onClose }: { m: S["MemberDto"]; onClose: () => void }) {
  const { officeId } = useScope();
  const run = useAction(
    () => call(() => api.DELETE("/api/o/{officeId}/members/{userId}", { params: { path: { officeId, userId: m.userId } } })),
    { success: "Odebrano dostęp do biura.", invalidate: [["o", officeId]], onSuccess: onClose },
  );
  return (
    <Dialog open title="Odbierz dostęp" onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="button" className="danger" disabled={run.isPending} onClick={() => run.mutate(undefined)}>Odbierz dostęp</button>
    </>}>
      <p>{m.displayName} ({m.email}) utraci dostęp do biura i wszystkich firm. Historia działań pozostaje w dzienniku.</p>
      {run.error && <ErrorBox error={run.error} />}
    </Dialog>
  );
}

function Invitations() {
  const { officeId } = useScope();
  const companies = useCompanies(officeId);
  const q = useQuery({ queryKey: ["o", officeId, "invitations"], queryFn: () => call(() => api.GET("/api/o/{officeId}/invitations", { params: { path: { officeId } } })) });
  const [email, setEmail] = useState("");
  const [role, setRole] = useState("Accountant");
  const [grants, setGrants] = useState<Record<string, number>>({});
  const [created, setCreated] = useState<S["InvitationCreated"] | null>(null);
  const invite = useAction(
    () => call(() => api.POST("/api/o/{officeId}/invitations", { params: { path: { officeId } }, body: {
      email: email.trim(), role, grants: Object.entries(grants).filter(([, p]) => p !== 0).map(([companyId, permissions]) => ({ companyId, permissions })),
    } })),
    { success: "Utworzono zaproszenie.", invalidate: [["o", officeId]], onSuccess: (r) => { setCreated(r); setEmail(""); setGrants({}); } },
  );
  const revoke = useAction(
    (id: string) => call(() => api.DELETE("/api/o/{officeId}/invitations/{id}", { params: { path: { officeId, id } } })),
    { success: "Unieważniono zaproszenie.", invalidate: [["o", officeId]] },
  );
  const link = created ? `${window.location.origin}/invite#token=${encodeURIComponent(created.token)}` : "";
  return (
    <>
      <Section title="Zaproś osobę">
        <form className="stack" onSubmit={(e) => { e.preventDefault(); invite.mutate(undefined); }}>
          <div className="filters">
            <Field label="E-mail">{(id) => <input id={id} type="email" required value={email} onChange={(e) => setEmail(e.target.value)} />}</Field>
            <Field label="Rola">{(id) => <select id={id} value={role} onChange={(e) => { setRole(e.target.value); setGrants({}); }}>{Object.entries(roleLabels).map(([k, t]) => <option key={k} value={k}>{t}</option>)}</select>}</Field>
          </div>
          {(roleCeiling[role] ?? 0) !== 0 && (
            <details open>
              <summary>Dostęp do firm (domyślnie brak)</summary>
              {companies.data?.filter((c) => c.granted).map((c) => (
                <div key={c.id} className="card">
                  <strong>{c.name}</strong>
                  <GrantEditor role={role} value={grants[c.id] ?? 0} onChange={(v) => setGrants({ ...grants, [c.id]: v })} />
                </div>
              ))}
            </details>
          )}
          <div><button type="submit" className="primary" disabled={invite.isPending}>Utwórz zaproszenie</button></div>
          {invite.error && <ErrorBox error={invite.error} />}
        </form>
      </Section>
      {created && (
        <Notice tone="info" title="Link zaproszenia (pokazywany tylko raz)">
          <p><input aria-label="Link zaproszenia" readOnly value={link} onFocus={(e) => e.target.select()} className="mono wide" /></p>
          <p>Ważny do {dateTime(created.expiresAt)}. {created.deliveryNote}</p>
          <button type="button" onClick={() => setCreated(null)}>Ukryj</button>
        </Notice>
      )}
      <Section title="Zaproszenia">
        <Q q={q}>{(rows) => rows.length === 0 ? <p className="muted">Brak zaproszeń.</p> : (
          <DataTable<S["InvitationDto"]> caption="Zaproszenia" rows={rows} rowKey={(r) => r.id} columns={[
            { key: "e", header: "E-mail", cell: (r) => r.email },
            { key: "r", header: "Rola", cell: (r) => roleLabels[r.role] ?? r.role },
            { key: "s", header: "Stan", cell: (r) => (r.acceptedAt ? <Tag tone="ok">przyjęte</Tag> : r.revokedAt ? <Tag tone="neutral">unieważnione</Tag> : new Date(r.expiresAt) < new Date() ? <Tag tone="neutral">wygasło</Tag> : <Tag tone="info">oczekuje</Tag>) },
            { key: "x", header: "Wygasa", cell: (r) => dateTime(r.expiresAt) },
            { key: "a", header: "", cell: (r) => (!r.acceptedAt && !r.revokedAt ? <button type="button" disabled={revoke.isPending} onClick={() => revoke.mutate(r.id)}>Unieważnij</button> : null) },
          ]} />
        )}</Q>
      </Section>
    </>
  );
}

function KillSwitch() {
  const { officeId } = useScope();
  const me = useMe();
  const companies = useCompanies(officeId);
  const office = me.data?.offices.find((o) => o.id === officeId);
  const [reason, setReason] = useState("");
  const [target, setTarget] = useState("");
  const inval = [["o", officeId], ["me"]];
  const officeSwitch = useAction(
    (on: boolean) => call(() => api.POST("/api/o/{officeId}/kill-switch", { params: { path: { officeId } }, body: { on, reason: reason.trim() || null } })),
    { success: (_, on) => (on ? "Wstrzymano zapisy w całym biurze." : "Wznowiono zapisy."), invalidate: inval },
  );
  const companySwitch = useAction(
    (v: { id: string; on: boolean }) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/kill-switch", { params: { path: { officeId, companyId: v.id } }, body: { on: v.on, reason: reason.trim() || null } })),
    { success: (_, v) => (v.on ? "Wstrzymano zapisy firmy." : "Wznowiono zapisy firmy."), invalidate: inval },
  );
  const rotate = useAction(
    () => call(() => api.POST("/api/o/{officeId}/security/data-key/rotate", { params: { path: { officeId } } })),
    { success: (r) => `Nowy klucz danych jest aktywny. Klucze tylko do odczytu: ${r.decryptOnlyKeys}.` },
  );
  const company = companies.data?.find((c) => c.id === target);
  return (
    <>
      <Notice tone="warn">Wyłącznik natychmiast blokuje operacje zapisu (w tym wysyłki do KSeF i eksporty do ERP). Bramka zapisu sprawdza go ponownie przed każdą wysyłką, więc zatrzymuje też zadania już w kolejce. Odczyt i eksport danych do pobrania pozostają dostępne.</Notice>
      <Field label="Powód (zapisywany w dzienniku)">{(id) => <input id={id} maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} />}</Field>
      <Section title="Całe biuro">
        <p>Stan: {office?.killSwitch ? <Tag tone="bad">zapisy wstrzymane</Tag> : <Tag tone="ok">zapisy dozwolone</Tag>}</p>
        <button type="button" className={office?.killSwitch ? "primary" : "danger"} disabled={officeSwitch.isPending} onClick={() => officeSwitch.mutate(!office?.killSwitch)}>{office?.killSwitch ? "Wznów zapisy biura" : "Wstrzymaj zapisy biura"}</button>
        {officeSwitch.error && <ErrorBox error={officeSwitch.error} />}
      </Section>
      <Section title="Pojedyncza firma">
        <div className="filters">
          <Field label="Firma">{(id) => <select id={id} value={target} onChange={(e) => setTarget(e.target.value)}><option value="">— wybierz —</option>{companies.data?.filter((c) => c.granted).map((c) => <option key={c.id} value={c.id}>{c.name}{c.killSwitch ? " (wstrzymana)" : ""}</option>)}</select>}</Field>
          {company && <div className="field"><button type="button" className={company.killSwitch ? "primary" : "danger"} disabled={companySwitch.isPending} onClick={() => companySwitch.mutate({ id: company.id, on: !company.killSwitch })}>{company.killSwitch ? "Wznów zapisy firmy" : "Wstrzymaj zapisy firmy"}</button></div>}
        </div>
        {companySwitch.error && <ErrorBox error={companySwitch.error} />}
      </Section>
      <Section title="Klucz szyfrowania danych biura">
        <p>Rotacja tworzy nowy klucz dla nowych plików. Dotychczasowe pliki są w tle przeszyfrowywane nowym kluczem (każdy plik jest sprawdzany sumą kontrolną); do tego czasu stary klucz służy wyłącznie do odczytu. Operacja jest zapisywana w dzienniku.</p>
        <button type="button" disabled={rotate.isPending} onClick={() => { if (window.confirm("Utworzyć nowy klucz danych biura?")) rotate.mutate(); }}>Zrotuj klucz danych</button>
        {rotate.error && <ErrorBox error={rotate.error} />}
      </Section>
    </>
  );
}

function Trust() {
  const { officeId } = useScope();
  const session = useSession();
  const caps = useCapabilities();
  return (
    <>
      <Notice title="Stan tego wdrożenia">
        Produkt nie posiada certyfikacji bezpieczeństwa ani nie deklaruje zgodności podatkowej. Wydanie produkcyjne wymaga niezależnego przeglądu i osobnej zgody.
      </Notice>
      <Section title="Twoja sesja">
        <Q q={session}>{(s) => <KeyValue items={[["Tryb logowania", s.mode === "Oidc" ? "dostawca tożsamości (OIDC)" : s.mode === "Dev" ? "deweloperski (tylko lokalnie)" : s.mode], ["MFA", s.mfa ? <Tag key="m" tone="ok">potwierdzone</Tag> : <Tag key="m" tone="warn">niepotwierdzone przez dostawcę</Tag>]]} />}</Q>
      </Section>
      <Section title="Jak chronimy dane">
        <ul className="prose">
          <li><strong>Izolacja klientów:</strong> każde zapytanie działa w kontekście biura i firmy; baza egzekwuje izolację politykami RLS dla ról bez uprawnień właściciela.</li>
          <li><strong>Szyfrowanie:</strong> oryginalne pliki są szyfrowane kopertowo (AES-GCM, klucz danych na obiekt). Poświadczenia KSeF przechowują wyłącznie bramki — osobne dla odczytu i zapisu.</li>
          <li><strong>Nienaruszalność:</strong> oryginały dokumentów są niezmienne i opatrzone skrótem SHA-256; dziennik zdarzeń jest łańcuchem skrótów z weryfikacją.</li>
          <li><strong>Zapisy zewnętrzne:</strong> wysyłka do produkcyjnego KSeF jest domyślnie wyłączona i wymaga zatwierdzenia przez drugą osobę; dostępny jest wyłącznik awaryjny.</li>
          <li><strong>AI:</strong> domyślnie wyłączone; żadne surowe dokumenty nie są przesyłane do zewnętrznych modeli.</li>
          <li><strong>Płatności:</strong> obsługuje zewnętrzny dostawca (strona płatności dostawcy); aplikacja nie przechowuje numerów kart.</li>
          <li><strong>Telemetria:</strong> wyłącznie zagregowane liczniki użycia (bez treści dokumentów i danych osobowych).</li>
        </ul>
      </Section>
      <Section title="Twoje dane">
        <p>Eksport danych firmy (w tym pełny eksport przy rezygnacji) jest dostępny w sekcji <Link to={`/o/${officeId}/go/month-end`}>Zamknięcie miesiąca → Eksport danych</Link>. Dziennik zdarzeń można eksportować w sekcji <Link to={`/o/${officeId}/audit`}>Dziennik</Link>.</p>
      </Section>
      <Section title="Status funkcji">
        <Q q={caps}>{(c) => (
          <DataTable<S["CapabilityStatus"]> caption="Dostępność funkcji" rows={c} rowKey={(x) => x.key} columns={[
            { key: "k", header: "Funkcja", cell: (x) => <code>{x.key}</code> },
            { key: "m", header: "Tryb", cell: (x) => x.mode },
            { key: "a", header: "Dostępna", cell: (x) => (x.available ? <Tag tone="ok">tak</Tag> : <Tag tone="neutral">nie</Tag>) },
            { key: "r", header: "Uwagi", cell: (x) => x.reason ?? "—" },
          ]} />
        )}</Q>
      </Section>
    </>
  );
}
