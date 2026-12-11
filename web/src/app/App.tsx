import { lazy, Suspense, type ReactNode } from "react";
import { Navigate, Outlet, Route, Routes, useLocation, useParams } from "react-router";
import { ErrorBox, Loading } from "../components/ui";
import { Layout } from "./Layout";
import { useCompany, useMe, useSession } from "./data";
import { LoginPage, OnboardingPage, AcceptInvitePage, CompanyPicker, NotFound } from "../pages/Entry";

const TodayPage = lazy(() => import("../pages/Today"));
const ExceptionsPage = lazy(() => import("../pages/Exceptions"));
const FindingPage = lazy(() => import("../pages/Finding"));
const VisualizationPage = lazy(() => import("../pages/Visualization"));
const CompaniesPage = lazy(() => import("../pages/Companies"));
const DocumentsPage = lazy(() => import("../pages/Documents"));
const DocumentPage = lazy(() => import("../pages/Document"));
const ReconciliationPage = lazy(() => import("../pages/Reconciliation"));
const AccountingPage = lazy(() => import("../pages/Accounting"));
const BillingPage = lazy(() => import("../pages/Billing"));
const InvoicePage = lazy(() => import("../pages/Invoice"));
const InvoiceEditorPage = lazy(() => import("../pages/InvoiceEditor"));
const AutomationsPage = lazy(() => import("../pages/Automations"));
const IntegrationsPage = lazy(() => import("../pages/Integrations"));
const MonthEndPage = lazy(() => import("../pages/MonthEnd"));
const AuditPage = lazy(() => import("../pages/Audit"));
const SecurityPage = lazy(() => import("../pages/Security"));
const PlansPage = lazy(() => import("../pages/Plans"));
const SupportPage = lazy(() => import("../pages/Support"));
const CompanySettingsPage = lazy(() => import("../pages/CompanySettings"));

function RequireAuth() {
  const session = useSession();
  const location = useLocation();
  if (session.isPending) return <Loading text="Sprawdzanie sesji…" />;
  if (session.error) return <main className="centered"><ErrorBox error={session.error} onRetry={() => void session.refetch()} /></main>;
  if (!session.data!.authenticated) return <Navigate to={`/login?returnUrl=${encodeURIComponent(location.pathname + location.search)}`} replace />;
  return <Outlet />;
}

function Home() {
  const me = useMe();
  if (me.isPending) return <Loading />;
  if (me.error) return <main className="centered"><ErrorBox error={me.error} onRetry={() => void me.refetch()} /></main>;
  const first = me.data!.offices[0];
  return first ? <Navigate to={`/o/${first.id}/today`} replace /> : <Navigate to="/onboarding" replace />;
}

/** Company-scoped routes: the company must exist in this office and be granted to the user (the API enforces this independently). */
function CompanyGate() {
  const { company, isPending, error, refetch } = useCompany();
  const { officeId } = useParams();
  if (isPending) return <Loading />;
  if (error) return <ErrorBox error={error} onRetry={() => void refetch()} />;
  if (!company || !company.granted)
    return <ErrorBox error={new Error("Firma nie istnieje w tym biurze albo nie masz do niej dostępu.")} onRetry={() => window.location.assign(`/o/${officeId}/companies`)} />;
  return <Outlet />;
}

function S({ children }: { children: ReactNode }) {
  return <Suspense fallback={<Loading />}>{children}</Suspense>;
}

export function App() {
  return (
    <Routes>
      <Route path="/login" element={<LoginPage />} />
      <Route element={<RequireAuth />}>
        <Route path="/" element={<Home />} />
        <Route path="/onboarding" element={<OnboardingPage />} />
        <Route path="/invite" element={<AcceptInvitePage />} />
        <Route path="/o/:officeId" element={<Layout />}>
          <Route index element={<Navigate to="today" replace />} />
          <Route path="today" element={<S><TodayPage /></S>} />
          <Route path="exceptions" element={<S><ExceptionsPage /></S>} />
          <Route path="exceptions/:companyId/:findingId" element={<S><FindingPage /></S>} />
          <Route path="companies" element={<S><CompaniesPage /></S>} />
          <Route path="audit" element={<S><AuditPage /></S>} />
          <Route path="security" element={<S><SecurityPage /></S>} />
          <Route path="plans" element={<S><PlansPage /></S>} />
          <Route path="support" element={<S><SupportPage /></S>} />
          <Route path="go/:section" element={<CompanyPicker />} />
          <Route path="c/:companyId" element={<CompanyGate />}>
            <Route index element={<Navigate to="documents" replace />} />
            <Route path="documents" element={<S><DocumentsPage /></S>} />
            <Route path="documents/:documentId" element={<S><DocumentPage /></S>} />
            <Route path="documents/:documentId/visualization" element={<S><VisualizationPage /></S>} />
            <Route path="reconciliation" element={<S><ReconciliationPage /></S>} />
            <Route path="accounting" element={<S><AccountingPage /></S>} />
            <Route path="billing" element={<S><BillingPage /></S>} />
            <Route path="billing/new" element={<S><InvoiceEditorPage /></S>} />
            <Route path="billing/:invoiceId" element={<S><InvoicePage /></S>} />
            <Route path="billing/:invoiceId/edit" element={<S><InvoiceEditorPage /></S>} />
            <Route path="automations" element={<S><AutomationsPage /></S>} />
            <Route path="integrations" element={<S><IntegrationsPage /></S>} />
            <Route path="month-end" element={<S><MonthEndPage /></S>} />
            <Route path="settings" element={<S><CompanySettingsPage /></S>} />
          </Route>
          <Route path="*" element={<NotFound />} />
        </Route>
      </Route>
      <Route path="*" element={<NotFound />} />
    </Routes>
  );
}
