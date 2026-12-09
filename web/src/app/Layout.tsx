import { useEffect, useRef, useState } from "react";
import { NavLink, Outlet, useLocation, useNavigate, useParams } from "react-router";
import { useQueryClient } from "@tanstack/react-query";
import { api, call, refreshCsrf } from "../api/client";
import { DemoTag, Dialog, ErrorBox, Loading, Tag } from "../components/ui";
import { NAV, hrefFor } from "./nav";
import { lastCompany, rememberCompany, useCompanies, useMe, useSession } from "./data";
import { roleLabels } from "../lib/labels";

function isTyping(t: EventTarget | null) {
  const el = t as HTMLElement | null;
  return !!el && (el.isContentEditable || ["INPUT", "TEXTAREA", "SELECT"].includes(el.tagName));
}

/** Global keyboard shortcuts: "g" + letter navigates, "/" focuses the page search, "?" shows help. */
function useShortcuts(officeId: string, companyId: string | null, openHelp: () => void) {
  const navigate = useNavigate();
  const pending = useRef<number | null>(null);
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.ctrlKey || e.metaKey || e.altKey || isTyping(e.target) || document.querySelector("dialog[open]")) return;
      if (pending.current !== null) {
        window.clearTimeout(pending.current);
        pending.current = null;
        const item = NAV.find((n) => n.hotkey === e.key.toLowerCase());
        if (item) {
          e.preventDefault();
          navigate(hrefFor(item, officeId, companyId));
        }
        return;
      }
      if (e.key === "g") {
        pending.current = window.setTimeout(() => { pending.current = null; }, 1200);
      } else if (e.key === "/") {
        const s = document.querySelector<HTMLInputElement>("[data-search]");
        if (s) { e.preventDefault(); s.focus(); }
      } else if (e.key === "?") {
        e.preventDefault();
        openHelp();
      }
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [navigate, officeId, companyId, openHelp]);
}

export function Layout() {
  const { officeId, companyId } = useParams();
  const me = useMe();
  const session = useSession();
  const companies = useCompanies(officeId!);
  const navigate = useNavigate();
  const location = useLocation();
  const qc = useQueryClient();
  const [help, setHelp] = useState(false);
  // The mobile menu is open only for the path it was opened on, so navigating closes it without an effect.
  const [menuPath, setMenuPath] = useState<string | null>(null);
  const menuOpen = menuPath === location.pathname;

  const office = me.data?.offices.find((o) => o.id === officeId);
  const granted = (companies.data ?? []).filter((c) => c.granted);
  const effectiveCompany = companyId ?? lastCompany(officeId!) ?? (granted.length === 1 ? granted[0]!.id : null);
  useEffect(() => { if (companyId) rememberCompany(officeId!, companyId); }, [officeId, companyId]);
  useShortcuts(officeId!, effectiveCompany && granted.some((c) => c.id === effectiveCompany) ? effectiveCompany : null, () => setHelp(true));

  if (me.isPending) return <Loading />;
  if (me.error) return <ErrorBox error={me.error} onRetry={() => void me.refetch()} />;
  if (!office) {
    return (
      <main className="centered">
        <ErrorBox error={new Error("Nie masz dostępu do tego biura.")} />
        <button type="button" onClick={() => navigate("/")}>Przejdź do swoich biur</button>
      </main>
    );
  }

  const section = location.pathname.split("/").filter(Boolean).slice(companyId ? 4 : 2)[0];
  const logout = async (everywhere = false) => {
    if (everywhere && !window.confirm("Zakończyć wszystkie sesje tego konta na wszystkich urządzeniach?")) return;
    if (everywhere) await call(() => api.POST("/api/auth/logout-all"));
    else await call(() => api.POST("/api/auth/logout"));
    await refreshCsrf().catch(() => undefined);
    qc.clear();
    navigate("/login");
  };

  return (
    <div className="shell">
      <a className="skip" href="#main">Przejdź do treści</a>
      <header className="topbar">
        <button type="button" className="ghost menu-toggle" aria-expanded={menuOpen} aria-controls="sidenav" onClick={() => setMenuPath(menuOpen ? null : location.pathname)}>
          Menu
        </button>
        <span className="brand">InvoiceOS</span>
        <label className="switcher">
          <span className="sr-only">Biuro</span>
          <select value={officeId} onChange={(e) => navigate(`/o/${e.target.value}/today`)}>
            {me.data!.offices.map((o) => (
              <option key={o.id} value={o.id}>{o.name}{o.isDemo ? " (DEMO)" : ""}</option>
            ))}
          </select>
        </label>
        {office.isDemo && <DemoTag />}
        {office.killSwitch && <Tag tone="bad" title="Wyłącznik awaryjny biura blokuje zapisy">Zapisy wstrzymane</Tag>}
        <label className="switcher">
          <span className="sr-only">Firma</span>
          <select
            value={companyId ?? ""}
            onChange={(e) => {
              const id = e.target.value;
              if (!id) return;
              const target = NAV.find((n) => n.key === section && n.scope === "company") ?? NAV.find((n) => n.key === "documents")!;
              navigate(hrefFor(target, officeId!, id));
            }}
          >
            <option value="">{granted.length ? "— wybierz firmę —" : "Brak firm"}</option>
            {granted.map((c) => (
              <option key={c.id} value={c.id}>{c.name}{c.isDemo ? " (DEMO)" : ""}</option>
            ))}
          </select>
        </label>
        <span className="spacer" />
        <button type="button" className="ghost" onClick={() => setHelp(true)} aria-keyshortcuts="?">Skróty</button>
        <span className="user" title={me.data!.email}>
          {me.data!.displayName} · {roleLabels[office.role] ?? office.role}
          {session.data && !session.data.mfa && session.data.mode !== "Dev" && <Tag tone="warn">bez MFA</Tag>}
          {session.data?.mode === "Dev" && <Tag tone="demo" title="Logowanie deweloperskie — tylko środowisko lokalne">DEV</Tag>}
        </span>
        <button type="button" className="ghost" onClick={() => void logout()}>Wyloguj</button>
        <button type="button" className="ghost" onClick={() => void logout(true)} title="Kończy sesje na wszystkich urządzeniach">Wyloguj wszędzie</button>
      </header>
      <nav id="sidenav" className={`sidenav${menuOpen ? " open" : ""}`} aria-label="Sekcje">
        <ul>
          {NAV.map((n) => (
            <li key={n.key}>
              <NavLink to={hrefFor(n, officeId!, n.scope === "company" ? (companyId ?? effectiveCompany) : null)} aria-keyshortcuts={`g ${n.hotkey}`}
                className={() => (section === n.key || (n.scope === "company" && section === "go" && location.pathname.endsWith(n.path)) ? "active" : undefined)}>
                {n.label}
                <kbd aria-hidden="true">g {n.hotkey}</kbd>
              </NavLink>
            </li>
          ))}
        </ul>
      </nav>
      <main id="main" className="main">
        <Outlet />
      </main>
      <Dialog open={help} title="Skróty klawiaturowe" onClose={() => setHelp(false)}>
        <table className="compact">
          <caption className="sr-only">Skróty klawiaturowe</caption>
          <tbody>
            {NAV.map((n) => (
              <tr key={n.key}><td><kbd>g</kbd> <kbd>{n.hotkey}</kbd></td><td>{n.label}</td></tr>
            ))}
            <tr><td><kbd>/</kbd></td><td>Szukaj na stronie</td></tr>
            <tr><td><kbd>↑</kbd> <kbd>↓</kbd></td><td>Poruszanie się po wierszach tabeli</td></tr>
            <tr><td><kbd>Enter</kbd></td><td>Otwórz wiersz</td></tr>
            <tr><td><kbd>Spacja</kbd></td><td>Zaznacz wiersz (tam, gdzie dostępne są akcje zbiorcze)</td></tr>
            <tr><td><kbd>?</kbd></td><td>Ta pomoc</td></tr>
          </tbody>
        </table>
      </Dialog>
    </div>
  );
}
