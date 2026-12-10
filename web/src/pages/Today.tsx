import { Link } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { Badge, DataTable, DemoTag, Empty, Notice, Page, Q, Section, Tag } from "../components/ui";
import { useScope } from "../app/data";
import { ago, dateTime, integer, money } from "../lib/format";
import { documentVolumeText, entitlementText } from "../lib/labels";

const attentionPath: Record<string, string> = {
  INVOICE_UNKNOWN_OUTCOME: "billing", INVOICE_REJECTED_OR_FAILED: "billing", OFFLINE_DEADLINE: "billing", IMPORT_FAILED: "integrations",
  CONNECTION_PROBLEM: "integrations", POSTINGS_TO_REVIEW: "accounting", BANK_TO_REVIEW: "reconciliation",
};

const stepPath: Record<string, (o: string, c: string | null) => string> = {
  office: (o) => `/o/${o}/today`,
  invite_team: (o) => `/o/${o}/security`,
  company: (o) => `/o/${o}/companies`,
  connection: (o, c) => (c ? `/o/${o}/c/${c}/integrations` : `/o/${o}/go/integrations`),
  first_import: (o, c) => (c ? `/o/${o}/c/${c}/integrations` : `/o/${o}/go/integrations`),
  first_recon: (o, c) => (c ? `/o/${o}/c/${c}/reconciliation` : `/o/${o}/go/reconciliation`),
  rules: (o, c) => (c ? `/o/${o}/c/${c}/automations` : `/o/${o}/go/automations`),
  billing_series: (o, c) => (c ? `/o/${o}/c/${c}/billing` : `/o/${o}/go/billing`),
  plan: (o) => `/o/${o}/plans`,
};

export default function TodayPage() {
  const { officeId } = useScope();
  const q = useQuery({ queryKey: ["o", officeId, "today"], queryFn: () => call(() => api.GET("/api/o/{officeId}/today", { params: { path: { officeId } } })) });
  return (
    <Page title="Dziś" description="Co wymaga uwagi we wszystkich firmach, do których masz dostęp.">
      <Q q={q}>{(t) => <TodayBody officeId={officeId} t={t} />}</Q>
    </Page>
  );
}

function TodayBody({ officeId, t }: { officeId: string; t: S["TodayDto"] }) {
  const firstCompany = t.companies.find((c) => c.granted)?.id ?? null;
  const open = (sev: string) => t.findingCounts.filter((f) => f.severity === sev && ["OPEN", "IN_REVIEW", "REOPENED"].includes(f.status)).reduce((a, f) => a + f.count, 0);
  const todo = t.onboarding.filter((s) => !s.done);
  const sub = t.subscription;
  return (
    <div className="grid">
      {!sub.writesAllowed && (
        <Notice tone="bad" title="Zapisy są zablokowane">
          <p>{entitlementText(sub.writesReason)}. Odczyt i eksport danych pozostają dostępne.</p>
          <Link to={`/o/${officeId}/plans`}>Przejdź do planów</Link>
        </Notice>
      )}
      {documentVolumeText(sub.documentVolumeLevel, sub.documentImportCap) && (
        <Notice tone={sub.documentVolumeLevel === "IMPORTS_BLOCKED" ? "bad" : "warn"} title="Limit dokumentów">
          <p>{documentVolumeText(sub.documentVolumeLevel, sub.documentImportCap)}</p>
          <Link to={`/o/${officeId}/plans`}>Plany i użycie</Link>
        </Notice>
      )}
      {todo.length > 0 && (
        <Section title={`Pierwsze kroki (${t.onboarding.length - todo.length}/${t.onboarding.length})`}>
          <ol className="checklist">
            {t.onboarding.map((s) => (
              <li key={s.step} className={s.done ? "done" : undefined}>
                <span aria-hidden="true">{s.done ? "✓" : "○"}</span> {s.done ? s.label : <Link to={(stepPath[s.step] ?? stepPath.office!)(officeId, firstCompany)}>{s.label}</Link>}
                <span className="sr-only">{s.done ? " — wykonane" : " — do zrobienia"}</span>
              </li>
            ))}
          </ol>
        </Section>
      )}

      <Section title="Wymaga uwagi">
        {t.attention.length === 0 ? (
          <Empty title="Nic pilnego.">Brak faktur z nieznanym wynikiem, nieudanych importów ani problemów z połączeniami.</Empty>
        ) : (
          <ul className="attention">
            {[...t.attention].sort((a, b) => sevRank(b.severity) - sevRank(a.severity)).map((a) => (
              <li key={a.companyId + a.kind}>
                <Badge kind="severity" code={a.severity} />{" "}
                <Link to={`/o/${officeId}/c/${a.companyId}/${attentionPath[a.kind] ?? "documents"}`}>{a.label}</Link>
                <span className="muted"> — {a.companyName}: {integer(a.count)}</span>
              </li>
            ))}
          </ul>
        )}
      </Section>

      <Section title="Wyjątki" actions={<Link to={`/o/${officeId}/exceptions`}>Wszystkie wyjątki</Link>}>
        <div className="stats">
          <Stat label="Wysoka waga" value={open("High")} tone="bad" />
          <Stat label="Średnia waga" value={open("Medium")} tone="warn" />
          <Stat label="Niska waga" value={open("Low")} tone="info" />
          <Stat label="Informacyjne" value={open("Info")} tone="neutral" />
        </div>
      </Section>

      <Section title="Firmy — źródła i świeżość danych" actions={<Link to={`/o/${officeId}/companies`}>Zarządzaj firmami</Link>}>
        {t.companies.length === 0 ? (
          <Empty title="Brak firm" action={<Link className="button" to={`/o/${officeId}/companies`}>Dodaj firmę</Link>} />
        ) : (
          <DataTable
            caption="Firmy"
            rows={t.companies}
            rowKey={(c) => c.id}
            columns={[
              { key: "name", header: "Firma", cell: (c) => (c.granted ? <Link to={`/o/${officeId}/c/${c.id}/documents`}>{c.name}</Link> : <span>{c.name} <span className="muted">(brak dostępu)</span></span>) },
              { key: "tags", header: "", cell: (c) => <>{c.isDemo && <DemoTag />}{c.killSwitch && <Tag tone="bad">Zapisy wstrzymane</Tag>}</> },
              { key: "findings", header: "Otwarte wyjątki", className: "num", cell: (c) => integer(c.openFindings) },
              { key: "sync", header: "Ostatnia synchronizacja KSeF", cell: (c) => <span title={dateTime(c.lastKsefSync)}>{ago(c.lastKsefSync)}</span> },
              { key: "cov", header: "Pokrycie KSeF", cell: (c) => <Badge kind="coverage" code={c.ksefCoverage} /> },
            ]}
          />
        )}
      </Section>

      <Section title="Zatwierdzenia czekające na drugą osobę">
        {t.pendingApprovals.length === 0 ? <Empty title="Brak oczekujących zatwierdzeń." /> : (
          <ul className="link-list">
            {t.pendingApprovals.map((a) => (
              <li key={a.id}>
                <Link to={`/o/${officeId}/c/${a.companyId}/automations`}>{approvalSubject(a.subjectType)}</Link>
                <span className="muted"> — {a.companyName}, zgłosił(a) {a.requestedByName ?? "nieznany użytkownik"} {ago(a.requestedAt)}</span>
              </li>
            ))}
          </ul>
        )}
      </Section>

      <Section title="Subskrypcja" actions={<Link to={`/o/${officeId}/plans`}>Plany i użycie</Link>}>
        <p>
          {sub.planName} · <Badge kind="subscription" code={sub.status} /> · {money(sub.monthlyNetPln, "PLN")} netto / mies.
        </p>
        <p className="muted">
          Firmy: {integer(sub.activeCompanies)}/{integer(sub.maxActiveCompanies)} · dokumenty w tym miesiącu: {integer(sub.documentsThisMonth)}/{integer(sub.includedDocuments)} · użytkownicy: {integer(sub.users)}/{integer(sub.maxUsers)}
        </p>
      </Section>
    </div>
  );
}

function sevRank(s: string) {
  return s === "High" ? 3 : s === "Medium" ? 2 : s === "Low" ? 1 : 0;
}

function Stat({ label, value, tone }: { label: string; value: number; tone: string }) {
  return (
    <div className={`stat tone-${value > 0 ? tone : "neutral"}`}>
      <span className="stat-value">{integer(value)}</span>
      <span className="stat-label">{label}</span>
    </div>
  );
}

export function approvalSubject(t: string): string {
  return ({
    RULE_SET: "Zestaw reguł dekretacji", RULE_ROLLBACK: "Wycofanie reguł", CHART: "Plan kont", POSTING_BATCH: "Partia dekretów",
    AUTOMATION_POLICY: "Polityka automatyzacji", PRODUCTION_SENDS: "Wysyłka produkcyjna do KSeF", INVOICE_BATCH: "Partia faktur",
  } as Record<string, string>)[t] ?? t;
}
