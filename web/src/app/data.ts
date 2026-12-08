import { useQuery } from "@tanstack/react-query";
import { useParams } from "react-router";
import { api, call } from "../api/client";

export function useSession() {
  return useQuery({ queryKey: ["session"], queryFn: () => call(() => api.GET("/api/auth/session")), staleTime: 60_000 });
}

export function useMe(enabled = true) {
  return useQuery({ queryKey: ["me"], queryFn: () => call(() => api.GET("/api/me")), enabled, staleTime: 60_000 });
}

export function useCapabilities() {
  return useQuery({ queryKey: ["capabilities"], queryFn: () => call(() => api.GET("/api/system/capabilities")), staleTime: 300_000 });
}

export function useCompanies(officeId: string) {
  return useQuery({
    queryKey: ["o", officeId, "companies"],
    queryFn: () => call(() => api.GET("/api/o/{officeId}/companies", { params: { path: { officeId } } })),
    staleTime: 30_000,
  });
}

/** Route scope: office always; company for company-scoped sections. */
export function useScope() {
  const { officeId, companyId } = useParams();
  return { officeId: officeId!, companyId };
}

export function useCompanyScope() {
  const { officeId, companyId } = useParams();
  return { officeId: officeId!, companyId: companyId! };
}

export function useCompany() {
  const { officeId, companyId } = useCompanyScope();
  const q = useCompanies(officeId);
  return { ...q, company: q.data?.find((c) => c.id === companyId) };
}

const LAST = "invoiceos.lastCompany.";

export function rememberCompany(officeId: string, companyId: string) {
  try { sessionStorage.setItem(LAST + officeId, companyId); } catch { /* storage unavailable */ }
}

export function lastCompany(officeId: string): string | null {
  try { return sessionStorage.getItem(LAST + officeId); } catch { return null; }
}
