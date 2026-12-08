import { useState } from "react";
import { Link, useParams } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, DataTable, Dialog, ErrorBox, Field, Hash, KeyValue, Notice, Page, Q, Section } from "../components/ui";
import { useMe, useScope } from "../app/data";
import { date, dateTime, money } from "../lib/format";
import { label, reasonText, resolutionReasons } from "../lib/labels";

const ACTIVE = ["OPEN", "IN_REVIEW", "REOPENED"];

export default function FindingPage() {
  const { officeId } = useScope();
  const { companyId = "", findingId = "" } = useParams();
  const q = useQuery({
    queryKey: ["c", companyId, "finding", findingId],
    queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/findings/{id}", { params: { path: { officeId, companyId, id: findingId } } })),
  });
  return (
    <Q q={q}>{(d) => <FindingView officeId={officeId} companyId={companyId} d={d} />}</Q>
  );
}

function FindingView({ officeId, companyId, d }: { officeId: string; companyId: string; d: S["FindingDetail"] }) {
  const f = d.summary;
  const me = useMe();
  const members = useQuery({ queryKey: ["o", officeId, "members"], queryFn: () => call(() => api.GET("/api/o/{officeId}/members", { params: { path: { officeId } } })) });
  const [close, setClose] = useState<null | "RESOLVED" | "ACCEPTED">(null);
  const [comment, setComment] = useState("");
  const path = { officeId, companyId, id: f.id };
  const inval = [["o", officeId], ["c", companyId]];
  const active = ACTIVE.includes(f.reviewStatus);

  const setStatus = useAction(
    (toStatus: string) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/findings/{id}/status", { params: { path }, body: { toStatus, expectedVersion: f.version, reasonCode: null, comment: null } })),
    { success: (_, to) => `Status zmieniono na: ${label("review", to)[0]}.`, invalidate: inval },
  );
  const assign = useAction(
    (userId: string | null) => call(() => api.POST("/api/o/{officeId}/c/{companyId}/findings/{id}/assign", { params: { path }, body: { userId, expectedVersion: f.version } })),
    { success: (_, u) => (u ? "Przypisano." : "Usunięto przypisanie."), invalidate: inval },
  );
  const addComment = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/findings/{id}/comments", { params: { path }, body: { comment: comment.trim() } })),
    { success: "Dodano komentarz.", invalidate: inval, onSuccess: () => setComment("") },
  );

  let evidence: unknown = null;
  try { evidence = JSON.parse(d.evidence); } catch { evidence = d.evidence; }

  return (
    <Page
      title={`${label("findingCode", f.code)[0]} — ${f.companyName}`}
      description={<>Moduł {f.module} · okres {f.periodFrom ? `${date(f.periodFrom)} – ${date(f.periodTo)}` : "—"} · aktualizacja {dateTime(f.updatedAt)}</>}
      actions={<Link to={`/o/${officeId}/exceptions`}>← Wszystkie wyjątki</Link>}
    >
      {f.coverageStatus !== "Complete" && f.coverageStatus !== "NotInScope" && (
        <Notice tone="warn" title="Ocena przy niepełnych danych">
          Pokrycie źródła: {label("coverage", f.coverageStatus)[0]}. Brak rekordu może wynikać z luki w danych — nie traktuj go jako potwierdzonego braku.
        </Notice>
      )}
      <div className="grid two">
        <Section title="Stan">
          <KeyValue items={[
            ["Waga", <Badge key="s" kind="severity" code={f.severity} />],
            ["Status przeglądu", <Badge key="r" kind="review" code={f.reviewStatus} />],
            ["Przyczyna", label("findingReason", f.reasonCode)[0]],
            ["Dopasowanie", <Badge key="m" kind="match" code={f.matchStatus} />],
            ["Porównanie", <Badge key="c" kind="comparison" code={f.comparisonStatus} />],
            ["Księgowanie", <Badge key="p" kind="posting" code={f.postingStatus} />],
            ["Pokrycie", <Badge key="v" kind="coverage" code={f.coverageStatus} />],
            ["Różnica", f.amountDelta === null ? "—" : money(f.amountDelta, f.currency)],
            ["Rozstrzygnięcie", reasonText(d.resolutionCode)],
            ["Przypisany", f.assignedToName ?? "nikt"],
          ]} />
        </Section>
        <Section title="Decyzja">
          <div className="stack">
            <Field label="Przypisz do">{(id) => (
              <select id={id} value={f.assignedTo ?? ""} disabled={assign.isPending || !active} onChange={(e) => assign.mutate(e.target.value || null)}>
                <option value="">— nikt —</option>
                {members.data?.filter((m) => m.status === "ACTIVE").map((m) => <option key={m.userId} value={m.userId}>{m.displayName}{m.userId === me.data?.userId ? " (ja)" : ""}</option>)}
              </select>)}
            </Field>
            <div className="buttons">
              {(f.reviewStatus === "OPEN" || f.reviewStatus === "REOPENED") && <button type="button" disabled={setStatus.isPending} onClick={() => setStatus.mutate("IN_REVIEW")}>Rozpocznij przegląd</button>}
              {active && <button type="button" className="primary" onClick={() => setClose("RESOLVED")}>Rozwiąż…</button>}
              {active && <button type="button" onClick={() => setClose("ACCEPTED")}>Zaakceptuj odstępstwo…</button>}
              {!active && f.reviewStatus !== "OBSOLETE" && <button type="button" disabled={setStatus.isPending} onClick={() => setStatus.mutate("OPEN")}>Otwórz ponownie</button>}
            </div>
            {f.reviewStatus === "OBSOLETE" && <p className="muted">Wyjątek nie występuje w najnowszym uzgodnieniu — pozostaje w historii.</p>}
          </div>
        </Section>
      </div>

      <Section title="Dowody">
        <KeyValue items={[["Skrót dowodów", <Hash key="h" value={d.evidenceHash} />], ["Skrót przy rozstrzygnięciu", <Hash key="r" value={d.resolvedEvidenceHash} />],
          ["Rekordy KSeF", d.ksefRecordIds.length ? d.ksefRecordIds.join(", ") : "—"], ["Rekordy ERP", d.erpRecordIds.length ? d.erpRecordIds.join(", ") : "—"]]} />
        <details>
          <summary>Pełne dowody (JSON z reguły uzgodnienia)</summary>
          <pre className="code" tabIndex={0}>{JSON.stringify(evidence, null, 2)}</pre>
        </details>
      </Section>

      {d.documents.length > 0 && (
        <Section title="Powiązane dokumenty">
          <DataTable caption="Dokumenty powiązane z wyjątkiem" rows={d.documents} rowKey={(r) => r.id} columns={[
            { key: "src", header: "Źródło", cell: (r) => r.source },
            { key: "no", header: "Numer", cell: (r) => <Link to={`/o/${officeId}/c/${companyId}/documents/${r.id}`}>{r.invoiceNumber ?? r.ksefNumber ?? "brak numeru"}</Link> },
            { key: "ksef", header: "Numer KSeF", cell: (r) => r.ksefNumber ?? "—" },
            { key: "date", header: "Data", cell: (r) => date(r.issueDate) },
            { key: "gross", header: "Brutto", className: "num", cell: (r) => money(r.grossTotal, r.currency) },
            { key: "post", header: "Księgowanie", cell: (r) => <Badge kind="posting" code={r.postingState} /> },
          ]} />
        </Section>
      )}

      <Section title="Historia i komentarze">
        <ol className="timeline">
          {d.events.map((e) => (
            <li key={e.id}>
              <span className="when">{dateTime(e.at)}</span> <strong>{label("findingEvent", e.kind)[0]}</strong>
              {e.toStatus && <> · {e.fromStatus ? `${label("review", e.fromStatus)[0]} → ` : ""}{label("review", e.toStatus)[0]}</>}
              {e.reasonCode && <> · {reasonText(e.reasonCode)}</>}
              <span className="muted"> · {e.actorName ?? "system"}</span>
              {e.comment && <blockquote>{e.comment}</blockquote>}
            </li>
          ))}
        </ol>
        <form className="stack" onSubmit={(e) => { e.preventDefault(); if (comment.trim()) addComment.mutate(undefined); }}>
          <Field label="Nowy komentarz">{(id) => <textarea id={id} rows={3} maxLength={4000} value={comment} onChange={(e) => setComment(e.target.value)} />}</Field>
          <div><button type="submit" disabled={!comment.trim() || addComment.isPending}>Dodaj komentarz</button></div>
        </form>
      </Section>
      <CloseDialog to={close} f={f} officeId={officeId} companyId={companyId} onClose={() => setClose(null)} />
    </Page>
  );
}

function CloseDialog({ to, f, officeId, companyId, onClose }: { to: null | "RESOLVED" | "ACCEPTED"; f: S["FindingListItem"]; officeId: string; companyId: string; onClose: () => void }) {
  const [reason, setReason] = useState("");
  const [comment, setComment] = useState("");
  const needComment = to === "ACCEPTED" || reason === "OTHER";
  const run = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/findings/{id}/status", { params: { path: { officeId, companyId, id: f.id } }, body: {
      toStatus: to!, expectedVersion: f.version, reasonCode: reason, comment: comment.trim() || null,
    } })),
    { success: to === "ACCEPTED" ? "Odstępstwo zaakceptowane." : "Wyjątek rozwiązany.", invalidate: [["o", officeId], ["c", companyId]], onSuccess: onClose },
  );
  return (
    <Dialog open={to !== null} title={to === "ACCEPTED" ? "Zaakceptuj odstępstwo" : "Rozwiąż wyjątek"} onClose={onClose} footer={
      <>
        <button type="button" onClick={onClose}>Anuluj</button>
        <button type="button" className="primary" disabled={!reason || (needComment && !comment.trim()) || run.isPending} onClick={() => run.mutate(undefined)}>Zapisz decyzję</button>
      </>
    }>
      <p>Decyzja zostanie zapisana w historii razem ze skrótem bieżących dowodów. Jeśli dowody się zmienią, wyjątek otworzy się ponownie.</p>
      <Field label="Powód">{(id) => (
        <select id={id} value={reason} onChange={(e) => setReason(e.target.value)} required>
          <option value="">— wybierz —</option>
          {resolutionReasons.map(([v, t]) => <option key={v} value={v}>{t}</option>)}
        </select>)}
      </Field>
      <Field label={needComment ? "Komentarz (wymagany)" : "Komentarz"}>{(id) => <textarea id={id} rows={3} maxLength={4000} value={comment} onChange={(e) => setComment(e.target.value)} />}</Field>
      {run.error && <ErrorBox error={run.error} />}
    </Dialog>
  );
}
