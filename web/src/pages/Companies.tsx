import { useState } from "react";
import { Link } from "react-router";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, DataTable, DemoTag, Dialog, Empty, ErrorBox, Field, Page, Q, Tag } from "../components/ui";
import { useCompanies, useMe, useScope } from "../app/data";
import { ago, dateTime, integer } from "../lib/format";

export default function CompaniesPage() {
  const { officeId } = useScope();
  const q = useCompanies(officeId);
  const me = useMe();
  const office = me.data?.offices.find((o) => o.id === officeId);
  const [adding, setAdding] = useState(false);
  const [search, setSearch] = useState("");
  return (
    <Page title="Firmy" description="Firmy obsługiwane przez biuro. Pokrycie pokazuje, do kiedy dane KSeF są kompletne — brak synchronizacji nigdy nie jest pokazywany jako „wszystko w porządku”."
      actions={<button type="button" className="primary" onClick={() => setAdding(true)}>Dodaj firmę</button>}>
      <div className="filters">
        <Field label="Szukaj firmy">{(id) => <input id={id} type="search" data-search value={search} onChange={(e) => setSearch(e.target.value)} placeholder="Nazwa lub NIP" />}</Field>
      </div>
      <Q q={q}>{(rows) => {
        const s = search.trim().toLowerCase();
        const list = s ? rows.filter((c) => c.name.toLowerCase().includes(s) || c.nip.includes(s)) : rows;
        return list.length === 0 ? (
          <Empty title={rows.length ? "Żadna firma nie pasuje do wyszukiwania." : "Biuro nie ma jeszcze firm."} action={!rows.length ? <button type="button" className="primary" onClick={() => setAdding(true)}>Dodaj pierwszą firmę</button> : undefined}>
            {!rows.length && "Dodaj firmę, połącz ją z KSeF (lub symulatorem DEMO) i zaimportuj dane z ERP, aby rozpocząć uzgodnienia."}
          </Empty>
        ) : (
          <DataTable<S["CompanyDto"]> caption="Firmy biura" rows={list} rowKey={(r) => r.id} columns={[
            { key: "name", header: "Firma", cell: (r) => (r.granted ? <Link to={`/o/${officeId}/c/${r.id}/documents`}>{r.name}</Link> : <span>{r.name}</span>) },
            { key: "nip", header: "NIP", cell: (r) => <span className="mono">{r.nip}</span> },
            { key: "flags", header: "", cell: (r) => <>{r.isDemo && <DemoTag />}{r.killSwitch && <Tag tone="bad">Zapisy wstrzymane</Tag>}{!r.granted && <Tag tone="neutral">Brak dostępu</Tag>}</> },
            { key: "cov", header: "Pokrycie KSeF", cell: (r) => <Badge kind="coverage" code={r.ksefCoverage} /> },
            { key: "sync", header: "Ostatnia synchronizacja", cell: (r) => (r.lastKsefSync ? <time dateTime={r.lastKsefSync} title={dateTime(r.lastKsefSync)}>{ago(r.lastKsefSync)}</time> : <span className="muted">nigdy</span>) },
            { key: "open", header: "Otwarte wyjątki", className: "num", cell: (r) => (r.granted ? <Link to={`/o/${officeId}/exceptions?company=${r.id}`}>{integer(r.openFindings)}</Link> : "—") },
            { key: "act", header: "Akcje", cell: (r) => (r.granted ? <Link to={`/o/${officeId}/c/${r.id}/settings`}>Ustawienia</Link> : null) },
          ]} />
        );
      }}</Q>
      <AddCompany open={adding} officeId={officeId} demoOffice={office?.isDemo ?? false} onClose={() => setAdding(false)} />
    </Page>
  );
}

function AddCompany({ open, officeId, demoOffice, onClose }: { open: boolean; officeId: string; demoOffice: boolean; onClose: () => void }) {
  const [name, setName] = useState("");
  const [nip, setNip] = useState("");
  const [demo, setDemo] = useState(demoOffice);
  const run = useAction(
    () => call(() => api.POST("/api/o/{officeId}/companies", { params: { path: { officeId } }, body: { name: name.trim(), nip: nip.trim(), demo } })),
    { success: "Dodano firmę.", invalidate: [["o", officeId]], onSuccess: () => { setName(""); setNip(""); onClose(); } },
  );
  return (
    <Dialog open={open} title="Dodaj firmę" onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="submit" form="add-company" className="primary" disabled={run.isPending}>Dodaj</button>
    </>}>
      <form id="add-company" className="stack" onSubmit={(e) => { e.preventDefault(); run.mutate(undefined); }}>
        <Field label="Nazwa">{(id) => <input id={id} required maxLength={200} value={name} onChange={(e) => setName(e.target.value)} autoComplete="organization" />}</Field>
        <Field label="NIP" hint="10 cyfr; sprawdzamy sumę kontrolną.">{(id, d) => <input id={id} aria-describedby={d} required inputMode="numeric" value={nip} onChange={(e) => setNip(e.target.value)} />}</Field>
        <div className="field checkbox">
          <label><input type="checkbox" checked={demo} onChange={(e) => setDemo(e.target.checked)} /> Firma demonstracyjna (dane syntetyczne, symulator KSeF DEMO)</label>
        </div>
        {!demo && <p className="muted">Firma rzeczywista łączy się wyłącznie z KSeF TEST lub produkcyjnym — nigdy z symulatorem.</p>}
        {run.error && <ErrorBox error={run.error} />}
      </form>
    </Dialog>
  );
}
