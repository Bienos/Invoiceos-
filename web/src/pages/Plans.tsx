import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, DataTable, Dialog, ErrorBox, KeyValue, Notice, Page, Q, Section, Tag } from "../components/ui";
import { useMe, useScope } from "../app/data";
import { dateTime, integer, money } from "../lib/format";
import { documentVolumeText, entitlementText } from "../lib/labels";

export default function PlansPage() {
  const { officeId } = useScope();
  const me = useMe();
  const office = me.data?.offices.find((o) => o.id === officeId);
  const plans = useQuery({ queryKey: ["plans"], queryFn: () => call(() => api.GET("/api/plans")), staleTime: 3600_000 });
  const sub = useQuery({ queryKey: ["o", officeId, "subscription"], queryFn: () => call(() => api.GET("/api/o/{officeId}/subscription", { params: { path: { officeId } } })) });
  const usage = useQuery({ queryKey: ["o", officeId, "usage"], queryFn: () => call(() => api.GET("/api/o/{officeId}/usage", { params: { path: { officeId } } })) });
  const [demoPlan, setDemoPlan] = useState<string | null>(null);
  const checkout = useAction(
    (planCode: string) => call(() => api.POST("/api/o/{officeId}/subscription/checkout", { params: { path: { officeId } }, body: { planCode } })),
    {
      onSuccess: (r, planCode) => {
        if (r.mode === "DEMO") setDemoPlan(planCode);
        else if (/^https:\/\//.test(r.url)) window.location.assign(r.url);
      },
    },
  );
  return (
    <Page title="Plany i rozliczenia" description="Ceny netto za miesiąc. Gdy subskrypcja nie jest aktywna, zapisy są blokowane — odczyt i eksport danych pozostają zawsze dostępne.">
      <Q q={sub}>{(s) => <Subscription s={s} />}</Q>
      <Section title="Plany">
        <Q q={plans}>{(ps) => (
          <div className="plans">
            {ps.map((p) => {
              const current = sub.data?.planCode === p.code;
              return (
                <article key={p.code} className={`plan card${current ? " current" : ""}`} aria-labelledby={`plan-${p.code}`}>
                  <h3 id={`plan-${p.code}`}>{p.name} {current && <Tag tone="info">obecny</Tag>}</h3>
                  <p className="price">{money(p.monthlyNetPln, "PLN")} <span className="muted">netto / mies.</span></p>
                  <ul>
                    <li>do {integer(p.maxActiveCompanies)} aktywnych firm</li>
                    <li>{integer(p.includedDocumentsPerMonth)} dokumentów miesięcznie w cenie (niewielkie przekroczenie jest tolerowane; synchronizacja z KSeF nie jest ograniczana)</li>
                    <li>do {integer(p.maxUsers)} użytkowników (z otwartymi zaproszeniami)</li>
                    <li>Fakturowanie: {p.billingModule ? "tak" : "nie"}</li>
                    <li>Automatyzacje: {p.automationModule ? "tak" : "nie"}</li>
                  </ul>
                  <button type="button" className={current ? undefined : "primary"} disabled={checkout.isPending} onClick={() => checkout.mutate(p.code)}>{current ? "Odnów / opłać" : "Wybierz plan"}</button>
                </article>
              );
            })}
          </div>
        )}</Q>
        {plans.data?.[0] && <p className="muted small">Wersja cennika: {plans.data[0].catalogVersion}. Ceny wprowadzające — mogą się zmienić.</p>}
        {checkout.error && <ErrorBox error={checkout.error} />}
      </Section>
      <Section title="Użycie">
        <Q q={usage}>{(u) => u.length === 0 ? <p className="muted">Brak danych.</p> : (
          <DataTable<S["UsageMonth"]> caption="Użycie w miesiącach" rows={u} rowKey={(r) => r.month} columns={[
            { key: "m", header: "Miesiąc", cell: (r) => r.month },
            { key: "d", header: "Dokumenty", className: "num", cell: (r) => integer(r.documentsIngested) },
            { key: "i", header: "Faktury wystawione", className: "num", cell: (r) => integer(r.invoicesIssued) },
            { key: "r", header: "Uzgodnienia", className: "num", cell: (r) => integer(r.reconRuns) },
            { key: "c", header: "Aktywne firmy", className: "num", cell: (r) => integer(r.activeCompanies) },
          ]} />
        )}</Q>
      </Section>
      {demoPlan && <DemoCheckout officeId={officeId} plan={demoPlan} demoOffice={office?.isDemo ?? false} onClose={() => setDemoPlan(null)} />}
    </Page>
  );
}

function Subscription({ s }: { s: S["SubscriptionDto"] }) {
  return (
    <Section title="Subskrypcja">
      {!s.writesAllowed && <Notice tone="bad" title="Zapisy zablokowane">{entitlementText(s.writesReason)}. Odczyt i eksport pozostają dostępne.</Notice>}
      <KeyValue items={[
        ["Plan", `${s.planName} (${money(s.monthlyNetPln, "PLN")} netto / mies.)`],
        ["Stan", <Badge key="s" kind="subscription" code={s.status} />],
        ["Okres próbny do", s.trialEndsAt ? dateTime(s.trialEndsAt) : "—"],
        ["Opłacone do", s.currentPeriodEnd ? dateTime(s.currentPeriodEnd) : "—"],
        ["Dostawca płatności", s.provider === "NONE" ? "brak" : s.provider],
        ["Aktywne firmy", `${integer(s.activeCompanies)} / ${integer(s.maxActiveCompanies)}`],
        ["Dokumenty w tym miesiącu", `${integer(s.documentsThisMonth)} / ${integer(s.includedDocuments)} (limit importu ${integer(s.documentImportCap)})`],
        ["Stan limitu dokumentów", documentVolumeText(s.documentVolumeLevel, s.documentImportCap) ?? "w normie"],
        ["Użytkownicy", `${integer(s.users)} / ${integer(s.maxUsers)}`],
      ]} />
    </Section>
  );
}

function DemoCheckout({ officeId, plan, demoOffice, onClose }: { officeId: string; plan: string; demoOffice: boolean; onClose: () => void }) {
  const complete = useAction(
    () => call(() => api.POST("/api/o/{officeId}/subscription/demo-complete", { params: { path: { officeId } }, body: { planCode: plan } })),
    { success: (r) => (r.result === "APPLIED" ? "Płatność DEMO zakończona — plan aktywny." : `Zdarzenie płatności: ${r.result}${r.reason ? ` (${r.reason})` : ""}.`), invalidate: [["o", officeId]], onSuccess: onClose },
  );
  return (
    <Dialog open title="Płatność DEMO" onClose={onClose} footer={<>
      <button type="button" onClick={onClose}>Anuluj</button>
      <button type="button" className="primary" disabled={complete.isPending || !demoOffice} onClick={() => complete.mutate(undefined)}>Symuluj udaną płatność</button>
    </>}>
      <Notice tone="demo" title="To nie jest prawdziwa płatność">
        Wdrożenie używa dostawcy płatności DEMO. Symulacja tworzy podpisane zdarzenie, które przechodzi tę samą ścieżkę weryfikacji podpisu i idempotencji co prawdziwy webhook. Nie są pobierane żadne środki.
      </Notice>
      <p>Plan: <strong>{plan}</strong></p>
      {!demoOffice && <p>Płatności DEMO są dostępne tylko dla biur demonstracyjnych.</p>}
      {complete.error && <ErrorBox error={complete.error} />}
    </Dialog>
  );
}
