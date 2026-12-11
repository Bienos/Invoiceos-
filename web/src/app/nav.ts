export interface NavItem {
  key: string;
  label: string;
  /** Second key after "g". */
  hotkey: string;
  scope: "office" | "company";
  path: string;
}

export const NAV: NavItem[] = [
  { key: "today", label: "Dziś", hotkey: "t", scope: "office", path: "today" },
  { key: "exceptions", label: "Wyjątki", hotkey: "e", scope: "office", path: "exceptions" },
  { key: "companies", label: "Firmy", hotkey: "c", scope: "office", path: "companies" },
  { key: "documents", label: "Dokumenty", hotkey: "d", scope: "company", path: "documents" },
  { key: "reconciliation", label: "Uzgodnienia", hotkey: "r", scope: "company", path: "reconciliation" },
  { key: "accounting", label: "Księgowość", hotkey: "k", scope: "company", path: "accounting" },
  { key: "billing", label: "Fakturowanie", hotkey: "b", scope: "company", path: "billing" },
  { key: "automations", label: "Automatyzacje", hotkey: "u", scope: "company", path: "automations" },
  { key: "integrations", label: "Integracje", hotkey: "i", scope: "company", path: "integrations" },
  { key: "month-end", label: "Zamknięcie miesiąca", hotkey: "m", scope: "company", path: "month-end" },
  { key: "audit", label: "Audyt", hotkey: "a", scope: "office", path: "audit" },
  { key: "security", label: "Bezpieczeństwo", hotkey: "s", scope: "office", path: "security" },
  { key: "plans", label: "Plany", hotkey: "p", scope: "office", path: "plans" },
  { key: "support", label: "Pomoc", hotkey: "h", scope: "office", path: "support" },
];

export function hrefFor(item: NavItem, officeId: string, companyId: string | null): string {
  if (item.scope === "office") return `/o/${officeId}/${item.path}`;
  return companyId ? `/o/${officeId}/c/${companyId}/${item.path}` : `/o/${officeId}/go/${item.path}`;
}
