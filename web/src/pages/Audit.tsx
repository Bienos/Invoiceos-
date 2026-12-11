import { useMemo, useState } from "react";
import { useInfiniteQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { DataTable, ErrorBox, Field, Loading, LoadMore, Notice, Page, Tag } from "../components/ui";
import { useCompanies, useScope } from "../app/data";
import { dateTime, integer } from "../lib/format";

const actorKinds: Record<string, string> = { user: "użytkownik", system: "system", worker: "proces w tle", webhook: "webhook", operator: "operator wsparcia", unknown: "nieznany" };

export default function AuditPage() {
  const { officeId } = useScope();
  const companies = useCompanies(officeId);
  const [company, setCompany] = useState("");
  const [prefix, setPrefix] = useState("");
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [applied, setApplied] = useState({ CompanyId: undefined as string | undefined, ActionPrefix: undefined as string | undefined, From: undefined as string | undefined, To: undefined as string | undefined });
  const q = useInfiniteQuery({
    queryKey: ["o", officeId, "audit", applied],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) => call(() => api.GET("/api/o/{officeId}/audit", { params: { path: { officeId }, query: { ...applied, Cursor: pageParam, Size: 100 } } })),
    getNextPageParam: (p) => p.nextCursor ?? undefined,
  });
  const rows = useMemo(() => q.data?.pages.flatMap((p) => p.items) ?? [], [q.data]);
  const verify = useAction(
    () => call(() => api.POST("/api/o/{officeId}/audit/verify", { params: { path: { officeId } } })),
    { success: (r) => (r.intact ? `Łańcuch nienaruszony (${integer(r.entries)} wpisów).` : `Łańcuch przerwany przy wpisie #${r.firstBrokenSeq}.`) },
  );
  const exportHref = `/api/o/${officeId}/audit/export?${new URLSearchParams({ ...(applied.From ? { from: applied.From } : {}), ...(applied.To ? { to: applied.To } : {}) }).toString()}`;
  return (
    <Page title="Dziennik zdarzeń" description="Każda zmiana i decyzja jest zapisywana w łańcuchu skrótów (append-only). Szczegóły nie zawierają danych osobowych ani treści dokumentów."
      actions={<><button type="button" disabled={verify.isPending} onClick={() => verify.mutate(undefined)}>Zweryfikuj łańcuch</button> <a className="button" href={exportHref} download>Eksportuj CSV</a></>}>
      {verify.data && (verify.data.intact
        ? <Notice tone="ok">
            Łańcuch skrótów jest spójny: {integer(verify.data.entries)} wpisów, sprawdzono {dateTime(verify.data.verifiedAt)}.{" "}
            {verify.data.lastAnchorSeq != null && verify.data.lastAnchoredAt
              ? <>Ostatnia kopia zewnętrzna (kotwica): wpis #{verify.data.lastAnchorSeq} z {dateTime(verify.data.lastAnchoredAt)}; późniejsze wpisy zostaną zakotwiczone w ciągu godziny.</>
              : <>Brak zewnętrznej kotwicy dla tego biura (kotwiczenie wykonuje proces w tle co godzinę).</>}
          </Notice>
        : <Notice tone="bad" title="Wykryto niespójność dziennika">Pierwszy uszkodzony wpis: #{verify.data.firstBrokenSeq}. Zgłoś incydent bezpieczeństwa.</Notice>)}
      {verify.error && <ErrorBox error={verify.error} />}
      <form className="filters" onSubmit={(e) => { e.preventDefault(); setApplied({ CompanyId: company || undefined, ActionPrefix: prefix.trim() || undefined, From: from || undefined, To: to || undefined }); }}>
        <Field label="Firma">{(id) => <select id={id} value={company} onChange={(e) => setCompany(e.target.value)}><option value="">Wszystkie (i zdarzenia biura)</option>{companies.data?.filter((c) => c.granted).map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}</select>}</Field>
        <Field label="Akcja (prefiks)" hint="np. invoice., approval., connection.">{(id, d) => <input id={id} aria-describedby={d} data-search value={prefix} onChange={(e) => setPrefix(e.target.value)} />}</Field>
        <Field label="Od">{(id) => <input id={id} type="date" value={from} onChange={(e) => setFrom(e.target.value)} />}</Field>
        <Field label="Do">{(id) => <input id={id} type="date" value={to} onChange={(e) => setTo(e.target.value)} />}</Field>
        <div className="field"><button type="submit">Filtruj</button></div>
      </form>
      {q.isPending ? <Loading /> : q.error ? <ErrorBox error={q.error} onRetry={() => void q.refetch()} /> : rows.length === 0 ? <p className="muted">Brak zdarzeń dla filtrów.</p> : (
        <>
          <DataTable<S["AuditEntryDto"]> caption="Zdarzenia" rows={rows} rowKey={(r) => String(r.seq)} columns={[
            { key: "n", header: "#", className: "num", cell: (r) => r.seq },
            { key: "t", header: "Czas", cell: (r) => dateTime(r.at) },
            { key: "a", header: "Kto", cell: (r) => <>{r.actorName ?? "—"} <Tag tone="neutral">{actorKinds[r.actorKind] ?? r.actorKind}</Tag></> },
            { key: "c", header: "Firma", cell: (r) => (r.companyId ? companies.data?.find((c) => c.id === r.companyId)?.name ?? "firma" : "biuro") },
            { key: "x", header: "Akcja", cell: (r) => <code>{r.action}</code> },
            { key: "o", header: "Obiekt", cell: (r) => <span className="mono small">{r.objectType}{r.objectId ? ` ${r.objectId.slice(0, 8)}…` : ""}</span> },
            { key: "d", header: "Szczegóły", cell: (r) => (r.details && r.details !== "{}" ? <details><summary>pokaż</summary><pre className="code">{r.details}</pre></details> : "—") },
          ]} />
          <LoadMore hasMore={!!q.hasNextPage} loading={q.isFetchingNextPage} onMore={() => void q.fetchNextPage()} />
        </>
      )}
    </Page>
  );
}
