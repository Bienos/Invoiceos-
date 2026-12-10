// Polish labels and tones for server status codes. Unknown codes are shown verbatim (never hidden or guessed).

export type Tone = "ok" | "warn" | "bad" | "info" | "neutral" | "demo";

type Dict = Record<string, readonly [string, Tone]>;

const invoice: Dict = {
  Draft: ["Szkic", "neutral"], Validated: ["Zweryfikowana", "info"], Approved: ["Zatwierdzona", "info"], Queued: ["W kolejce", "info"],
  Submitting: ["Wysyłanie", "info"], SubmittedUnknown: ["Wynik nieznany — uzgadnianie", "warn"], Submitted: ["Wysłana — oczekuje", "info"],
  Accepted: ["Przyjęta w KSeF", "ok"], Rejected: ["Odrzucona", "bad"], Failed: ["Niewysłana (błąd)", "bad"], Cancelled: ["Anulowana", "neutral"],
  OfflineIssued: ["Offline — do wysłania", "warn"],
};
const attempt: Dict = {
  Submitting: ["Wysyłanie", "info"], SubmittedUnknown: ["Wynik nieznany", "warn"], Submitted: ["Wysłana", "info"], Accepted: ["Przyjęta", "ok"],
  Rejected: ["Odrzucona", "bad"], Failed: ["Niewysłana", "bad"], ProvedAbsent: ["Potwierdzono brak w KSeF", "warn"],
};
const review: Dict = {
  OPEN: ["Otwarte", "warn"], IN_REVIEW: ["W przeglądzie", "info"], RESOLVED: ["Rozwiązane", "ok"], ACCEPTED: ["Zaakceptowane", "ok"],
  REOPENED: ["Ponownie otwarte", "warn"], OBSOLETE: ["Nieaktualne", "neutral"],
};
const severity: Dict = { High: ["Wysoka", "bad"], Medium: ["Średnia", "warn"], Low: ["Niska", "info"], Info: ["Informacja", "neutral"] };
// Snapshot coverage is UPPER_SNAKE; finding coverage uses the domain enum names; company coverage summarises sync cursors.
const coverage: Dict = {
  COMPLETE: ["Pełne pokrycie", "ok"], INCOMPLETE: ["Niepełne pokrycie", "warn"], STALE: ["Nieaktualne", "warn"], UNKNOWN: ["Pokrycie nieznane", "neutral"],
  NOT_IN_SCOPE: ["Poza zakresem", "neutral"],
  Complete: ["Pełne pokrycie", "ok"], Incomplete: ["Niepełne pokrycie", "warn"], Stale: ["Nieaktualne", "warn"], Unknown: ["Pokrycie nieznane", "neutral"],
  NotInScope: ["Poza zakresem", "neutral"],
  PARTIAL_UP_TO: ["Kompletne do daty", "info"], NOT_CONNECTED: ["KSeF niepodłączony", "neutral"], NO_ACCESS: ["Brak dostępu", "neutral"],
};
const match: Dict = {
  Unmatched: ["Bez pary", "warn"], MatchedByKsefNumber: ["Para po numerze KSeF", "ok"], MatchedByComposite: ["Para po cechach", "info"],
  Ambiguous: ["Niejednoznaczne", "warn"], Duplicate: ["Duplikat", "warn"],
};
const comparison: Dict = {
  NotCompared: ["Nie porównano", "neutral"], Agree: ["Zgodne", "ok"], AmountDiffers: ["Różne kwoty", "bad"], CurrencyDiffers: ["Różne waluty", "bad"],
  NotComparable: ["Nieporównywalne", "warn"],
};
const posting: Dict = {
  Unknown: ["Stan księgowania nieznany", "neutral"], Buffer: ["W buforze ERP", "warn"], Posted: ["Zaksięgowane", "ok"], NotApplicable: ["Nie dotyczy", "neutral"],
  UNKNOWN: ["Stan księgowania nieznany", "neutral"], BUFFER: ["W buforze ERP", "warn"], POSTED: ["Zaksięgowane", "ok"],
};
const gross: Dict = {
  PRESENT: ["Podana", "ok"], MISSING: ["Brak kwoty", "warn"], INVALID: ["Nieprawidłowa", "bad"], DERIVED: ["Wyliczona ze źródła", "info"], NOT_APPLICABLE: ["Nie dotyczy", "neutral"],
};
const connection: Dict = {
  PENDING: ["Oczekuje na poświadczenie", "warn"], ACTIVE: ["Aktywne", "ok"], EXPIRED: ["Wygasło", "bad"], REVOKED: ["Odwołane", "neutral"],
  ERROR: ["Błąd", "bad"], UNSUPPORTED: ["Nieobsługiwane", "neutral"],
};
const exportRun: Dict = {
  REQUESTED: ["Zlecony", "info"], PROCESSING: ["Przetwarzanie", "info"], DOWNLOADED: ["Pobrany", "info"], PERSISTED: ["Zapisany", "ok"],
  FAILED: ["Błąd", "bad"], UNKNOWN: ["Nieznany", "warn"],
};
const job: Dict = {
  QUEUED: ["W kolejce", "info"], RUNNING: ["W toku", "info"], COMPLETED: ["Zakończony", "ok"], COMPLETED_WITH_REJECTIONS: ["Zakończony z odrzuceniami", "warn"],
  FAILED: ["Błąd", "bad"], READY: ["Gotowy", "ok"], EXPIRED: ["Wygasł", "neutral"],
};
const bankMatch: Dict = {
  UNMATCHED: ["Nierozliczona", "neutral"], PROPOSED: ["Propozycja", "info"], NEEDS_REVIEW: ["Do przeglądu", "warn"], CONFIRMED: ["Potwierdzona", "ok"],
  REJECTED: ["Odrzucona", "neutral"], NO_CANDIDATE: ["Brak kandydata", "neutral"],
};
const proposal: Dict = {
  NEEDS_REVIEW: ["Do przeglądu", "warn"], APPROVED: ["Zatwierdzona", "info"], AUTO_APPROVED: ["Zatwierdzona automatycznie", "info"], REJECTED: ["Odrzucona", "neutral"],
  EXPORTED: ["Wyeksportowana do bufora ERP", "info"], POSTING_CONFIRMED: ["Zaksięgowanie potwierdzone", "ok"], POSTING_REJECTED: ["Odrzucona przez ERP", "bad"],
  SUPERSEDED: ["Zastąpiona", "neutral"],
};
const ruleSet: Dict = {
  DRAFT: ["Szkic", "neutral"], PENDING_APPROVAL: ["Czeka na zatwierdzenie", "warn"], APPROVED: ["Zatwierdzony", "info"], ACTIVE: ["Aktywny", "ok"],
  SHADOW: ["Tryb cienia", "info"], RETIRED: ["Wycofany", "neutral"], REJECTED: ["Odrzucony", "bad"],
};
const approval: Dict = {
  PENDING: ["Oczekuje", "warn"], APPROVED: ["Zatwierdzone", "ok"], REJECTED: ["Odrzucone", "bad"], STALE: ["Nieaktualne (zmiana treści)", "neutral"],
  CANCELLED: ["Anulowane", "neutral"],
};
const readiness: Dict = {
  READY: ["Gotowe do zamknięcia", "ok"], NOT_READY: ["Niegotowe", "bad"], UNKNOWN: ["Nie da się ocenić", "warn"],
  OK: ["OK", "ok"], WARNING: ["Ostrzeżenie", "warn"], BLOCKER: ["Blokuje", "bad"],
};
const subscription: Dict = {
  Trialing: ["Okres próbny", "info"], Active: ["Aktywna", "ok"], PastDue: ["Zaległa płatność", "bad"], Canceled: ["Anulowana", "neutral"], Expired: ["Wygasła", "bad"],
};
const env: Dict = { DEMO: ["DEMO (symulator)", "demo"], TEST: ["KSeF TEST", "info"], PROD: ["KSeF produkcja", "warn"] };
const findingCode: Dict = {
  POSSIBLE_DUPLICATE: ["Możliwy duplikat", "warn"], AMBIGUOUS: ["Niejednoznaczne dopasowanie", "warn"], CURRENCY_MISMATCH: ["Różna waluta", "bad"],
  AMOUNT_MISMATCH: ["Różnica kwot", "bad"], MISSING_IN_ERP: ["Brak w ERP", "bad"], NOT_FOUND_IN_KSEF: ["Brak w KSeF", "warn"],
  COVERAGE_INCOMPLETE: ["Niepełne pokrycie źródła", "warn"], NOT_POSTED_IN_ERP: ["Niezaksięgowane w ERP", "warn"], CORRECTION_UNLINKED: ["Korekta bez powiązania", "warn"],
  OUT_OF_SCOPE: ["Poza zakresem KSeF", "neutral"], MATCHED_COMPOSITE: ["Dopasowane po cechach", "info"], MATCHED_EXACT: ["Dopasowane po numerze KSeF", "ok"],
};
const findingReason: Dict = {
  COMPOSITE_IDENTITY_AGREES: ["Zgodne NIP, numer, data i kwota", "info"], CURRENCY_MISSING: ["Brak waluty w źródle", "warn"],
  DECLARED_OUTSIDE_KSEF: ["Zadeklarowane jako poza KSeF", "neutral"], DIFFERENT_CURRENCY_NO_CONVERSION: ["Różne waluty — bez przeliczania", "bad"],
  DUPLICATE_BOTH_SIDES: ["Duplikaty po obu stronach", "warn"], DUPLICATE_ERP_RECORDS: ["Zdublowane rekordy ERP", "warn"],
  DUPLICATE_KSEF_OBSERVATIONS: ["Zdublowane obserwacje KSeF", "warn"], ERP_RECORD_NOT_POSTED: ["Rekord ERP w buforze", "warn"],
  GROSS_DIFFERS: ["Różna kwota brutto", "bad"], GROSS_MISSING: ["Brak kwoty brutto", "warn"], KSEF_NUMBER_MISSING: ["Brak numeru KSeF", "warn"],
  MULTIPLE_COMPOSITE_CANDIDATES: ["Kilku kandydatów", "warn"], NOT_IN_COMPLETE_ERP_SNAPSHOT: ["Brak w kompletnym zrzucie ERP", "bad"],
  NOT_IN_COVERED_KSEF_SNAPSHOT: ["Brak w pokrytym okresie KSeF", "warn"], ORIGINAL_NOT_IN_SNAPSHOT: ["Faktury pierwotnej nie ma w zrzucie", "warn"],
  OUTSIDE_ERP_SNAPSHOT_SCOPE: ["Poza zakresem zrzutu ERP", "neutral"], OUTSIDE_KSEF_SNAPSHOT_SCOPE: ["Poza zakresem zrzutu KSeF", "neutral"],
  REFERENCE_CURRENCY_GROSS_AGREE: ["Zgodne kwoty w walucie", "info"], NO_ACTION_REQUIRED: ["Nie wymaga działania", "ok"],
  AUTO_EVIDENCE_AGREES: ["Dowody zgodne — zamknięte automatycznie", "ok"],
};
const findingEvent: Dict = {
  CREATED: ["Utworzono", "info"], ASSIGNED: ["Przypisano", "info"], UNASSIGNED: ["Usunięto przypisanie", "neutral"], COMMENT: ["Komentarz", "neutral"],
  STATUS: ["Zmiana statusu", "info"], REOPENED_EVIDENCE_CHANGED: ["Ponowne otwarcie — zmiana dowodów", "warn"], EVIDENCE_UPDATED: ["Aktualizacja dowodów", "info"],
  OBSOLETED: ["Nieaktualne (nie występuje w nowym uzgodnieniu)", "neutral"], BULK: ["Akcja zbiorcza", "info"],
};
const dicts = {
  invoice, attempt, review, severity, coverage, connection, exportRun, job, bankMatch, proposal, ruleSet, approval, readiness, subscription, env, findingCode, findingReason, findingEvent, match, comparison, posting, gross,
} as const;

export type LabelKind = keyof typeof dicts;

export function label(kind: LabelKind, code: string | null | undefined): [string, Tone] {
  if (code === null || code === undefined || code === "") return ["brak", "neutral"];
  return (dicts[kind][code] as [string, Tone] | undefined) ?? [code, "neutral"];
}

export const roleLabels: Record<string, string> = {
  Owner: "Właściciel", Accountant: "Księgowy", Reviewer: "Weryfikator", ReadOnly: "Tylko odczyt", SecurityAdmin: "Administrator bezpieczeństwa",
  BillingAdmin: "Administrator rozliczeń",
};

export const sourceLabels: Record<string, string> = {
  KSEF: "KSeF", MANUAL_XML: "Plik XML", ERP: "ERP", BANK: "Bank", BILLING: "Fakturowanie",
};

export const directionLabels: Record<string, string> = {
  INCOMING: "Zakup", OUTGOING: "Sprzedaż", THIRD_PARTY: "Podmiot trzeci", UNKNOWN: "Nieznany",
};

/** Permission bits (must match InvoiceOS.Domain.Security.Permission). */
export const Permissions = {
  DocumentsRead: 1 << 0, DocumentsImport: 1 << 1, DocumentsExport: 1 << 2, FindingsReview: 1 << 3, ReconciliationRun: 1 << 4, RulesEdit: 1 << 5,
  RulesApprove: 1 << 6, PostingsApprove: 1 << 7, InvoicesEdit: 1 << 8, InvoicesApprove: 1 << 9, ConnectionsManage: 1 << 10, CompanySettings: 1 << 11,
  BankImport: 1 << 12, AiUse: 1 << 13,
} as const;

export type PermissionName = keyof typeof Permissions;

export const permissionLabels: Record<PermissionName, string> = {
  DocumentsRead: "Odczyt dokumentów", DocumentsImport: "Import dokumentów", DocumentsExport: "Eksport danych", FindingsReview: "Przegląd wyjątków",
  ReconciliationRun: "Uruchamianie uzgodnień", RulesEdit: "Edycja reguł", RulesApprove: "Zatwierdzanie reguł", PostingsApprove: "Zatwierdzanie dekretacji",
  InvoicesEdit: "Wystawianie faktur", InvoicesApprove: "Zatwierdzanie faktur", ConnectionsManage: "Zarządzanie połączeniami", CompanySettings: "Ustawienia firmy",
  BankImport: "Import wyciągów", AiUse: "Sugestie AI",
};

/** Same ceiling as the server (RolePermissions.CompanyCeiling); the server enforces it regardless. */
export const allCompanyPermissions = Object.values(Permissions).reduce((a, b) => a | b, 0);

export function has(mask: number, p: PermissionName): boolean {
  return (mask & Permissions[p]) !== 0;
}

export const resolutionReasons: [string, string][] = [
  ["CORRECTED_IN_ERP", "Poprawione w ERP"],
  ["CORRECTED_IN_KSEF", "Poprawione w KSeF (korekta)"],
  ["TIMING_DIFFERENCE", "Różnica czasowa (wyjaśni się w kolejnym okresie)"],
  ["DUPLICATE_CONFIRMED_HANDLED", "Duplikat potwierdzony i obsłużony"],
  ["OUT_OF_SCOPE_CONFIRMED", "Potwierdzono: poza zakresem KSeF"],
  ["COVERAGE_GAP_ACKNOWLEDGED", "Znana luka w pokryciu źródła"],
  ["CLIENT_CONFIRMED", "Potwierdzone przez klienta"],
  ["NOT_AN_ISSUE", "To nie jest problem"],
  ["OTHER", "Inny powód (wymaga komentarza)"],
];

export const statusFilters: [string, string][] = [
  ["", "Wszystkie aktywne"], ["OPEN", "Otwarte"], ["IN_REVIEW", "W przeglądzie"], ["REOPENED", "Ponownie otwarte"],
];

/** Polish text for a resolution or system reason code; unknown codes are shown verbatim. */
export function reasonText(code: string | null | undefined): string {
  if (!code) return "—";
  return resolutionReasons.find(([k]) => k === code)?.[1] ?? label("findingReason", code)[0];
}

/** VAT rate codes of the server's tax rule set PL-VAT-2026.1. Unsupported codes are shown but cannot be selected. */
export const vatRates: { code: string; label: string; supported: boolean; note?: string }[] = [
  { code: "23", label: "23%", supported: true }, { code: "8", label: "8%", supported: true }, { code: "5", label: "5%", supported: true },
  { code: "0 KR", label: "0% (kraj)", supported: true }, { code: "zw", label: "zw (zwolnione — wymaga podstawy prawnej)", supported: true },
  { code: "0 WDT", label: "0% WDT", supported: false, note: "nieobsługiwane" }, { code: "0 EX", label: "0% eksport", supported: false, note: "nieobsługiwane" },
  { code: "oo", label: "odwrotne obciążenie", supported: false, note: "nieobsługiwane" }, { code: "np I", label: "np I", supported: false, note: "nieobsługiwane" },
  { code: "np II", label: "np II", supported: false, note: "nieobsługiwane" },
];

export const issuanceModes: [string, string][] = [
  ["Online", "Online (wysyłka do KSeF)"], ["Offline24", "Offline24 (wysyłka do końca następnego dnia roboczego)"],
  ["OfflineUnavailability", "Niedostępność KSeF (ogłoszona)"], ["Emergency", "Tryb awaryjny (ogłoszony)"],
];

const allBits = Object.values(Permissions).reduce((a, b) => a | b, 0);
/** Maximum company permissions per office role (mirrors RolePermissions.CompanyCeiling on the server, which enforces it). */
export const roleCeiling: Record<string, number> = {
  Owner: allBits,
  Accountant: allBits & ~Permissions.ConnectionsManage,
  Reviewer: Permissions.DocumentsRead | Permissions.DocumentsExport | Permissions.FindingsReview | Permissions.RulesApprove | Permissions.PostingsApprove | Permissions.InvoicesApprove,
  ReadOnly: Permissions.DocumentsRead,
  SecurityAdmin: 0,
  BillingAdmin: 0,
};

/** Entitlement decision codes from the server (SubscriptionDto.writesReason). */
export const entitlementReasons: Record<string, string> = {
  OK: "Zapisy dozwolone", ALWAYS_ALLOWED: "Dozwolone",
  SUBSCRIPTION_NOT_ACTIVE: "Subskrypcja nie jest aktywna (zakończył się okres próbny lub opłacony okres)",
  PLAN_EXCLUDES_AUTOMATION: "Plan nie obejmuje automatyzacji", PLAN_EXCLUDES_BILLING: "Plan nie obejmuje fakturowania",
  PLAN_COMPANY_LIMIT: "Osiągnięto limit aktywnych firm w planie",
  PLAN_DOCUMENT_LIMIT: "Import przekroczyłby miesięczny limit dokumentów planu (z tolerancją); plik nie został zaimportowany. Synchronizacja z KSeF działa dalej",
  PLAN_USER_LIMIT: "Osiągnięto limit użytkowników w planie (otwarte zaproszenia też zajmują miejsce)",
};
export const entitlementText = (code: string) => entitlementReasons[code] ?? code;

/** Monthly document allowance level (server: DocumentAllowance.Level). */
export function documentVolumeText(level: string, cap: number): string | null {
  switch (level) {
    case "NEAR_LIMIT": return "Wykorzystano ponad 80% dokumentów zawartych w planie na ten miesiąc.";
    case "OVER_ALLOWANCE": return `Przekroczono liczbę dokumentów zawartych w planie. Importy plików są przyjmowane do ${cap.toLocaleString("pl-PL")} dokumentów w miesiącu; synchronizacja z KSeF nie jest ograniczana.`;
    case "IMPORTS_BLOCKED": return `Osiągnięto miesięczny limit ${cap.toLocaleString("pl-PL")} dokumentów — importy plików XML i ERP są wstrzymane do następnego miesiąca lub zmiany planu. Synchronizacja z KSeF działa dalej.`;
    default: return null;
  }
}
