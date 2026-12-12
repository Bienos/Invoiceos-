import { useEffect, useRef, useState } from "react";
import { Link, Navigate, useNavigate, useParams, useSearchParams } from "react-router";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { api, call, refreshCsrf } from "../api/client";
import { useAction } from "../components/action";
import { Empty, ErrorBox, Field, Loading, Page } from "../components/ui";
import { useCompanies, useSession } from "../app/data";
import { NAV } from "../app/nav";
import { money, integer } from "../lib/format";

function safeReturn(url: string | null): string {
  return url && url.startsWith("/") && !url.startsWith("//") && !url.includes("\\") ? url : "/";
}

/**
 * Local development only: the server reports mode "Dev" solely when Auth:Mode=Dev, which the API refuses outside
 * Development/Testing. In that mode there is no login screen; the synthetic identity below signs in automatically.
 */
const DEV_IDENTITY = { email: "dev-local@example.test", name: "Użytkownik lokalny (syntetyczny)" };

export function LoginPage() {
  const session = useSession();
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const qc = useQueryClient();
  const returnUrl = safeReturn(params.get("returnUrl"));
  const devSignIn = useAction(
    async () => {
      await call(() => api.POST("/api/auth/dev-login", { body: { email: DEV_IDENTITY.email, name: DEV_IDENTITY.name } }));
      await refreshCsrf();
    },
    { onSuccess: async () => { await qc.invalidateQueries(); navigate(returnUrl); } },
  );
  const startDevSignIn = devSignIn.mutate;
  const dev = session.data?.mode === "Dev";
  const devSignInNeeded = dev && session.data?.authenticated === false;
  const devSignInStarted = useRef(false);
  useEffect(() => {
    // Once per mount: React's StrictMode double-invocation must not create a second server session.
    if (devSignInNeeded && !devSignInStarted.current) {
      devSignInStarted.current = true;
      startDevSignIn(undefined);
    }
  }, [devSignInNeeded, startDevSignIn]);
  if (session.isPending) return <Loading text="Sprawdzanie sesji…" />;
  if (session.error) return <main className="centered"><ErrorBox error={session.error} onRetry={() => void session.refetch()} /></main>;
  if (session.data!.authenticated) return <Navigate to={returnUrl} replace />;
  if (dev) {
    return (
      <main className="centered">
        {devSignIn.error
          ? <ErrorBox error={devSignIn.error} onRetry={() => startDevSignIn(undefined)} />
          : <Loading text="Logowanie lokalne…" />}
      </main>
    );
  }
  return (
    <main className="centered narrow-page">
      <Page title="Logowanie do InvoiceOS">
        <div className="card">
          <p>Logowanie odbywa się u dostawcy tożsamości z wymaganym uwierzytelnianiem wieloskładnikowym.</p>
          <div className="actions">
            <a className="button primary" href={`/api/auth/login?returnUrl=${encodeURIComponent(returnUrl)}`}>Zaloguj się</a>
          </div>
        </div>
      </Page>
    </main>
  );
}

export function OnboardingPage() {
  const navigate = useNavigate();
  const qc = useQueryClient();
  const plans = useQuery({ queryKey: ["plans"], queryFn: () => call(() => api.GET("/api/plans")) });
  const [name, setName] = useState("");
  const [nip, setNip] = useState("");
  const [demo, setDemo] = useState(true);
  const [plan, setPlan] = useState("BIURO");
  const create = useAction(
    () => call(() => api.POST("/api/offices", { body: { name, nip: nip.trim() || null, demo, planCode: plan } })),
    { success: "Biuro utworzone.", onSuccess: async (r) => { await qc.invalidateQueries({ queryKey: ["me"] }); navigate(`/o/${r.id}/today`); } },
  );
  return (
    <main className="centered narrow-page">
      <Page title="Utwórz biuro" description="Biuro rachunkowe lub dział finansowy — przestrzeń, w której pracujesz z firmami klientów.">
        <form className="card" onSubmit={(e) => { e.preventDefault(); create.mutate(undefined); }}>
          <Field label="Nazwa biura">{(id) => <input id={id} required maxLength={200} value={name} onChange={(e) => setName(e.target.value)} />}</Field>
          <Field label="NIP biura (opcjonalnie)" hint="10 cyfr, bez kresek.">{(id, d) => <input id={id} aria-describedby={d} inputMode="numeric" pattern="\d{10}" value={nip} onChange={(e) => setNip(e.target.value)} />}</Field>
          <div className="field checkbox">
            <label><input type="checkbox" checked={demo} onChange={(e) => setDemo(e.target.checked)} /> Biuro demonstracyjne (wyłącznie dane syntetyczne, symulator KSeF DEMO)</label>
          </div>
          <fieldset className="plans">
            <legend>Plan (okres próbny)</legend>
            {plans.isPending && <Loading />}
            {plans.error && <ErrorBox error={plans.error} />}
            {plans.data?.map((p) => (
              <label key={p.code} className={`plan${plan === p.code ? " selected" : ""}`}>
                <input type="radio" name="plan" value={p.code} checked={plan === p.code} onChange={() => setPlan(p.code)} />
                <strong>{p.name}</strong> — {money(p.monthlyNetPln, "PLN")} netto / mies.
                <span className="muted small"> · do {integer(p.maxActiveCompanies)} firm · {integer(p.includedDocumentsPerMonth)} dokumentów / mies. · {integer(p.maxUsers)} użytkowników</span>
              </label>
            ))}
          </fieldset>
          {create.error && <ErrorBox error={create.error} />}
          <div className="actions"><button type="submit" className="primary" disabled={create.isPending}>Utwórz biuro</button></div>
        </form>
        <p className="muted">Masz zaproszenie? Otwórz link z wiadomości — dołączysz do istniejącego biura.</p>
      </Page>
    </main>
  );
}

export function AcceptInvitePage() {
  const [params] = useSearchParams();
  const navigate = useNavigate();
  const qc = useQueryClient();
  // The link carries the token in the URL fragment, which browsers never send to servers or in Referer headers.
  const token = new URLSearchParams(window.location.hash.slice(1)).get("token") ?? params.get("token") ?? "";
  const accept = useAction(() => call(() => api.POST("/api/invitations/accept", { body: { token } })), {
    success: "Dołączono do biura.",
    onSuccess: async (r) => { await qc.invalidateQueries({ queryKey: ["me"] }); navigate(`/o/${r.id}/today`); },
  });
  return (
    <main className="centered narrow-page">
      <Page title="Zaproszenie do biura">
        {!token ? <ErrorBox error={new Error("Brak tokenu zaproszenia w adresie.")} /> : (
          <div className="card">
            <p>Zaproszenie jest przypisane do adresu e-mail, na który zostało wysłane. Zaloguj się tym adresem, aby je przyjąć.</p>
            {accept.error && <ErrorBox error={accept.error} />}
            <div className="actions"><button type="button" className="primary" onClick={() => accept.mutate(undefined)} disabled={accept.isPending}>Przyjmij zaproszenie</button></div>
          </div>
        )}
      </Page>
    </main>
  );
}

export function CompanyPicker() {
  const { officeId, section } = useParams();
  const companies = useCompanies(officeId!);
  const item = NAV.find((n) => n.path === section && n.scope === "company");
  if (!item) return <NotFound />;
  return (
    <Page title={item.label} description="Ta sekcja dotyczy jednej firmy. Wybierz firmę.">
      {companies.isPending && <Loading />}
      {companies.error && <ErrorBox error={companies.error} onRetry={() => void companies.refetch()} />}
      {companies.data && (companies.data.filter((c) => c.granted).length === 0 ? (
        <Empty title="Brak dostępnych firm" action={<Link className="button" to={`/o/${officeId}/companies`}>Przejdź do firm</Link>}>
          Dodaj firmę albo poproś właściciela biura o nadanie dostępu.
        </Empty>
      ) : (
        <ul className="link-list">
          {companies.data.filter((c) => c.granted).map((c) => (
            <li key={c.id}><Link to={`/o/${officeId}/c/${c.id}/${item.path}`}>{c.name}</Link> <span className="muted">NIP {c.nip}</span></li>
          ))}
        </ul>
      ))}
    </Page>
  );
}

export function NotFound() {
  return (
    <Page title="Nie znaleziono strony">
      <Empty title="Ten adres nie istnieje." action={<Link className="button" to="/">Strona główna</Link>} />
    </Page>
  );
}
