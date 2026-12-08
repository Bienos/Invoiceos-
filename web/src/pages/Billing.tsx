import { useMemo, useState } from "react";
import { Link, useNavigate } from "react-router";
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { api, call, upload, type S } from "../api/client";
import { useAction } from "../components/action";
import { emptyLine, LinesEditor, toInput, type LineDraft } from "../components/LinesEditor";
import { Badge, DataTable, Dialog, Empty, ErrorBox, Field, Loading, LoadMore, Notice, Page, Q, Section, TabPanel, Tabs, Tag } from "../components/ui";
import { useCompanyScope } from "../app/data";
import { date, dateTime, money, parseDecimal, todayIso } from "../lib/format";
import { label, vatRates } from "../lib/labels";

type Tab = "invoices" | "customers" | "catalog" | "series" | "recurring" | "orders";

export default function BillingPage() {
  const { officeId, companyId } = useCompanyScope();
  const [tab, setTab] = useState<Tab>("invoices");
  return (
    <Page title="Fakturowanie" description="Wystawianie faktur FA(3): szkic → walidacja schematu → zatwierdzenie konkretnej wersji (skrót XML) → wysyłka przez bramkę KSeF."
      actions={<Link className="button primary" to={`/o/${officeId}/c/${companyId}/billing/new`}>Nowa faktura</Link>}>
      <Tabs label="Obszar fakturowania" value={tab} onChange={setTab} tabs={[["invoices", "Faktury"], ["customers", "Kontrahenci"], ["catalog", "Katalog"], ["series", "Serie numeracji"], ["recurring", "Cykliczne"], ["orders", "Zamówienia CSV"]]} />
      <TabPanel id={tab}>
        {tab === "invoices" && <Invoices />}
        {tab === "customers" && <Customers />}
        {tab === "catalog" && <Catalog />}
        {tab === "series" && <Series />}
        {tab === "recurring" && <Recurring />}
        {tab === "orders" && <Orders />}
      </TabPanel>
    </Page>
  );
}

function Invoices() {
  const { officeId, companyId } = useCompanyScope();
  const navigate = useNavigate();
  const [status, setStatus] = useState("");
  const [search, setSearch] = useState("");
  const [applied, setApplied] = useState("");
  const q = useInfiniteQuery({
    queryKey: ["c", companyId, "invoices", status, applied],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) => call(() => api.GET("/api/o/{officeId}/c/{companyId}/invoices", { params: { path: { officeId, companyId }, query: { status: status || undefined, search: applied || undefined, cursor: pageParam, size: 50 } } })),
    getNextPageParam: (p) => p.nextCursor ?? undefined,
    refetchInterval: (qq) => (qq.state.data?.pages.some((p) => p.items.some((i) => ["Queued", "Submitting", "Submitted", "SubmittedUnknown"].includes(i.status))) ? 4000 : false),
  });
  const rows = useMemo(() => q.data?.pages.flatMap((p) => p.items) ?? [], [q.data]);
  const base = `/o/${officeId}/c/${companyId}/billing`;
  return (
    <>
      <form className="filters" onSubmit={(e) => { e.preventDefault(); setApplied(search.trim()); }}>
        <Field label="Szukaj">{(id) => <input id={id} type="search" data-search value={search} onChange={(e) => setSearch(e.target.value)} placeholder="Numer, numer KSeF, kontrahent" />}</Field>
        <Field label="Status">{(id) => (
          <select id={id} value={status} onChange={(e) => setStatus(e.target.value)}>
            <option value="">Wszystkie</option>
            {["Draft", "Validated", "Approved", "Queued", "Submitting", "Submitted", "SubmittedUnknown", "Accepted", "Rejected", "Failed", "OfflineIssued", "Cancelled"].map((s) => <option key={s} value={s}>{label("invoice", s)[0]}</option>)}
          </select>)}
        </Field>
        <div className="field"><button type="submit">Szukaj</button></div>
      </form>
      {q.isPending ? <Loading /> : q.error ? <ErrorBox error={q.error} onRetry={() => void q.refetch()} /> : rows.length === 0 ? (
        <Empty title="Brak faktur." action={<Link to={`${base}/new`}>Wystaw pierwszą fakturę</Link>}>Najpierw dodaj kontrahenta i serię numeracji.</Empty>
      ) : (
        <>
          <DataTable caption="Faktury" rows={rows} rowKey={(r) => r.id} onOpen={(r) => navigate(`${base}/${r.id}`)} columns={[
            { key: "n", header: "Numer", cell: (r) => <Link to={`${base}/${r.id}`}>{r.number ?? "(szkic bez numeru)"}</Link> },
            { key: "k", header: "Rodzaj", cell: (r) => (r.kind === "Correction" ? <Tag tone="info">Korekta</Tag> : "VAT") },
            { key: "c", header: "Nabywca", cell: (r) => r.customerName ?? "brak" },
            { key: "d", header: "Data wyst.", cell: (r) => date(r.issueDate) },
            { key: "g", header: "Brutto", className: "num", cell: (r) => (r.grossTotal === null ? <span className="muted">po walidacji</span> : money(r.grossTotal, r.currency)) },
            { key: "s", header: "Status", cell: (r) => <Badge kind="invoice" code={r.status} /> },
            { key: "e", header: "Środowisko", cell: (r) => (r.ksefEnvironment ? <Badge kind="env" code={r.ksefEnvironment} /> : "—") },
            { key: "m", header: "Tryb", cell: (r) => (r.issuanceMode === "Online" ? "online" : <Tag tone="warn">{r.issuanceMode}{r.offlineDeadline ? ` · do ${date(r.offlineDeadline)}` : ""}</Tag>) },
            { key: "ks", header: "Numer KSeF", cell: (r) => (r.ksefNumber ? <span className="mono">{r.ksefNumber}</span> : "—") },
          ]} />
          <LoadMore hasMore={!!q.hasNextPage} loading={q.isFetchingNextPage} onMore={() => void q.fetchNextPage()} />
        </>
      )}
    </>
  );
}

const emptyCustomer: S["CustomerInput"] = { name: "", nip: null, countryCode: "PL", addressLine1: "", addressLine2: null, email: null, externalRef: null };

function Customers() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const [search, setSearch] = useState("");
  const q = useQuery({ queryKey: ["c", companyId, "customers", search], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/customers", { params: { path, query: { search: search.trim() || undefined } } })) });
  const [edit, setEdit] = useState<S["CustomerDto"] | "new" | null>(null);
  return (
    <>
      <div className="toolbar">
        <Field label="Szukaj kontrahenta">{(id) => <input id={id} type="search" value={search} onChange={(e) => setSearch(e.target.value)} />}</Field>
        <button type="button" className="primary" onClick={() => setEdit("new")}>Dodaj kontrahenta</button>
      </div>
      <Q q={q}>{(rows) => rows.length === 0 ? <Empty title="Brak kontrahentów." /> : (
        <DataTable<S["CustomerDto"]> caption="Kontrahenci" rows={rows} rowKey={(r) => r.id} onOpen={(r) => setEdit(r)} columns={[
          { key: "n", header: "Nazwa", cell: (r) => r.name },
          { key: "nip", header: "NIP", cell: (r) => (r.nip ? <span className="mono">{r.nip}</span> : "—") },
          { key: "a", header: "Adres", cell: (r) => `${r.countryCode} · ${r.addressLine1}${r.addressLine2 ? `, ${r.addressLine2}` : ""}` },
          { key: "r", header: "Ref. zewn.", cell: (r) => r.externalRef ?? "—" },
          { key: "s", header: "", cell: (r) => (r.active ? null : <Tag tone="neutral">nieaktywny</Tag>) },
          { key: "e", header: "Akcje", cell: (r) => <button type="button" onClick={() => setEdit(r)}>Edytuj</button> },
        ]} />
      )}</Q>
      {edit && <CustomerDialog value={edit === "new" ? null : edit} onClose={() => setEdit(null)} />}
    </>
  );
}

function CustomerDialog({ value, onClose }: { value: S["CustomerDto"] | null; onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const [c, setC] = useState<S["CustomerInput"]>(value ? { name: value.name, nip: value.nip, countryCode: value.countryCode, addressLine1: value.addressLine1, addressLine2: value.addressLine2, email: value.email, externalRef: value.externalRef } : emptyCustomer);
  const [active, setActive] = useState(value?.active ?? true);
  const n = (v: string) => (v.trim() === "" ? null : v.trim());
  const save = useAction<void, unknown>(
    () => (value
      ? call(() => api.PUT("/api/o/{officeId}/c/{companyId}/customers/{id}", { params: { path: { ...path, id: value.id } }, body: { customer: c, version: value.version, active } }))
      : call(() => api.POST("/api/o/{officeId}/c/{companyId}/customers", { params: { path }, body: c }))),
    { success: "Zapisano kontrahenta.", invalidate: [["c", companyId]], onSuccess: onClose },
  );
  return (
    <Dialog open title={value ? "Edytuj kontrahenta" : "Nowy kontrahent"} onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="submit" form="customer-form" className="primary" disabled={save.isPending}>Zapisz</button>
    </>}>
      <form id="customer-form" className="stack" onSubmit={(e) => { e.preventDefault(); save.mutate(undefined); }}>
        <Field label="Nazwa">{(id) => <input id={id} required maxLength={512} value={c.name} onChange={(e) => setC({ ...c, name: e.target.value })} />}</Field>
        <div className="grid two">
          <Field label="NIP" hint="Wymagany dla nabywcy krajowego.">{(id, d) => <input id={id} aria-describedby={d} inputMode="numeric" value={c.nip ?? ""} onChange={(e) => setC({ ...c, nip: n(e.target.value) })} />}</Field>
          <Field label="Kraj (ISO)">{(id) => <input id={id} required maxLength={2} pattern="[A-Za-z]{2}" value={c.countryCode} onChange={(e) => setC({ ...c, countryCode: e.target.value.toUpperCase() })} />}</Field>
        </div>
        <Field label="Adres — linia 1">{(id) => <input id={id} required maxLength={512} value={c.addressLine1} onChange={(e) => setC({ ...c, addressLine1: e.target.value })} />}</Field>
        <Field label="Adres — linia 2">{(id) => <input id={id} maxLength={512} value={c.addressLine2 ?? ""} onChange={(e) => setC({ ...c, addressLine2: n(e.target.value) })} />}</Field>
        <div className="grid two">
          <Field label="E-mail">{(id) => <input id={id} type="email" value={c.email ?? ""} onChange={(e) => setC({ ...c, email: n(e.target.value) })} />}</Field>
          <Field label="Ref. zewnętrzna" hint="Używana przy imporcie zamówień CSV.">{(id, d) => <input id={id} aria-describedby={d} maxLength={100} value={c.externalRef ?? ""} onChange={(e) => setC({ ...c, externalRef: n(e.target.value) })} />}</Field>
        </div>
        {value && <div className="field checkbox"><label><input type="checkbox" checked={active} onChange={(e) => setActive(e.target.checked)} /> Aktywny</label></div>}
        {save.error && <ErrorBox error={save.error} />}
      </form>
    </Dialog>
  );
}

function Catalog() {
  const { officeId, companyId } = useCompanyScope();
  const q = useQuery({ queryKey: ["c", companyId, "catalog"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/catalog", { params: { path: { officeId, companyId } } })) });
  const [edit, setEdit] = useState<S["CatalogItemDto"] | "new" | null>(null);
  return (
    <>
      <div className="toolbar"><button type="button" className="primary" onClick={() => setEdit("new")}>Dodaj pozycję katalogu</button></div>
      <Q q={q}>{(rows) => rows.length === 0 ? <Empty title="Katalog jest pusty.">Pozycje katalogu podpowiadają opis, jednostkę, cenę i stawkę w edytorze faktury.</Empty> : (
        <DataTable<S["CatalogItemDto"]> caption="Katalog" rows={rows} rowKey={(r) => r.id} onOpen={(r) => setEdit(r)} columns={[
          { key: "s", header: "SKU", cell: (r) => r.sku ?? "—" },
          { key: "n", header: "Nazwa", cell: (r) => r.name },
          { key: "u", header: "J.m.", cell: (r) => r.unit },
          { key: "p", header: "Cena netto", className: "num", cell: (r) => money(r.unitNetPrice, "PLN") },
          { key: "v", header: "VAT", cell: (r) => r.vatRateCode },
          { key: "a", header: "", cell: (r) => (r.active ? null : <Tag tone="neutral">nieaktywna</Tag>) },
          { key: "e", header: "Akcje", cell: (r) => <button type="button" onClick={() => setEdit(r)}>Edytuj</button> },
        ]} />
      )}</Q>
      {edit && <CatalogDialog value={edit === "new" ? null : edit} onClose={() => setEdit(null)} />}
    </>
  );
}

function CatalogDialog({ value, onClose }: { value: S["CatalogItemDto"] | null; onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const [sku, setSku] = useState(value?.sku ?? "");
  const [name, setName] = useState(value?.name ?? "");
  const [unit, setUnit] = useState(value?.unit ?? "szt.");
  const [price, setPrice] = useState(value ? String(value.unitNetPrice).replace(".", ",") : "");
  const [vat, setVat] = useState(value?.vatRateCode ?? "23");
  const [active, setActive] = useState(value?.active ?? true);
  const p = parseDecimal(price);
  const item = () => ({ sku: sku.trim() || null, name: name.trim(), unit: unit.trim(), unitNetPrice: p!, vatRateCode: vat });
  const save = useAction<void, unknown>(
    () => (value
      ? call(() => api.PUT("/api/o/{officeId}/c/{companyId}/catalog/{id}", { params: { path: { ...path, id: value.id } }, body: { item: item(), version: value.version, active } }))
      : call(() => api.POST("/api/o/{officeId}/c/{companyId}/catalog", { params: { path }, body: item() }))),
    { success: "Zapisano pozycję katalogu.", invalidate: [["c", companyId]], onSuccess: onClose },
  );
  return (
    <Dialog open title={value ? "Edytuj pozycję" : "Nowa pozycja katalogu"} onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="submit" form="catalog-form" className="primary" disabled={save.isPending || p === null}>Zapisz</button>
    </>}>
      <form id="catalog-form" className="stack" onSubmit={(e) => { e.preventDefault(); save.mutate(undefined); }}>
        <div className="grid two">
          <Field label="SKU">{(id) => <input id={id} maxLength={64} value={sku} onChange={(e) => setSku(e.target.value)} />}</Field>
          <Field label="Jednostka">{(id) => <input id={id} required maxLength={20} value={unit} onChange={(e) => setUnit(e.target.value)} />}</Field>
        </div>
        <Field label="Nazwa">{(id) => <input id={id} required maxLength={512} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
        <div className="grid two">
          <Field label="Cena netto (PLN)" error={price && p === null ? "Podaj kwotę, np. 100,00" : null}>{(id) => <input id={id} required inputMode="decimal" value={price} onChange={(e) => setPrice(e.target.value)} />}</Field>
          <Field label="Stawka VAT">{(id) => (
            <select id={id} value={vat} onChange={(e) => setVat(e.target.value)}>
              {vatRates.map((v) => <option key={v.code} value={v.code} disabled={!v.supported}>{v.label}{v.note ? ` — ${v.note}` : ""}</option>)}
            </select>)}
          </Field>
        </div>
        {value && <div className="field checkbox"><label><input type="checkbox" checked={active} onChange={(e) => setActive(e.target.checked)} /> Aktywna</label></div>}
        {save.error && <ErrorBox error={save.error} />}
      </form>
    </Dialog>
  );
}

function Series() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const q = useQuery({ queryKey: ["c", companyId, "series"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/series", { params: { path } })) });
  const [name, setName] = useState("");
  const [pattern, setPattern] = useState("FV/{YYYY}/{MM}/{SEQ:4}");
  const [reset, setReset] = useState("Monthly");
  const [kind, setKind] = useState("Vat");
  const create = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/series", { params: { path }, body: { name: name.trim(), pattern: pattern.trim(), resetPolicy: reset, kind } })),
    { success: "Dodano serię.", invalidate: [["c", companyId], ["o", officeId]], onSuccess: () => setName("") },
  );
  const toggle = useAction(
    (s: S["SeriesDto"]) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/series/{id}/active", { params: { path: { ...path, id: s.id } }, body: { active: !s.active } })),
    { success: "Zmieniono stan serii.", invalidate: [["c", companyId]] },
  );
  return (
    <>
      <Q q={q}>{(rows) => rows.length === 0 ? <p className="muted">Brak serii numeracji.</p> : (
        <DataTable<S["SeriesDto"]> caption="Serie numeracji" rows={rows} rowKey={(r) => r.id} columns={[
          { key: "n", header: "Nazwa", cell: (r) => r.name },
          { key: "p", header: "Wzorzec", cell: (r) => <span className="mono">{r.pattern}</span> },
          { key: "x", header: "Przykład", cell: (r) => <span className="mono">{r.preview ?? "—"}</span> },
          { key: "r", header: "Reset", cell: (r) => ({ Never: "nigdy", Yearly: "co rok", Monthly: "co miesiąc" })[r.resetPolicy] ?? r.resetPolicy },
          { key: "k", header: "Rodzaj", cell: (r) => (r.kind === "Correction" ? "korekty" : "VAT") },
          { key: "a", header: "Stan", cell: (r) => <button type="button" disabled={toggle.isPending} onClick={() => toggle.mutate(r)}>{r.active ? "Dezaktywuj" : "Aktywuj"}</button> },
        ]} />
      )}</Q>
      <Section title="Nowa seria">
        <form className="filters" onSubmit={(e) => { e.preventDefault(); create.mutate(undefined); }}>
          <Field label="Nazwa">{(id) => <input id={id} required maxLength={100} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
          <Field label="Wzorzec" hint="Tokeny: {YYYY} {YY} {MM} {SEQ} lub {SEQ:n}. Numer musi być unikalny w okresie resetu.">{(id, d) => <input id={id} aria-describedby={d} required maxLength={100} className="mono" value={pattern} onChange={(e) => setPattern(e.target.value)} />}</Field>
          <Field label="Reset numeracji">{(id) => <select id={id} value={reset} onChange={(e) => setReset(e.target.value)}><option value="Monthly">co miesiąc</option><option value="Yearly">co rok</option><option value="Never">nigdy</option></select>}</Field>
          <Field label="Rodzaj">{(id) => <select id={id} value={kind} onChange={(e) => setKind(e.target.value)}><option value="Vat">faktury VAT</option><option value="Correction">korekty</option></select>}</Field>
          <div className="field"><button type="submit" className="primary" disabled={create.isPending}>Dodaj serię</button></div>
        </form>
        {create.error && <ErrorBox error={create.error} />}
      </Section>
    </>
  );
}

function Recurring() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const q = useQuery({ queryKey: ["c", companyId, "recurring"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/recurring", { params: { path } })) });
  const [open, setOpen] = useState(false);
  const toggle = useAction(
    (r: S["RecurringDto"]) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/recurring/{id}/active", { params: { path: { ...path, id: r.id } }, body: { active: !r.active } })),
    { success: "Zmieniono stan harmonogramu.", invalidate: [["c", companyId]] },
  );
  return (
    <>
      <Notice>Harmonogram tworzy wyłącznie <strong>szkice</strong> (jeden na okres, z kluczem idempotencji). Każdy szkic wymaga walidacji i zatwierdzenia przed wysyłką.</Notice>
      <div className="toolbar"><button type="button" className="primary" onClick={() => setOpen(true)}>Nowy harmonogram</button></div>
      <Q q={q}>{(rows) => rows.length === 0 ? <p className="muted">Brak harmonogramów.</p> : (
        <DataTable<S["RecurringDto"]> caption="Faktury cykliczne" rows={rows} rowKey={(r) => r.id} columns={[
          { key: "n", header: "Nazwa", cell: (r) => r.name },
          { key: "c", header: "Nabywca", cell: (r) => r.customerName ?? "brak" },
          { key: "f", header: "Częstotliwość", cell: (r) => `${({ Monthly: "co miesiąc", Quarterly: "co kwartał", Yearly: "co rok" })[r.frequency] ?? r.frequency}, dzień ${r.dayOfMonth}` },
          { key: "p", header: "Okres", cell: (r) => `${date(r.startDate)} – ${r.endDate ? date(r.endDate) : "bez końca"}` },
          { key: "l", header: "Ostatni szkic", cell: (r) => date(r.lastOccurrence) },
          { key: "a", header: "Stan", cell: (r) => <button type="button" disabled={toggle.isPending} onClick={() => toggle.mutate(r)}>{r.active ? "Wstrzymaj" : "Wznów"}</button> },
        ]} />
      )}</Q>
      {open && <RecurringDialog onClose={() => setOpen(false)} />}
    </>
  );
}

function RecurringDialog({ onClose }: { onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const customers = useQuery({ queryKey: ["c", companyId, "customers", ""], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/customers", { params: { path, query: {} } })) });
  const series = useQuery({ queryKey: ["c", companyId, "series"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/series", { params: { path } })) });
  const catalog = useQuery({ queryKey: ["c", companyId, "catalog"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/catalog", { params: { path } })) });
  const [f, setF] = useState({ name: "", customerId: "", seriesId: "", frequency: "Monthly", dayOfMonth: "1", startDate: todayIso(), endDate: "", currency: "PLN", paymentDays: "14" });
  const [lines, setLines] = useState<LineDraft[]>([emptyLine()]);
  const input = toInput(lines);
  const save = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/recurring", { params: { path }, body: {
      name: f.name.trim(), customerId: f.customerId, seriesId: f.seriesId, frequency: f.frequency, dayOfMonth: Number(f.dayOfMonth), startDate: f.startDate,
      endDate: f.endDate || null, lines: input!, currency: f.currency, paymentDays: Number(f.paymentDays),
    } })),
    { success: "Utworzono harmonogram.", invalidate: [["c", companyId]], onSuccess: onClose },
  );
  return (
    <Dialog open title="Nowy harmonogram faktur" onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="submit" form="recurring-form" className="primary" disabled={save.isPending || !input}>Utwórz</button>
    </>}>
      <form id="recurring-form" className="stack" onSubmit={(e) => { e.preventDefault(); save.mutate(undefined); }}>
        <Field label="Nazwa">{(id) => <input id={id} required maxLength={200} value={f.name} onChange={(e) => setF({ ...f, name: e.target.value })} />}</Field>
        <div className="grid two">
          <Field label="Nabywca">{(id) => <select id={id} required value={f.customerId} onChange={(e) => setF({ ...f, customerId: e.target.value })}><option value="">— wybierz —</option>{customers.data?.filter((c) => c.active).map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}</select>}</Field>
          <Field label="Seria">{(id) => <select id={id} required value={f.seriesId} onChange={(e) => setF({ ...f, seriesId: e.target.value })}><option value="">— wybierz —</option>{series.data?.filter((s) => s.active && s.kind === "Vat").map((s) => <option key={s.id} value={s.id}>{s.name}</option>)}</select>}</Field>
          <Field label="Częstotliwość">{(id) => <select id={id} value={f.frequency} onChange={(e) => setF({ ...f, frequency: e.target.value })}><option value="Monthly">co miesiąc</option><option value="Quarterly">co kwartał</option><option value="Yearly">co rok</option></select>}</Field>
          <Field label="Dzień miesiąca">{(id) => <input id={id} type="number" min={1} max={28} required value={f.dayOfMonth} onChange={(e) => setF({ ...f, dayOfMonth: e.target.value })} />}</Field>
          <Field label="Od">{(id) => <input id={id} type="date" required value={f.startDate} onChange={(e) => setF({ ...f, startDate: e.target.value })} />}</Field>
          <Field label="Do (opcjonalnie)">{(id) => <input id={id} type="date" value={f.endDate} onChange={(e) => setF({ ...f, endDate: e.target.value })} />}</Field>
          <Field label="Waluta">{(id) => <input id={id} required maxLength={3} pattern="[A-Z]{3}" value={f.currency} onChange={(e) => setF({ ...f, currency: e.target.value.toUpperCase() })} />}</Field>
          <Field label="Termin płatności (dni)">{(id) => <input id={id} type="number" min={0} max={365} value={f.paymentDays} onChange={(e) => setF({ ...f, paymentDays: e.target.value })} />}</Field>
        </div>
        <LinesEditor lines={lines} onChange={setLines} catalog={catalog.data} />
        {save.error && <ErrorBox error={save.error} />}
      </form>
    </Dialog>
  );
}

function Orders() {
  const { officeId, companyId } = useCompanyScope();
  const [file, setFile] = useState<File | null>(null);
  const imports = useQuery({ queryKey: ["c", companyId, "imports"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/imports", { params: { path: { officeId, companyId } } })),
    refetchInterval: (q) => (q.state.data?.some((i) => i.status === "QUEUED" || i.status === "RUNNING") ? 3000 : false) });
  const send = useAction(
    () => { const f = new FormData(); f.append("kind", "ORDERS_CSV"); f.append("file", file!); return upload<S["IdResponse"]>(`/api/o/${officeId}/c/${companyId}/imports`, f); },
    { success: "Plik przyjęty. Szkice faktur pojawią się po przetworzeniu.", invalidate: [["c", companyId]], onSuccess: () => setFile(null) },
  );
  const orderImports = imports.data?.filter((i) => i.kind === "ORDERS_CSV") ?? [];
  return (
    <>
      <Notice title="Format pliku">
        CSV (UTF-8, średnik): <code>order_id;customer_ref;issue_date;sale_date;description;unit;quantity;unit_net_price;vat_rate;currency</code>.
        Wiersze z tym samym <code>order_id</code> tworzą jedną fakturę. <code>customer_ref</code> to referencja zewnętrzna lub NIP kontrahenta. Powstają wyłącznie szkice.
      </Notice>
      <form className="filters" onSubmit={(e) => { e.preventDefault(); if (file) send.mutate(undefined); }}>
        <Field label="Plik zamówień">{(id) => <input id={id} type="file" accept=".csv,text/csv" onChange={(e) => setFile(e.target.files?.[0] ?? null)} />}</Field>
        <div className="field"><button type="submit" className="primary" disabled={!file || send.isPending}>Importuj</button></div>
      </form>
      {send.error && <ErrorBox error={send.error} />}
      <ImportTable rows={orderImports} />
    </>
  );
}

export function ImportTable({ rows }: { rows: S["ImportJobDto"][] }) {
  const [show, setShow] = useState<S["ImportJobDto"] | null>(null);
  if (rows.length === 0) return <p className="muted">Brak importów.</p>;
  return (
    <>
      <DataTable caption="Importy" rows={rows} rowKey={(r) => r.id} columns={[
        { key: "c", header: "Zlecono", cell: (r) => dateTime(r.createdAt) },
        { key: "k", header: "Rodzaj", cell: (r) => importKinds[r.kind] ?? r.kind },
        { key: "s", header: "Status", cell: (r) => <Badge kind="job" code={r.status} /> },
        { key: "n", header: "Wiersze (przyjęte / odrzucone)", className: "num", cell: (r) => (r.rowsRead === null ? "—" : `${r.rowsAccepted ?? 0} / ${r.rowsRejected ?? 0} z ${r.rowsRead}`) },
        { key: "e", header: "Błąd", cell: (r) => r.errorCode ?? "—" },
        { key: "d", header: "", cell: (r) => (r.rowsRejected ? <button type="button" onClick={() => setShow(r)}>Odrzucenia</button> : null) },
      ]} />
      {show && (
        <Dialog open title="Odrzucone wiersze" onClose={() => setShow(null)}>
          <pre className="code" tabIndex={0}>{(() => { try { return JSON.stringify(JSON.parse(show.rejections), null, 2); } catch { return show.rejections; } })()}</pre>
        </Dialog>
      )}
    </>
  );
}

export const importKinds: Record<string, string> = {
  MANUAL_XML: "Faktury XML (FA)", ERP_NEUTRAL: "ERP — format neutralny", BANK_CAMT053: "Wyciąg CAMT.053", BANK_CSV: "Wyciąg CSV (neutralny)",
  ORDERS_CSV: "Zamówienia CSV", POSTING_CONFIRMATION: "Potwierdzenie księgowania z ERP",
};
