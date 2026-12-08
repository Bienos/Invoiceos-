import { useState } from "react";
import { useNavigate } from "react-router";
import { useQuery } from "@tanstack/react-query";
import { api, call, type S } from "../api/client";
import { useAction } from "../components/action";
import { Badge, Dialog, ErrorBox, Field, KeyValue, Notice, Page, Q, Section, Tag } from "../components/ui";
import { useCompany, useCompanyScope } from "../app/data";
import { money, parseDecimal } from "../lib/format";

export default function CompanySettingsPage() {
  const { officeId, companyId } = useCompanyScope();
  const q = useQuery({ queryKey: ["c", companyId, "settings"], queryFn: () => call(() => api.GET("/api/o/{officeId}/c/{companyId}/settings", { params: { path: { officeId, companyId } } })) });
  // Remount the forms when the server version changes so they always start from saved values.
  return (
    <Page title="Ustawienia firmy" description="Parametry uzgodnień, środowisko wysyłki KSeF, dane sprzedawcy na fakturach i opcjonalne AI.">
      <Q q={q}>{(s) => <SettingsForms key={s.version} s={s} />}</Q>
    </Page>
  );
}

function SettingsForms({ s }: { s: S["CompanySettingsDto"] }) {
  const { officeId, companyId } = useCompanyScope();
  const { company } = useCompany();
  const navigate = useNavigate();
  const path = { officeId, companyId };
  const inval = [["c", companyId], ["o", officeId]];
  const [tol, setTol] = useState(String(s.reconAmountTolerance).replace(".", ","));
  const [requirePosted, setRequirePosted] = useState(s.reconRequirePosted);
  const [env, setEnv] = useState(s.ksefWriteEnvironment);
  const [currency, setCurrency] = useState(s.defaultCurrency);
  const [ai, setAi] = useState(s.aiEnabled);
  const [a1, setA1] = useState(s.sellerAddressLine1 ?? "");
  const [a2, setA2] = useState(s.sellerAddressLine2 ?? "");
  const [acct, setAcct] = useState(s.sellerBankAccount ?? "");
  const [archiving, setArchiving] = useState(false);
  const tolVal = parseDecimal(tol);
  const save = useAction(
    () => call(() => api.PUT("/api/o/{officeId}/c/{companyId}/settings", { params: { path }, body: {
      reconAmountTolerance: tolVal!, reconRequirePosted: requirePosted, ksefWriteEnvironment: env, defaultCurrency: currency.trim().toUpperCase(), aiEnabled: ai, version: s.version,
    } })),
    { success: "Zapisano ustawienia.", invalidate: inval },
  );
  const seller = useAction(
    () => call(() => api.PUT("/api/o/{officeId}/c/{companyId}/seller", { params: { path }, body: { addressLine1: a1.trim(), addressLine2: a2.trim() || null, bankAccount: acct.trim() || null, version: s.version } })),
    { success: "Zapisano dane sprzedawcy.", invalidate: inval },
  );
  const archive = useAction(
    () => call(() => api.POST("/api/o/{officeId}/c/{companyId}/archive", { params: { path } })),
    { success: "Firma zarchiwizowana.", invalidate: [["o", officeId]], onSuccess: () => navigate(`/o/${officeId}/companies`) },
  );
  const demo = company?.isDemo ?? false;
  return (
    <>
      <KeyValue items={[["Firma", company ? `${company.name} (NIP ${company.nip})` : "—"], ["Rodzaj", demo ? <Tag key="d" tone="demo">DEMO — dane syntetyczne</Tag> : "rzeczywista"],
        ["Wysyłka produkcyjna", s.productionSendsEnabled ? <Tag key="p" tone="warn">włączona</Tag> : <Tag key="p" tone="neutral">wyłączona</Tag>],
        ["Autozatwierdzanie", s.automationEnabled ? `włączone, do ${money(s.automationMaxGross, s.defaultCurrency)}` : "wyłączone"],
        ["Wyłącznik awaryjny", company?.killSwitch ? <Tag key="k" tone="bad">zapisy wstrzymane</Tag> : "nieaktywny"]]} />
      <p className="muted small">Wysyłkę produkcyjną i autozatwierdzanie zmienia się przez wniosek z zatwierdzeniem drugiej osoby (Automatyzacje → Polityki).</p>

      <Section title="Uzgodnienia i KSeF">
        <form className="stack" onSubmit={(e) => { e.preventDefault(); save.mutate(undefined); }}>
          <div className="grid three">
            <Field label="Tolerancja kwoty" hint="0,00–1,00 w walucie dokumentu." error={tol && tolVal === null ? "Podaj liczbę, np. 0,01" : null}>{(id, d) => <input id={id} aria-describedby={d} inputMode="decimal" value={tol} onChange={(e) => setTol(e.target.value)} />}</Field>
            <Field label="Domyślna waluta">{(id) => <input id={id} maxLength={3} pattern="[A-Za-z]{3}" value={currency} onChange={(e) => setCurrency(e.target.value.toUpperCase())} />}</Field>
            <Field label="Środowisko wysyłki KSeF">{(id) => (
              <select id={id} value={env} onChange={(e) => setEnv(e.target.value)}>
                {demo ? <option value="DEMO">DEMO — symulator</option> : <><option value="TEST">KSeF TEST</option><option value="PROD">KSeF produkcja (wymaga zatwierdzonej wysyłki produkcyjnej)</option></>}
              </select>)}
            </Field>
          </div>
          <div className="field checkbox"><label><input type="checkbox" checked={requirePosted} onChange={(e) => setRequirePosted(e.target.checked)} /> Domyślnie wymagaj zaksięgowania w ERP</label></div>
          <div className="field checkbox"><label><input type="checkbox" checked={ai} onChange={(e) => setAi(e.target.checked)} /> Sugestie AI {demo ? "(atrapa DEMO)" : "(wymaga skonfigurowanego prywatnego modelu)"}</label></div>
          <div className="buttons"><button type="submit" className="primary" disabled={save.isPending || tolVal === null}>Zapisz</button> <Badge kind="env" code={s.ksefWriteEnvironment} /></div>
          {save.error && <ErrorBox error={save.error} />}
        </form>
      </Section>

      <Section title="Dane sprzedawcy na fakturach">
        <form className="stack" onSubmit={(e) => { e.preventDefault(); seller.mutate(undefined); }}>
          <Field label="Adres — linia 1">{(id) => <input id={id} required minLength={3} maxLength={512} value={a1} onChange={(e) => setA1(e.target.value)} autoComplete="street-address" />}</Field>
          <Field label="Adres — linia 2">{(id) => <input id={id} maxLength={512} value={a2} onChange={(e) => setA2(e.target.value)} />}</Field>
          <Field label="Rachunek bankowy (NRB lub IBAN)" hint="Sprawdzana jest suma kontrolna.">{(id, d) => <input id={id} aria-describedby={d} className="mono" value={acct} onChange={(e) => setAcct(e.target.value)} />}</Field>
          <div><button type="submit" disabled={seller.isPending}>Zapisz dane sprzedawcy</button></div>
          {seller.error && <ErrorBox error={seller.error} />}
        </form>
      </Section>

      <Section title="Archiwizacja">
        <p>Zarchiwizowana firma znika z list i nie zużywa limitu aktywnych firm. Dane i dziennik pozostają zachowane.</p>
        <button type="button" className="danger" onClick={() => setArchiving(true)}>Archiwizuj firmę…</button>
      </Section>
      <Dialog open={archiving} title="Archiwizuj firmę" onClose={() => setArchiving(false)} footer={<>
        <button type="button" onClick={() => setArchiving(false)}>Anuluj</button>
        <button type="button" className="danger" disabled={archive.isPending} onClick={() => archive.mutate(undefined)}>Archiwizuj</button>
      </>}>
        <Notice tone="warn">Rozważ wcześniej pełny eksport danych (Zamknięcie miesiąca → Eksport danych → offboarding).</Notice>
        {archive.error && <ErrorBox error={archive.error} />}
      </Dialog>
    </>
  );
}
