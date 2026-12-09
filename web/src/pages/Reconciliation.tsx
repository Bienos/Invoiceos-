import { useMemo, useState } from "react";
import { Link } from "react-router";
import { useInfiniteQuery, useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, DataTable, Dialog, Empty, ErrorBox, Field, Hash, KeyValue, Loading, LoadMore, Notice, Page, Q, Section, TabPanel, Tabs } from "../components/ui";
import { useCompanyScope } from "../app/data";
import { date, dateTime, integer, money, monthBounds, monthIso, parseDecimal } from "../lib/format";
import { label } from "../lib/labels";

type Tab = "ksef" | "bank";

export default function ReconciliationPage() {
  const [tab, setTab] = useState<Tab>("ksef");
  return (
    <Page title="Uzgodnienia" description="Porównanie KSeF z ERP oraz dopasowanie płatności z wyciągów bankowych. Wynik zawsze uwzględnia pokrycie danych źródłowych.">
      <Tabs label="Rodzaj uzgodnienia" tabs={[["ksef", "KSeF ↔ ERP"], ["bank", "Bank"]]} value={tab} onChange={setTab} />
      <TabPanel id={tab}>{tab === "ksef" ? <KsefErp /> : <Bank />}</TabPanel>
    </Page>
  );
}

function KsefErp() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  // The run row is written by the worker after the request is accepted, so right after "Uruchom" the list may not contain it yet:
  // keep polling (bounded) until a new run appears, then follow its status.
  const [awaiting, setAwaiting] = useState<{ count: number; until: number } | null>(null);
  const runs = useQuery({ queryKey: ["c", companyId, "recon-runs"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/recon-runs", { params: { path } })),
    refetchInterval: (q) => {
      const d = q.state.data;
      if (d?.some((r) => r.status === "QUEUED" || r.status === "RUNNING")) return 3000;
      return awaiting && (d?.length ?? 0) <= awaiting.count && Date.now() < awaiting.until ? 2000 : false;
    } });
  const [open, setOpen] = useState(false);
  return (
    <>
      <div className="toolbar"><button type="button" className="primary" onClick={() => setOpen(true)}>Uruchom uzgodnienie…</button>
        <Link to={`/o/${officeId}/exceptions?company=${companyId}`}>Przejdź do wyjątków</Link></div>
      <Q q={runs}>{(rows) => rows.length === 0 ? (
        <Empty title="Nie uruchomiono jeszcze uzgodnienia.">Potrzebne są dane z KSeF (synchronizacja lub import XML) i zrzut z ERP (import neutralny z manifestem).</Empty>
      ) : (
        <DataTable<S["ReconRunDto"]> caption="Przebiegi uzgodnień" rows={rows} rowKey={(r) => r.id} columns={[
          { key: "p", header: "Okres", cell: (r) => `${date(r.periodFrom)} – ${date(r.periodTo)}` },
          { key: "s", header: "Status", cell: (r) => <Badge kind="job" code={r.status} /> },
          { key: "k", header: "Pokrycie KSeF", cell: (r) => <Badge kind="coverage" code={r.ksefCoverage} /> },
          { key: "e", header: "Pokrycie ERP", cell: (r) => <Badge kind="coverage" code={r.erpCoverage} /> },
          { key: "f", header: "Wyjątki", className: "num", cell: (r) => integer(r.findingsCount) },
          { key: "d", header: "Podstawa", cell: (r) => r.denominator },
          { key: "v", header: "Reguły", cell: (r) => <span className="mono">{r.ruleVersion}</span> },
          { key: "h", header: "Skrót wyniku", cell: (r) => <Hash value={r.resultHash} /> },
          { key: "c", header: "Uruchomiono", cell: (r) => dateTime(r.createdAt) },
        ]} />
      )}</Q>
      <RunDialog open={open} onClose={() => setOpen(false)} officeId={officeId} companyId={companyId}
        onStarted={() => setAwaiting({ count: runs.data?.length ?? 0, until: Date.now() + 60_000 })} />
    </>
  );
}

function RunDialog({ open, onClose, officeId, companyId, onStarted }: { open: boolean; onClose: () => void; officeId: string; companyId: string; onStarted: () => void }) {
  const path = { officeId, companyId };
  const initial = monthBounds(monthIso());
  const [from, setFrom] = useState(initial.from);
  const [to, setTo] = useState(initial.to);
  const [snapshot, setSnapshot] = useState("");
  const [tolerance, setTolerance] = useState("");
  const [requirePosted, setRequirePosted] = useState<boolean | null>(null);
  // One idempotency key per dialog opening: a retry after an unknown outcome cannot start a second run.
  const [key, setKey] = useState(() => crypto.randomUUID());
  const settings = useQuery({ queryKey: ["c", companyId, "settings"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/settings", { params: { path } })), enabled: open });
  const snaps = useQuery({ queryKey: ["c", companyId, "snapshots", "ERP"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/snapshots", { params: { path, query: { source: "ERP" } } })), enabled: open });
  const tol = tolerance === "" ? settings.data?.reconAmountTolerance ?? null : parseDecimal(tolerance);
  const req = requirePosted ?? settings.data?.reconRequirePosted ?? false;
  const run = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/recon-runs", { params: { path, header: { "Idempotency-Key": key } }, body: {
      periodFrom: from, periodTo: to, erpSnapshotId: snapshot || null, amountTolerance: tol!, requirePostedInErp: req,
    } })),
    { success: "Uzgodnienie zlecone. Wynik pojawi się na liście.", invalidate: [["c", companyId], ["o", officeId]], onSuccess: () => { setKey(crypto.randomUUID()); onStarted(); onClose(); } },
  );
  return (
    <Dialog open={open} title="Uruchom uzgodnienie KSeF ↔ ERP" onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="submit" form="recon-form" className="primary" disabled={run.isPending || tol === null}>Uruchom</button>
    </>}>
      <form id="recon-form" className="stack" onSubmit={(e) => { e.preventDefault(); run.mutate(undefined); }}>
        <div className="grid two">
          <Field label="Od">{(id) => <input id={id} type="date" required value={from} onChange={(e) => setFrom(e.target.value)} />}</Field>
          <Field label="Do">{(id) => <input id={id} type="date" required value={to} onChange={(e) => setTo(e.target.value)} />}</Field>
        </div>
        <Field label="Zrzut ERP" hint="Bez wyboru używany jest najnowszy zrzut obejmujący okres.">{(id, d) => (
          <select id={id} aria-describedby={d} value={snapshot} onChange={(e) => setSnapshot(e.target.value)}>
            <option value="">Automatycznie</option>
            {snaps.data?.map((s) => <option key={s.id} value={s.id}>{dateTime(s.createdAt)} · {date(s.periodFrom)}–{date(s.periodTo)} · {label("coverage", s.coverageStatus)[0]} · {s.recordCount ?? "?"} rek.</option>)}
          </select>)}
        </Field>
        <Field label="Tolerancja kwoty (PLN)" hint="0,00–1,00. Różnice do tej kwoty nie są zgłaszane jako rozbieżność kwot." error={tolerance !== "" && tol === null ? "Podaj liczbę, np. 0,01" : null}>{(id, d) => (
          <input id={id} aria-describedby={d} inputMode="decimal" placeholder={settings.data ? String(settings.data.reconAmountTolerance).replace(".", ",") : ""} value={tolerance} onChange={(e) => setTolerance(e.target.value)} />)}
        </Field>
        <div className="field checkbox"><label><input type="checkbox" checked={req} onChange={(e) => setRequirePosted(e.target.checked)} /> Wymagaj zaksięgowania w ERP (rekordy w buforze są zgłaszane)</label></div>
        {run.error && <ErrorBox error={run.error} />}
      </form>
    </Dialog>
  );
}

function Bank() {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId };
  const [status, setStatus] = useState("");
  const [openTx, setOpenTx] = useState<string | null>(null);
  const statements = useQuery({ queryKey: ["c", companyId, "bank-statements"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/bank/statements", { params: { path } })) });
  const q = useInfiniteQuery({
    queryKey: ["c", companyId, "bank-tx", status],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) => call(() => api.GET("/api/o/{officeId}/c/{companyId}/bank/transactions", { params: { path, query: { status: status || undefined, cursor: pageParam, size: 50 } } })),
    getNextPageParam: (p) => p.nextCursor ?? undefined,
  });
  const rows = useMemo(() => q.data?.pages.flatMap((p) => p.items) ?? [], [q.data]);
  const rematch = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/bank/rematch", { params: { path } })),
    { success: (r) => `Przeanalizowano ${r.considered}: propozycje ${r.proposed}, do przeglądu ${r.needsReview}, bez kandydata ${r.noCandidate}.`, invalidate: [["c", companyId]] },
  );
  return (
    <>
      <div className="toolbar">
        <button type="button" disabled={rematch.isPending} onClick={() => rematch.mutate(undefined)}>Dopasuj ponownie</button>
        <Link to={`/o/${officeId}/c/${companyId}/integrations`}>Importuj wyciąg (CAMT.053 / CSV)…</Link>
      </div>
      <Notice>Dopasowania są propozycjami. Potwierdzenie wymaga decyzji osoby z uprawnieniem; waluty nie są przeliczane.</Notice>
      <Section title="Wyciągi">
        <Q q={statements}>{(st) => st.length === 0 ? <p className="muted">Brak zaimportowanych wyciągów.</p> : (
          <DataTable<S["BankStatementDto"]> caption="Wyciągi bankowe" rows={st} rowKey={(r) => r.id} columns={[
            { key: "f", header: "Format", cell: (r) => r.format },
            { key: "a", header: "Rachunek", cell: (r) => <span className="mono">{r.accountIbanMasked ?? "brak"}</span> },
            { key: "n", header: "Transakcje", className: "num", cell: (r) => integer(r.transactionCount) },
            { key: "c", header: "Zaimportowano", cell: (r) => dateTime(r.createdAt) },
          ]} />
        )}</Q>
      </Section>
      <Section title="Transakcje">
        <div className="filters">
          <Field label="Status dopasowania">{(id) => (
            <select id={id} value={status} onChange={(e) => setStatus(e.target.value)}>
              <option value="">Wszystkie</option>
              {["NEEDS_REVIEW", "PROPOSED", "UNMATCHED", "NO_CANDIDATE", "CONFIRMED", "REJECTED"].map((s) => <option key={s} value={s}>{label("bankMatch", s)[0]}</option>)}
            </select>)}
          </Field>
        </div>
        {q.isPending ? <Loading /> : q.error ? <ErrorBox error={q.error} onRetry={() => void q.refetch()} /> : rows.length === 0 ? <p className="muted">Brak transakcji.</p> : (
          <>
            <DataTable caption="Transakcje bankowe" rows={rows} rowKey={(r) => r.id} onOpen={(r) => setOpenTx(r.id)} columns={[
              { key: "d", header: "Data", cell: (r) => date(r.bookingDate) },
              { key: "a", header: "Kwota", className: "num", cell: (r) => money(r.amount, r.currency) },
              { key: "c", header: "Kontrahent", cell: (r) => r.counterpartyName ?? "brak" },
              { key: "t", header: "Tytuł", cell: (r) => <span className="clip">{r.remittanceText ?? "—"}</span> },
              { key: "s", header: "Status", cell: (r) => <Badge kind="bankMatch" code={r.matchStatus} /> },
              { key: "o", header: "", cell: (r) => <button type="button" onClick={() => setOpenTx(r.id)}>Szczegóły</button> },
            ]} />
            <LoadMore hasMore={!!q.hasNextPage} loading={q.isFetchingNextPage} onMore={() => void q.fetchNextPage()} />
          </>
        )}
      </Section>
      {openTx && <TxDialog id={openTx} onClose={() => setOpenTx(null)} />}
    </>
  );
}

function TxDialog({ id, onClose }: { id: string; onClose: () => void }) {
  const { officeId, companyId } = useCompanyScope();
  const path = { officeId, companyId, id };
  const q = useQuery({ queryKey: ["c", companyId, "bank-tx-detail", id], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/bank/transactions/{id}", { params: { path } })) });
  const inval = [["c", companyId], ["o", officeId]];
  const confirm = useAction(() => call(() => api.POST("/api/o/{officeId}/c/{companyId}/bank/transactions/{id}/confirm", { params: { path } })), { success: "Potwierdzono dopasowanie.", invalidate: inval });
  const reject = useAction(() => call(() => api.POST("/api/o/{officeId}/c/{companyId}/bank/transactions/{id}/reject", { params: { path } })), { success: "Odrzucono propozycje.", invalidate: inval });
  const [doc, setDoc] = useState("");
  const [amount, setAmount] = useState("");
  const amt = parseDecimal(amount);
  const link = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/bank/transactions/{id}/links", { params: { path }, body: { documentId: doc.trim(), amount: amt! } })),
    { success: "Dodano powiązanie (propozycja do potwierdzenia).", invalidate: inval, onSuccess: () => { setDoc(""); setAmount(""); } },
  );
  return (
    <Dialog open title="Transakcja bankowa" onClose={onClose}>
      <Q q={q}>{(d) => {
        const t = d.transaction;
        const pending = d.links.some((l) => l.status === "PROPOSED");
        return (
          <div className="stack">
            <KeyValue items={[["Data", date(t.bookingDate)], ["Kwota", money(t.amount, t.currency)], ["Kontrahent", t.counterpartyName ?? "brak"],
              ["Rachunek kontrahenta", t.counterpartyAccountMasked ?? "brak"], ["Tytuł", t.remittanceText ?? "—"], ["Storno", t.isReversal ? "tak" : "nie"],
              ["Status", <Badge key="s" kind="bankMatch" code={t.matchStatus} />], ["Uzasadnienie", t.matchReason ?? "—"]]} />
            <h3>Powiązania</h3>
            {d.links.length === 0 ? <p className="muted">Brak powiązań.</p> : (
              <DataTable<S["PaymentLinkDto"]> caption="Powiązania z dokumentami" rows={d.links} rowKey={(l) => l.id} columns={[
                { key: "n", header: "Dokument", cell: (l) => <Link to={`/o/${officeId}/c/${companyId}/documents/${l.documentId}`}>{l.invoiceNumber ?? l.ksefNumber ?? "dokument"}</Link> },
                { key: "g", header: "Brutto dokumentu", className: "num", cell: (l) => money(l.documentGross, l.documentCurrency) },
                { key: "a", header: "Przypisano", className: "num", cell: (l) => money(l.allocatedAmount, t.currency) },
                { key: "b", header: "Podstawa", cell: (l) => l.basis },
                { key: "s", header: "Status", cell: (l) => l.status },
              ]} />
            )}
            <div className="buttons">
              <button type="button" className="primary" disabled={!pending || confirm.isPending} onClick={() => confirm.mutate(undefined)}>Potwierdź propozycje</button>
              <button type="button" disabled={!pending || reject.isPending} onClick={() => reject.mutate(undefined)}>Odrzuć propozycje</button>
            </div>
            <form className="stack" onSubmit={(e) => { e.preventDefault(); link.mutate(undefined); }}>
              <h3>Powiąż ręcznie</h3>
              <Field label="Identyfikator dokumentu" hint="Skopiuj z adresu strony dokumentu.">{(id, dd) => <input id={id} aria-describedby={dd} required pattern="[0-9a-fA-F-]{36}" value={doc} onChange={(e) => setDoc(e.target.value)} />}</Field>
              <Field label={`Kwota (${t.currency})`} error={amount && amt === null ? "Podaj kwotę, np. 123,45" : null}>{(id) => <input id={id} required inputMode="decimal" value={amount} onChange={(e) => setAmount(e.target.value)} />}</Field>
              <div><button type="submit" disabled={link.isPending || amt === null || !doc}>Dodaj powiązanie</button></div>
              {link.error && <ErrorBox error={link.error} />}
            </form>
          </div>
        );
      }}</Q>
    </Dialog>
  );
}
