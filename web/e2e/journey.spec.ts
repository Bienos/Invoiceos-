import { writeFileSync, mkdirSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { test, expect, type BrowserContext, type Page } from "@playwright/test";
import { freshTotp } from "./support/totp";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { addAmounts, amountText, buildErpPackage, syntheticNip, type ErpRow } from "./support/erp";
import { a11yFindings, checkA11y, watchCsp } from "./support/guards";

/**
 * Drop One core journey against the local Docker Compose stack, DEMO/synthetic data only:
 * auth (Keycloak password + TOTP) → office + DEMO company → DEMO KSeF connection + sync → neutral ERP import →
 * reconciliation, finding review, month-end readiness → audit log, with axe checks and CSP monitoring throughout.
 * Needs the OIDC stack (the default local stack signs in without Keycloak):
 *   INVOICEOS_AUTH_MODE=Oidc COMPOSE_PROFILES=oidc docker compose -f infra/local/compose.yaml up --build
 */

const OWNER = { email: "wlasciciel@example.test", totpSecret: "synthetic-totp-owner-0001" };
const REVIEWER = { email: "weryfikator@example.test", totpSecret: "synthetic-totp-reviewer-001" };
const PASSWORD = "Synthetic-Local-Only-1!";
const RUN = `${Date.now().toString(36).toUpperCase()}`;
const COMPANY_NAME = `Firma DEMO E2E ${RUN}`;
const UUID = "[0-9a-f-]{36}";

test.describe.configure({ mode: "serial" });

let context: BrowserContext;
let page: Page;
let csp: ReturnType<typeof watchCsp>;
let officeId = "";
let companyId = "";
let period = { from: "", to: "" };
let erpRows: ErpRow[] = [];
/** A synced DEMO invoice that the synthetic bank statement in step 5b pays. */
let paidInvoice = { invoiceNumber: "", gross: "", currency: "", issueDate: "" };

const nav = (name: string) => page.getByRole("navigation", { name: "Sekcje" }).getByRole("link", { name, exact: true });
const toast = () => page.locator(".toasts[role=status]");

/** Password + TOTP at the local Keycloak, starting from the app's login page. */
async function keycloakLogin(p: Page, user: { email: string; totpSecret: string }) {
  await p.getByRole("link", { name: "Zaloguj się" }).click();
  await p.waitForURL((u) => u.host === "localhost:8081" && u.pathname.startsWith("/realms/invoiceos-local/"));
  await p.locator("#username").fill(user.email);
  await p.locator("#password").fill(PASSWORD);
  await p.locator("#kc-login").click();
  const otp = p.locator("#otp");
  await expect(otp, "Keycloak should ask for the TOTP code after the password").toBeVisible();
  // Wait for a fresh 30 s window: a code is single-use per window and failures trigger brute-force lockout.
  await otp.fill(await freshTotp(user.totpSecret));
  await p.locator("#kc-login").click();
}

/** Signs a second user in within its own browser context and waits until the app has loaded. */
async function signIn(p: Page, user: { email: string; totpSecret: string }) {
  await p.goto("/login");
  await keycloakLogin(p, user);
  await p.waitForURL((u) => u.host !== "localhost:8081" && !u.pathname.startsWith("/login") && !u.pathname.startsWith("/api/"), { timeout: 30_000 });
}

async function reload() {
  await csp.collectDomViolations();
  await page.reload();
}

test.beforeAll(async ({ browser }) => {
  context = await browser.newContext();
  page = await context.newPage();
  csp = watchCsp(page);
  const { mode } = await (await page.request.get("/api/auth/session")).json();
  if (mode !== "Oidc")
    throw new Error(`This journey signs in through Keycloak, but the server runs Auth mode "${mode}". ` +
      "Start the stack with INVOICEOS_AUTH_MODE=Oidc COMPOSE_PROFILES=oidc.");
});

test.afterAll(async () => {
  await csp?.collectDomViolations();
  const out = resolve(dirname(new URL(import.meta.url).pathname), "../test-results/e2e-a11y.json");
  mkdirSync(dirname(out), { recursive: true });
  writeFileSync(out, JSON.stringify({ axe: a11yFindings, cspConsole: csp?.cspConsole, otherConsoleErrors: csp?.otherConsoleErrors }, null, 2));
  const lines = a11yFindings.map((f) => `  [${f.impact}] ${f.page} (${f.url}) ${f.rule}: ${f.help} — ${f.nodes} node(s): ${f.targets.join(" | ")}`);
  process.stdout.write(`\naxe violations (all impacts): ${a11yFindings.length}\n${lines.join("\n")}\n`);
  if (csp?.otherConsoleErrors.length) process.stdout.write(`non-CSP console errors:\n${csp.otherConsoleErrors.map((e) => `  ${e.url}: ${e.text}`).join("\n")}\n`);
  await context?.close();
});

test("1. auth: unauthenticated app redirects to login; owner signs in with password + TOTP; session reports MFA", async ({ baseURL }, testInfo) => {
  const anon = await page.request.get("/api/auth/session");
  expect(await anon.json()).toMatchObject({ authenticated: false, mfa: false });
  expect((await page.request.get("/api/me")).status()).toBe(401);

  await page.goto("/o/00000000-0000-0000-0000-000000000000/today");
  await expect(page).toHaveURL(/\/login\?returnUrl=%2Fo%2F/);
  await page.goto("/");
  await expect(page).toHaveURL(/\/login\?returnUrl=%2F$/);
  await expect(page.getByRole("heading", { name: "Logowanie do InvoiceOS", level: 1 })).toBeVisible();
  await checkA11y(page, "login", testInfo);

  await keycloakLogin(page, OWNER);

  const app = new URL(baseURL!);
  await page.waitForURL((u) => u.host === app.host && !u.pathname.startsWith("/api/"), { timeout: 30_000 });
  // A failed OIDC callback lands on /login?error=CODE. Regression guard: over local HTTP the correlation/nonce cookies must be issued
  // SameSite=Lax (SameSite=None without Secure is dropped by Chromium and the callback fails with LOGIN_FAILED).
  expect(new URL(page.url()).searchParams.get("error"), "OIDC callback must not fail (LOGIN_FAILED here usually means the browser " +
    "rejected the correlation/nonce cookies)").toBeNull();
  await page.waitForURL((u) => u.host === app.host && !u.pathname.startsWith("/login"));
  const session = await (await page.request.get("/api/auth/session")).json();
  expect(session).toMatchObject({ authenticated: true, mfa: true, mode: "Oidc" });
});

test("2. onboarding: office (if offered) and a DEMO company, with DEMO labelling", async () => {
  const testInfo = test.info();
  await expect(page).toHaveURL(new RegExp(`/(onboarding|o/${UUID}/today)$`));
  if (page.url().endsWith("/onboarding")) {
    await expect(page.getByRole("heading", { name: "Utwórz biuro", level: 1 })).toBeVisible();
    await expect(page.getByRole("radio").first()).toBeVisible();
    await checkA11y(page, "onboarding", testInfo);
    await page.getByLabel("Nazwa biura").fill(`Biuro DEMO E2E ${RUN}`);
    const demo = page.getByRole("checkbox", { name: /Biuro demonstracyjne/ });
    await expect(demo).toBeChecked();
    await page.getByRole("button", { name: "Utwórz biuro" }).click();
  } else {
    testInfo.annotations.push({ type: "note", description: "Owner already had an office; onboarding form not offered." });
  }
  await page.waitForURL(new RegExp(`/o/(${UUID})/today$`));
  officeId = new URL(page.url()).pathname.split("/")[2]!;
  await expect(page.getByRole("heading", { name: "Dziś", level: 1 })).toBeVisible();
  const officeSwitcher = page.getByRole("combobox", { name: "Biuro" });
  await expect(officeSwitcher.locator("option:checked")).toHaveText(/\(DEMO\)$/);
  await expect(page.locator("header.topbar").getByText("DEMO", { exact: true })).toBeVisible();
  await expect(page.locator("header.topbar")).not.toContainText("bez MFA");
  await checkA11y(page, "today", testInfo);

  await nav("Firmy").click();
  await expect(page.getByRole("heading", { name: "Firmy", level: 1 })).toBeVisible();
  await page.getByRole("button", { name: "Dodaj firmę", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Dodaj firmę" });
  await expect(dialog).toBeVisible();
  await dialog.getByLabel("Nazwa").fill(COMPANY_NAME);
  await dialog.getByLabel("NIP").fill(syntheticNip(Date.now() % 10_000_000));
  const demoCompany = dialog.getByRole("checkbox", { name: /Firma demonstracyjna/ });
  await expect(demoCompany, "a company in a DEMO office defaults to DEMO").toBeChecked();
  await checkA11y(page, "companies-add-dialog", testInfo);
  await dialog.getByRole("button", { name: "Dodaj", exact: true }).click();
  await expect(toast()).toContainText("Dodano firmę.");
  await expect(dialog).toBeHidden();

  const row = page.getByRole("row").filter({ hasText: COMPANY_NAME });
  await expect(row).toHaveCount(1);
  await expect(row.getByText("DEMO", { exact: true })).toBeVisible();
  await checkA11y(page, "companies", testInfo);
  const href = await row.getByRole("link", { name: COMPANY_NAME }).getAttribute("href");
  companyId = new RegExp(`/c/(${UUID})/`).exec(href ?? "")![1]!;
  expect(companyId).toMatch(new RegExp(`^${UUID}$`));
  const companySwitcher = page.getByRole("combobox", { name: "Firma" });
  await expect(companySwitcher.getByRole("option", { name: `${COMPANY_NAME} (DEMO)` })).toHaveCount(1);
});

test("3. connect: DEMO KSeF read connection, sync, synthetic documents listed with DEMO labels", async () => {
  const testInfo = test.info();
  await page.getByRole("row").filter({ hasText: COMPANY_NAME }).getByRole("link", { name: COMPANY_NAME }).click();
  await expect(page).toHaveURL(new RegExp(`/o/${officeId}/c/${companyId}/documents$`));
  await expect(page.getByText("Brak dokumentów dla wybranych filtrów.")).toBeVisible();

  await nav("Integracje").click();
  await expect(page.getByRole("heading", { name: "Integracje", level: 1 })).toBeVisible();
  await expect(page.getByRole("tab", { name: "Połączenia KSeF" })).toHaveAttribute("aria-selected", "true");
  await page.getByRole("button", { name: "Dodaj połączenie" }).click();
  const dialog = page.getByRole("dialog", { name: "Nowe połączenie KSeF" });
  await expect(dialog.getByLabel("Rodzaj")).toHaveValue("KSEF_READ");
  await expect(dialog.getByLabel("Środowisko")).toHaveValue("DEMO");
  await expect(dialog.getByLabel("Środowisko").locator("option")).toHaveText(["DEMO — symulator (dane syntetyczne)"]);
  await checkA11y(page, "integrations-add-connection-dialog", testInfo);
  await dialog.getByRole("button", { name: "Utwórz" }).click();
  await expect(toast()).toContainText("Połączenie DEMO aktywne.");

  const conn = page.getByRole("table", { name: "Połączenia KSeF" }).getByRole("row").filter({ hasText: "Odczyt" });
  await expect(conn).toContainText("DEMO (symulator)");
  await expect(conn).toContainText("Aktywne");
  await checkA11y(page, "integrations-connections", testInfo);
  await conn.getByRole("button", { name: "Synchronizuj" }).click();
  await expect(toast()).toContainText("Zlecono synchronizację.");

  // The worker runs the export through the read gateway (DEMO simulator); wait for documents to be persisted.
  await nav("Dokumenty").click();
  const docs = page.getByRole("table", { name: "Dokumenty firmy" });
  await expect(async () => {
    await reload();
    await expect(docs.getByRole("row").filter({ hasText: "FZ/DEMO/" }).first()).toBeVisible({ timeout: 5_000 });
  }).toPass({ timeout: 120_000, intervals: [3_000] });
  const bodyRows = docs.locator("tbody tr");
  const n = await bodyRows.count();
  expect(n).toBeGreaterThan(0);
  for (let i = 0; i < n; i++) {
    await expect(bodyRows.nth(i).locator("td").first()).toContainText("KSeF");
    await expect(bodyRows.nth(i).getByText("DEMO", { exact: true }), `document row ${i} must carry the DEMO tag`).toBeVisible();
  }
  await checkA11y(page, "documents", testInfo);

  await nav("Integracje").click();
  await page.getByRole("tab", { name: "Synchronizacja" }).click();
  await expect(page.getByRole("table", { name: "Przebiegi eksportu" }).getByText("Zapisany").first()).toBeVisible();
  await checkA11y(page, "integrations-sync-status", testInfo);

  await nav("Dokumenty").click();
  await docs.locator("tbody tr").first().getByRole("link").click();
  await expect(page).toHaveURL(new RegExp(`/documents/${UUID}$`));
  await expect(page.getByRole("heading", { level: 1 })).toBeVisible();
  await expect(page.getByText("DEMO", { exact: true }).first()).toBeVisible();
  await checkA11y(page, "document-detail", testInfo);

  // Visualization: built only from source fields, labelled as not being the invoice, printable.
  await page.getByRole("link", { name: "Wizualizacja / PDF" }).click();
  await expect(page).toHaveURL(new RegExp(`/documents/${UUID}/visualization$`));
  await expect(page.getByText("To jest wizualizacja, nie faktura")).toBeVisible();
  await expect(page.getByRole("table", { name: /Pozycje/ })).toBeVisible();
  // Addresses and payment terms are read from the hash-verified original (the DEMO simulator's FA(3) XML).
  await expect(page.locator("address.vis-address").first()).toBeVisible();
  await expect(page.getByRole("heading", { name: "Płatność", level: 3 })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Adnotacje", level: 3 })).toBeVisible();
  await expect(page.getByRole("button", { name: "Drukuj / zapisz jako PDF" })).toBeVisible();
  await checkA11y(page, "document-visualization", testInfo);
  const pdf = await page.pdf({ format: "A4" });
  expect(pdf.subarray(0, 5).toString()).toBe("%PDF-");
});

test("4. import: neutral ERP v1 package (CSV + manifest) uploaded through the UI", async () => {
  const testInfo = test.info();
  // Build the ERP package from the synced DEMO documents so reconciliation has matches and known differences.
  const res = await page.request.get(`/api/o/${officeId}/c/${companyId}/documents?Source=KSEF&Size=50`);
  expect(res.ok()).toBe(true);
  const items = ((await res.json()) as { items: { ksefNumber: string | null; invoiceNumber: string | null; issuerNip: string | null; buyerNip: string | null;
    issueDate: string | null; currency: string | null; grossTotal: number | null; grossStatus: string; direction: string; isDemo: boolean }[] }).items;
  const ksef = items.filter((d) => d.direction === "INCOMING" && d.grossStatus === "PRESENT" && d.issueDate && d.invoiceNumber && d.currency && d.issuerNip)
    .sort((a, b) => a.issueDate!.localeCompare(b.issueDate!));
  expect(ksef.length, "the DEMO simulator seeds incoming invoices").toBeGreaterThanOrEqual(4);
  expect(ksef.every((d) => d.isDemo)).toBe(true);
  period = { from: ksef[0]!.issueDate!, to: ksef[ksef.length - 1]!.issueDate! };
  const buyerNip = ksef[0]!.buyerNip ?? "";
  paidInvoice = { invoiceNumber: ksef[0]!.invoiceNumber!, gross: addAmounts(String(ksef[0]!.grossTotal), "0"), currency: ksef[0]!.currency!, issueDate: ksef[0]!.issueDate! };
  const missingInErp = ksef[ksef.length - 2]!; // left out of the ERP export on purpose → MISSING_IN_ERP
  const amountDiffers = ksef[1]!; // gross +10.00 in ERP → AMOUNT_MISMATCH
  erpRows = ksef.filter((d) => d !== missingInErp).map((d, i) => ({
    externalId: `E2E-${RUN}-${String(i + 1).padStart(2, "0")}`,
    ksefNumber: d.ksefNumber,
    invoiceNumber: d.invoiceNumber!,
    issuerNip: d.issuerNip!,
    buyerNip,
    issueDate: d.issueDate!,
    currency: d.currency!,
    gross: d === amountDiffers ? addAmounts(String(d.grossTotal), "10.00") : addAmounts(String(d.grossTotal), "0"),
    postingState: i === 0 ? "buffer" : "posted",
    direction: "incoming",
  }));
  erpRows.push({ // present only in ERP → NOT_FOUND_IN_KSEF
    externalId: `E2E-${RUN}-ERP-ONLY`, ksefNumber: null, invoiceNumber: `FZ/E2E/${RUN}/001`, issuerNip: syntheticNip(4242), buyerNip,
    issueDate: period.to, currency: "PLN", gross: "123.00", postingState: "posted", direction: "incoming",
  });
  const pkg = buildErpPackage({ periodFrom: period.from, periodTo: period.to, direction: "incoming", postingStates: ["buffer", "posted"], rows: erpRows,
    exportedAt: new Date().toISOString() });
  await testInfo.attach("erp.csv", { body: pkg.csv, contentType: "text/csv" });
  await testInfo.attach("erp-manifest.json", { body: pkg.manifest, contentType: "application/json" });
  expect(pkg.recordCount).toBe(erpRows.length);

  await nav("Integracje").click();
  await page.getByRole("tab", { name: "Importy" }).click();
  await page.getByLabel("Rodzaj").selectOption("ERP_NEUTRAL");
  const submit = page.getByRole("button", { name: "Importuj" });
  await expect(submit).toBeDisabled();
  await page.getByLabel("Plik", { exact: true }).setInputFiles({ name: `erp-demo-${RUN}.csv`, mimeType: "text/csv", buffer: pkg.csv });
  await page.getByLabel("Manifest (JSON)").setInputFiles({ name: `erp-demo-${RUN}.manifest.json`, mimeType: "application/json", buffer: pkg.manifest });
  await checkA11y(page, "integrations-imports", testInfo);
  await submit.click();
  await expect(toast()).toContainText("Plik przyjęty i zaszyfrowany.");

  const imports = page.getByRole("table", { name: "Importy" });
  const job = imports.getByRole("row").filter({ hasText: "ERP — format neutralny" });
  await expect(job).toHaveCount(1);
  await expect(job).toContainText("Zakończony", { timeout: 90_000 });
  await expect(job).not.toContainText("odrzuceniami");
  const n = erpRows.length;
  await expect(job).toContainText(`${n} / 0 z ${n}`);
  await expect(job.locator("td").nth(4)).toHaveText("—"); // no error code

  await page.getByRole("tab", { name: "Zrzuty źródeł" }).click();
  const snap = page.getByRole("table", { name: "Zrzuty źródeł danych" }).getByRole("row").filter({ hasText: "DEMO-ERP-E2E" });
  await expect(snap).toHaveCount(1);
  await expect(snap).toContainText("Pełne pokrycie");
  await expect(snap).toContainText(`${n} (${n})`);
  await checkA11y(page, "integrations-snapshots", testInfo);
});

test("5. guard: reconciliation, finding review with a reason, month-end readiness", async () => {
  const testInfo = test.info();
  await nav("Uzgodnienia").click();
  await expect(page.getByRole("heading", { name: "Uzgodnienia", level: 1 })).toBeVisible();
  await page.getByRole("button", { name: "Uruchom uzgodnienie…" }).click();
  const dialog = page.getByRole("dialog", { name: "Uruchom uzgodnienie KSeF ↔ ERP" });
  await dialog.getByLabel("Od", { exact: true }).fill(period.from);
  await dialog.getByLabel("Do", { exact: true }).fill(period.to);
  await expect(dialog.getByLabel("Zrzut ERP").locator("option")).toHaveCount(2); // "Automatycznie" + this run's snapshot
  await checkA11y(page, "reconciliation-run-dialog", testInfo);
  const run = dialog.getByRole("button", { name: "Uruchom", exact: true });
  await expect(run).toBeEnabled();
  await run.click();
  await expect(toast()).toContainText("Uzgodnienie zlecone.");

  const runs = page.getByRole("table", { name: "Przebiegi uzgodnień" });
  const row = runs.locator("tbody tr").first();
  await expect(row).toContainText("Zakończony", { timeout: 90_000 });
  await expect(row.locator("td").nth(3)).toHaveText("Pełne pokrycie"); // ERP coverage
  const findings = Number((await row.locator("td").nth(4).innerText()).replace(/\s/g, ""));
  expect(findings).toBeGreaterThanOrEqual(3);
  await checkA11y(page, "reconciliation", testInfo);

  await page.getByRole("link", { name: "Przejdź do wyjątków" }).click();
  await expect(page.getByRole("heading", { name: "Wyjątki", level: 1 })).toBeVisible();
  const list = page.getByRole("table", { name: "Lista wyjątków" });
  for (const kind of ["Różnica kwot", "Brak w ERP", "Brak w KSeF"]) {
    await expect(list.getByRole("link", { name: kind }).first(), `expected a "${kind}" finding`).toBeVisible();
  }
  await checkA11y(page, "exceptions", testInfo);

  await list.getByRole("link", { name: "Różnica kwot" }).first().click();
  await expect(page.getByRole("heading", { name: `Różnica kwot — ${COMPANY_NAME}`, level: 1 })).toBeVisible();
  const state = page.getByRole("region", { name: "Stan" });
  await expect(state).toContainText("Otwarte");
  await expect(state).toContainText("10,00");
  await checkA11y(page, "finding", testInfo);

  await page.getByRole("button", { name: "Rozpocznij przegląd" }).click();
  await expect(state).toContainText("W przeglądzie");
  await expect(page.getByRole("button", { name: "Rozpocznij przegląd" })).toBeHidden();

  await page.getByRole("button", { name: "Rozwiąż…" }).click();
  const close = page.getByRole("dialog", { name: "Rozwiąż wyjątek" });
  const save = close.getByRole("button", { name: "Zapisz decyzję" });
  await expect(save).toBeDisabled();
  await close.getByLabel("Powód").selectOption("OTHER");
  await expect(close.getByLabel("Komentarz (wymagany)")).toBeVisible();
  await expect(save, "OTHER requires a comment").toBeDisabled();
  const reasonText = `E2E ${RUN}: syntetyczna różnica DEMO, wyjaśniona w teście automatycznym.`;
  await close.getByLabel("Komentarz (wymagany)").fill(reasonText);
  await checkA11y(page, "finding-resolve-dialog", testInfo);
  await save.click();
  await expect(toast()).toContainText("Wyjątek rozwiązany.");
  await expect(state).toContainText("Rozwiązane");
  await expect(state).toContainText("Inny powód");
  const history = page.getByRole("region", { name: "Historia i komentarze" });
  await expect(history).toContainText(reasonText);
  await expect(page.getByRole("button", { name: "Otwórz ponownie" })).toBeVisible();

  await nav("Zamknięcie miesiąca").click();
  await expect(page.getByRole("heading", { name: "Zamknięcie miesiąca", level: 1 })).toBeVisible();
  await page.getByLabel("Okres").fill(period.to.slice(0, 7));
  const readiness = page.getByRole("region", { name: "Gotowość" });
  await expect(readiness.locator(".readiness .badge")).toHaveText(/^(Gotowe do zamknięcia|Niegotowe|Nie da się ocenić)$/);
  const checks = readiness.getByRole("table", { name: "Kontrole gotowości" });
  await expect(checks.getByRole("row").filter({ hasText: "Uzgodnienie okresu" })).toHaveCount(1);
  await expect(checks.getByRole("row").filter({ hasText: "Pokrycie ERP" })).toHaveCount(1);
  await checkA11y(page, "month-end", testInfo);
  await readiness.getByRole("button", { name: "Generuj raport zamknięcia" }).click();
  await expect(toast()).toContainText("Wygenerowano raport");
  await expect(page.getByRole("table", { name: "Raporty zamknięcia miesiąca" }).locator("tbody tr")).toHaveCount(1);
});

test("5b. bank: a synthetic CSV statement is imported, the payment is proposed for the DEMO invoice and confirmed by a person", async () => {
  const testInfo = test.info();
  expect(paidInvoice.invoiceNumber, "step 4 picks the invoice to pay").not.toBe("");
  const csv = "externalRef;bookingDate;amount;currency;counterpartyName;remittance\n"
    + `E2E-${RUN}-T1;${paidInvoice.issueDate};-${amountText(paidInvoice.gross)};${paidInvoice.currency};DEMO Dostawca;Zapłata za ${paidInvoice.invoiceNumber}\n`
    + `E2E-${RUN}-T2;${paidInvoice.issueDate};-17,00;PLN;Inny DEMO;Opłata bez referencji\n`;
  await nav("Integracje").click();
  await page.getByRole("tab", { name: "Importy" }).click();
  await page.getByLabel("Rodzaj").selectOption("BANK_CSV");
  await page.getByLabel("Plik", { exact: true }).setInputFiles({ name: `wyciag-${RUN}.csv`, mimeType: "text/csv", buffer: Buffer.from(csv, "utf8") });
  await page.getByRole("button", { name: "Importuj" }).click();
  await expect(toast()).toContainText("Plik przyjęty i zaszyfrowany.");
  const job = page.getByRole("table", { name: "Importy" }).getByRole("row").filter({ hasText: "Wyciąg CSV (neutralny)" });
  await expect(job).toContainText("Zakończony", { timeout: 90_000 });
  await expect(job).not.toContainText("odrzuceniami");

  await nav("Uzgodnienia").click();
  await page.getByRole("tab", { name: "Bank" }).click();
  await expect(page.getByRole("table", { name: "Wyciągi bankowe" }).locator("tbody tr")).toHaveCount(1);
  const txs = page.getByRole("table", { name: "Transakcje bankowe" });
  const paid = txs.locator("tbody tr").filter({ hasText: paidInvoice.invoiceNumber });
  await expect(paid).toContainText("Propozycja");
  await expect(txs.locator("tbody tr").filter({ hasText: "Opłata bez referencji" })).not.toContainText("Propozycja");
  await checkA11y(page, "reconciliation-bank", testInfo);

  // A proposal has no effect until a person confirms it.
  await paid.getByRole("button", { name: "Szczegóły" }).click();
  const dlg = page.getByRole("dialog", { name: "Transakcja bankowa" });
  const link = dlg.getByRole("table", { name: "Powiązania z dokumentami" }).locator("tbody tr");
  await expect(link).toHaveCount(1);
  await expect(link).toContainText(paidInvoice.invoiceNumber);
  await expect(link).toContainText("PROPOSED");
  await checkA11y(page, "reconciliation-bank-transaction", testInfo);
  await dlg.getByRole("button", { name: "Potwierdź propozycje" }).click();
  await expect(toast()).toContainText("Potwierdzono dopasowanie.");
  await expect(link).toContainText("CONFIRMED");
  await expect(dlg.getByRole("button", { name: "Potwierdź propozycje" })).toBeDisabled();
  await dlg.getByRole("button", { name: /Zamknij/ }).first().click();
  await expect(paid).toContainText("Potwierdzona");
});

test("6. audit: the log shows the actions performed and the hash chain verifies", async () => {
  const testInfo = test.info();
  await nav("Audyt").click();
  await expect(page.getByRole("heading", { name: "Dziennik zdarzeń", level: 1 })).toBeVisible();
  await page.getByRole("main").getByLabel("Firma").selectOption({ label: COMPANY_NAME });
  await page.getByRole("button", { name: "Filtruj" }).click();
  const table = page.getByRole("table", { name: "Zdarzenia" });
  for (const action of ["company.created", "connection.created", "ksef.sync_requested", "import.created", "import.completed", "recon.requested",
    "recon.completed", "finding.status", "month_end.report_generated"]) {
    await expect(table.locator("code", { hasText: new RegExp(`^${action.replace(".", "\\.")}$`) }).first(), `audit entry ${action}`).toBeVisible();
  }
  await expect(table.getByRole("row").filter({ hasText: "finding.status" }).first()).toContainText("użytkownik");
  await page.getByRole("button", { name: "Zweryfikuj łańcuch" }).click();
  await expect(page.getByRole("note").filter({ hasText: "Łańcuch skrótów jest spójny" })).toBeVisible();
  await checkA11y(page, "audit", testInfo);
});

test("6b. billing: series, customer, draft, FA(3) validation, approval of the exact version, DEMO KSeF send, UPO", async () => {
  const testInfo = test.info();
  // DEMO write connection (the read connection cannot send).
  await nav("Integracje").click();
  await page.getByRole("button", { name: "Dodaj połączenie" }).click();
  const conn = page.getByRole("dialog", { name: "Nowe połączenie KSeF" });
  await conn.getByLabel("Rodzaj").selectOption("KSEF_WRITE");
  await conn.getByRole("button", { name: "Utwórz" }).click();
  await expect(toast()).toContainText("Połączenie DEMO aktywne.");
  await expect(page.getByRole("table", { name: "Połączenia KSeF" }).getByRole("row").filter({ hasText: "Zapis" })).toContainText("Aktywne");

  // Seller data printed on invoices (validation refuses an invoice without the seller's address).
  await page.goto(`/o/${officeId}/c/${companyId}/settings`);
  const seller = page.getByRole("region", { name: "Dane sprzedawcy na fakturach" });
  await seller.getByLabel("Adres — linia 1").fill("ul. Syntetyczna 10, 00-950 Warszawa");
  await seller.getByRole("button", { name: "Zapisz dane sprzedawcy" }).click();
  await expect(toast()).toContainText("Zapisano dane sprzedawcy.");

  await nav("Fakturowanie").click();
  await expect(page.getByRole("heading", { name: "Fakturowanie", level: 1 })).toBeVisible();
  await page.getByRole("tab", { name: "Serie numeracji" }).click();
  await page.getByLabel("Nazwa").fill(`E2E ${RUN}`);
  await page.getByLabel("Wzorzec").fill(`E2E/${RUN}/{YYYY}/{MM}/{SEQ:3}`);
  await page.getByRole("button", { name: "Dodaj serię" }).click();
  await expect(page.getByRole("main").getByText(`E2E/${RUN}/{YYYY}/{MM}/{SEQ:3}`)).toBeVisible();

  await page.getByRole("tab", { name: "Kontrahenci" }).click();
  await page.getByRole("button", { name: "Dodaj kontrahenta" }).click();
  const cust = page.getByRole("dialog");
  await cust.getByLabel("Nazwa").fill(`Nabywca DEMO ${RUN}`);
  await cust.getByLabel("NIP").fill(syntheticNip(Date.now() % 1_000_000));
  await cust.getByLabel("Adres — linia 1").fill("ul. Syntetyczna 1, 00-001 Warszawa");
  await cust.getByRole("button", { name: "Zapisz" }).click();
  await expect(page.getByRole("main").getByText(`Nabywca DEMO ${RUN}`)).toBeVisible();

  await page.getByRole("link", { name: "Nowa faktura" }).click();
  await expect(page.getByRole("heading", { name: "Nowa faktura", level: 1 })).toBeVisible();
  const pick = async (label: string, text: string) => {
    const select = page.getByLabel(label, { exact: true });
    const value = await select.locator("option", { hasText: text }).first().getAttribute("value");
    await select.selectOption(value!);
  };
  await pick("Seria", `E2E ${RUN} `);
  await pick("Nabywca", `Nabywca DEMO ${RUN}`);
  await page.getByLabel("Opis pozycji 1").fill("Usługa księgowa DEMO");
  await page.getByLabel("Jednostka pozycji 1").fill("szt.");
  await page.getByLabel("Ilość pozycji 1").fill("2");
  await page.getByLabel("Cena netto pozycji 1").fill("150,00");
  await page.getByLabel("Stawka VAT pozycji 1").selectOption("23");
  await checkA11y(page, "invoice-editor", testInfo);
  await page.getByRole("button", { name: "Zapisz szkic" }).click();
  await expect(toast()).toContainText("Zapisano szkic.");
  await expect(page).toHaveURL(new RegExp(`/billing/${UUID}$`));

  await page.getByRole("button", { name: "Waliduj (FA(3) + XSD)" }).click();
  await expect(page.getByText(new RegExp(`E2E/${RUN}/\\d{4}/\\d{2}/001`)).first()).toBeVisible();
  // Server-computed amounts after validation: 2 × 150,00 net, 23% VAT.
  const amounts = page.getByRole("region", { name: "Kwoty (obliczone przez serwer)" });
  await expect(amounts).toContainText("300,00");
  await expect(amounts).toContainText("69,00");
  await expect(amounts).toContainText("369,00");

  await page.getByRole("button", { name: "Zatwierdź…" }).click();
  await page.getByRole("dialog", { name: "Zatwierdź fakturę" }).getByRole("button", { name: "Zatwierdzam tę wersję" }).click();
  await expect(page.getByRole("region", { name: "Zatwierdzenie" })).toContainText("ważne");
  await page.getByRole("button", { name: "Wyślij do KSeF…" }).click();
  await page.getByRole("dialog", { name: "Wyślij do KSeF" }).getByRole("button", { name: "Wyślij" }).click();
  await expect(toast()).toContainText("Faktura w kolejce do wysyłki.");

  // The worker sends through the write gateway (DEMO simulator) and fetches the UPO.
  await expect(async () => {
    await reload();
    await expect(page.getByText("Przyjęta w KSeF").first()).toBeVisible({ timeout: 2_000 });
  }).toPass({ timeout: 60_000 });
  await expect(page.getByRole("table", { name: "Próby wysyłki do KSeF" })).toContainText("Przyjęta");
  await expect(page.getByRole("link", { name: "Pobierz UPO" })).toBeVisible({ timeout: 30_000 });
  const invoiceId = new URL(page.url()).pathname.split("/").pop()!;
  const xml = await page.request.get(`/api/o/${officeId}/c/${companyId}/invoices/${invoiceId}/xml`);
  expect(xml.ok()).toBeTruthy();
  expect(await xml.text()).toContain("<P_15>369.00</P_15>");
  await checkA11y(page, "invoice-accepted", testInfo);
});

test("6c. four-eyes: chart of accounts and a rule set are submitted by the owner and approved by an invited reviewer", async ({ browser }) => {
  test.setTimeout(240_000);
  const testInfo = test.info();
  // Chart of accounts (synthetic codes), submitted for approval.
  await nav("Księgowość").click();
  await page.getByRole("tab", { name: "Plan kont" }).click();
  const chartCsv = "konto;nazwa\n402;Usługi obce DEMO\n221;VAT naliczony DEMO\n202;Rozrachunki z dostawcami DEMO\n";
  await page.getByLabel("Plik CSV").setInputFiles({ name: `plan-${RUN}.csv`, mimeType: "text/csv", buffer: Buffer.from(chartCsv, "utf8") });
  await page.getByRole("button", { name: "Wczytaj", exact: true }).click();
  await expect(toast()).toContainText("Wczytano wersję roboczą planu kont.");
  await page.getByRole("dialog", { name: "Plan kont" }).getByRole("button", { name: /Zamknij/ }).first().click();
  await page.getByRole("table", { name: "Wersje planu kont" }).getByRole("button", { name: "Wyślij do zatwierdzenia" }).click();
  await expect(toast()).toContainText("Wysłano do zatwierdzenia");

  // The author cannot approve their own request.
  await nav("Automatyzacje").click();
  await page.getByRole("tab", { name: "Wnioski" }).click();
  await page.getByRole("table", { name: "Wnioski o zatwierdzenie" }).getByRole("button", { name: "Przejrzyj" }).first().click();
  const own = page.getByRole("dialog", { name: "Wniosek: Plan kont" });
  await expect(own.getByText("To Twój wniosek — musi go rozpatrzyć inna osoba.")).toBeVisible();
  await expect(own.getByRole("button", { name: "Zatwierdź" })).toBeDisabled();
  await own.getByRole("button", { name: "Zamknij" }).first().click();

  // The synthetic reviewer gets approval rights in this company only: by invitation, or (when an earlier run in the same office
  // already made them a member) through the per-company permission dialog.
  await nav("Bezpieczeństwo").click();
  const members = (await (await page.request.get(`/api/o/${officeId}/members`)).json()) as { email: string; status: string }[];
  const alreadyMember = members.some((m) => m.email === REVIEWER.email && m.status === "ACTIVE");
  let inviteLink = "";
  if (alreadyMember) {
    testInfo.annotations.push({ type: "note", description: "Reviewer already a member of this office; granted through the permission dialog." });
    await page.getByRole("tab", { name: "Zespół i uprawnienia" }).click();
    await page.getByRole("table", { name: "Członkowie biura" }).getByRole("row").filter({ hasText: REVIEWER.email })
      .getByRole("button", { name: "Uprawnienia" }).click();
    const grants = page.getByRole("dialog", { name: /^Uprawnienia: / });
    const companySelect = grants.getByLabel("Firma");
    await companySelect.selectOption((await companySelect.locator("option", { hasText: COMPANY_NAME }).first().getAttribute("value"))!);
    await grants.getByLabel("Odczyt dokumentów").check();
    await grants.getByLabel("Zatwierdzanie reguł").check();
    await grants.getByRole("button", { name: "Zapisz dla firmy" }).click();
    await expect(toast()).toContainText("Zapisano uprawnienia.");
    await grants.getByRole("button", { name: "Zamknij", exact: true }).click();
  } else {
    await page.getByRole("tab", { name: "Zaproszenia" }).click();
    await page.getByLabel("E-mail").fill(REVIEWER.email);
    await page.getByLabel("Rola").selectOption("Reviewer");
    const grant = page.locator(".card:not(:has(.card))").filter({ has: page.getByText(COMPANY_NAME, { exact: true }) });
    await grant.getByLabel("Odczyt dokumentów").check();
    await grant.getByLabel("Zatwierdzanie reguł").check();
    await page.getByRole("button", { name: "Utwórz zaproszenie" }).click();
    await expect(toast()).toContainText("Utworzono zaproszenie.");
    inviteLink = await page.getByLabel("Link zaproszenia").inputValue();
    expect(inviteLink).toMatch(/\/invite#token=/);
  }

  const reviewerContext = await browser.newContext();
  const reviewer = await reviewerContext.newPage();
  try {
    await signIn(reviewer, REVIEWER);
    if (inviteLink) {
      await reviewer.goto(inviteLink);
      await reviewer.getByRole("button", { name: "Przyjmij zaproszenie" }).click();
      await expect(reviewer).toHaveURL(new RegExp(`/o/${officeId}/today`));
    }
    const approveFirstPending = async (subject: string) => {
      await reviewer.goto(`/o/${officeId}/c/${companyId}/automations`);
      await reviewer.getByRole("tab", { name: "Wnioski" }).click();
      const row = reviewer.getByRole("table", { name: "Wnioski o zatwierdzenie" }).getByRole("row").filter({ hasText: subject }).first();
      await row.getByRole("button", { name: "Przejrzyj" }).click();
      const dlg = reviewer.getByRole("dialog", { name: `Wniosek: ${subject}` });
      await dlg.getByLabel("Komentarz do decyzji").fill("Sprawdzone w E2E (dane syntetyczne).");
      await dlg.getByRole("button", { name: "Zatwierdź" }).click();
      await expect(reviewer.locator(".toasts[role=status]")).toContainText("Zatwierdzono.");
    };
    await approveFirstPending("Plan kont");

    // Owner: a rule set over the approved chart → save, simulate, submit.
    await nav("Automatyzacje").click();
    await page.getByRole("tab", { name: "Zestawy reguł" }).click();
    await page.getByRole("button", { name: "Nowa wersja reguł" }).click();
    const editor = page.getByRole("dialog", { name: "Nowa wersja reguł" });
    await editor.getByLabel("Nazwa", { exact: true }).fill("Usługi obce DEMO");
    for (const [i, account] of [[1, "402"], [2, "221"], [3, "202"]] as const) await editor.getByLabel(`Konto linii ${i}`).fill(account);
    await editor.getByRole("button", { name: "Zapisz wersję roboczą" }).click();
    await expect(toast()).toContainText("Zapisano wersję roboczą.");
    await page.getByRole("table", { name: "Wersje zestawu reguł" }).getByRole("button", { name: "Otwórz" }).first().click();
    const rs = page.getByRole("dialog", { name: "Zestaw reguł" });
    await rs.getByRole("button", { name: "Uruchom symulację" }).click();
    await expect(toast()).toContainText(/Symulacja: \d+ dokumentów/);
    await expect(rs.getByRole("button", { name: "Wyślij do zatwierdzenia" })).toBeEnabled();
    // Active mode, so that step 6e can approve and export real (non-shadow) proposals.
    await rs.getByLabel("Tryb po zatwierdzeniu").selectOption("ACTIVE");
    await rs.getByLabel("Uzasadnienie").first().fill("Pierwsza wersja reguł (E2E).");
    await rs.getByRole("button", { name: "Wyślij do zatwierdzenia" }).click();
    await expect(toast()).toContainText("Wysłano do zatwierdzenia przez drugą osobę.");
    await checkA11y(page, "rule-set", testInfo);
    await rs.getByRole("button", { name: /Zamknij/ }).first().click();

    await approveFirstPending("Zestaw reguł dekretacji");
    await checkA11y(reviewer, "approvals-reviewer", testInfo);

    // Approved in the requested active mode (proposals still wait for a person: the automation policy is off).
    await expect(async () => {
      await reload();
      await page.getByRole("tab", { name: "Zestawy reguł" }).click();
      await expect(page.getByRole("table", { name: "Wersje zestawu reguł" }).getByRole("row").nth(1)).toContainText("Aktywny", { timeout: 2_000 });
    }).toPass({ timeout: 30_000 });
  } finally {
    await reviewerContext.close();
  }
});

test("6e. ERP: approved postings are exported to the neutral buffer file and marked posted only by the ERP confirmation", async () => {
  test.setTimeout(240_000);
  const testInfo = test.info();
  await nav("Księgowość").click();
  await page.getByRole("button", { name: "Zastosuj reguły do okresu…" }).click();
  const apply = page.getByRole("dialog", { name: "Zastosuj reguły do okresu" });
  await apply.getByLabel("Od", { exact: true }).fill(period.from);
  await apply.getByLabel("Do", { exact: true }).fill(period.to);
  await apply.getByRole("button", { name: "Zastosuj", exact: true }).click();
  await expect(toast()).toContainText("Zlecono zastosowanie reguł.");

  // The worker applies the active rule set; every proposal waits for review (the automation policy is off).
  const table = page.getByRole("table", { name: "Propozycje dekretacji" });
  const proposals = table.locator("tbody tr").filter({ hasText: "Propozycja" });
  await expect(async () => {
    await reload();
    await expect(proposals.first()).toBeVisible({ timeout: 5_000 });
  }).toPass({ timeout: 120_000, intervals: [3_000] });
  const n = await proposals.count();
  for (let i = 0; i < n; i++) {
    await expect(proposals.nth(i)).toContainText("Do przeglądu");
    await proposals.nth(i).getByRole("checkbox", { name: "Zaznacz wiersz" }).check();
  }
  await expect(page.getByText(`Zaznaczono: ${n}`)).toBeVisible();
  await checkA11y(page, "accounting-postings", testInfo);
  await page.getByRole("toolbar", { name: "Decyzje" }).getByRole("button", { name: "Zatwierdź" }).click();
  await expect(toast()).toContainText(`Zastosowano dla ${n}.`);

  await page.getByRole("tab", { name: "Eksport do ERP" }).click();
  await page.getByRole("button", { name: "Eksportuj zatwierdzone dekretacje" }).click();
  await expect(toast()).toContainText(`Przygotowano plik bufora: ${n} dekretacji.`);
  const exportRow = page.getByRole("table", { name: "Eksporty do bufora ERP" }).locator("tbody tr").first();
  await expect(exportRow).toContainText("Wygenerowany — do pobrania");
  await checkA11y(page, "accounting-erp-exports", testInfo);
  const [download] = await Promise.all([page.waitForEvent("download"), exportRow.getByRole("link", { name: "Pobierz" }).click()]);
  const bytes = readFileSync((await download.path())!);
  const exports = (await (await page.request.get(`/api/o/${officeId}/c/${companyId}/postings/exports`)).json()) as { contentSha256: string; proposalCount: number }[];
  expect(exports[0]!.proposalCount).toBe(n);
  expect(createHash("sha256").update(bytes).digest("hex"), "the downloaded file is exactly the hashed export").toBe(exports[0]!.contentSha256);

  // The ERP side is simulated by a confirmation file built from the exported proposal ids and hashes (nothing is written to any ERP).
  const [header, ...lines] = bytes.toString("utf8").split("\r\n").filter((l) => l.length > 0);
  const cols = header!.split(";");
  const idCol = cols.indexOf("proposal_id");
  const hashCol = cols.indexOf("proposal_hash");
  expect(idCol).toBeGreaterThanOrEqual(0);
  const exported = [...new Map(lines.map((l) => { const c = l.split(";"); return [c[idCol]!, c[hashCol]!] as const; })).entries()];
  expect(exported.length).toBe(n);
  const confirmation = "proposal_id;proposal_hash;result;erp_reference\n"
    + exported.map(([id, hash], i) => `${id};${hash};POSTED;PK/E2E/${RUN}/${i + 1}`).join("\n") + "\n";
  await testInfo.attach("posting-confirmation.csv", { body: confirmation, contentType: "text/csv" });

  await nav("Integracje").click();
  await page.getByRole("tab", { name: "Importy" }).click();
  await page.getByLabel("Rodzaj").selectOption("POSTING_CONFIRMATION");
  await page.getByLabel("Plik", { exact: true }).setInputFiles({ name: `potwierdzenie-${RUN}.csv`, mimeType: "text/csv", buffer: Buffer.from(confirmation, "utf8") });
  await page.getByRole("button", { name: "Importuj" }).click();
  await expect(toast()).toContainText("Plik przyjęty i zaszyfrowany.");
  const job = page.getByRole("table", { name: "Importy" }).getByRole("row").filter({ hasText: "Potwierdzenie księgowania z ERP" });
  await expect(job).toContainText("Zakończony", { timeout: 90_000 });
  await expect(job).not.toContainText("odrzuceniami");

  await nav("Księgowość").click();
  await page.getByLabel("Status").selectOption("POSTING_CONFIRMED");
  await expect(table.locator("tbody tr")).toHaveCount(n);
  await page.getByRole("tab", { name: "Eksport do ERP" }).click();
  await expect(page.getByRole("table", { name: "Eksporty do bufora ERP" }).locator("tbody tr").first()).toContainText("Potwierdzony w całości");
});

test("6a. security: the owner rotates the office data key; existing files stay readable", async () => {
  const testInfo = test.info();
  await nav("Bezpieczeństwo").click();
  await page.getByRole("tab", { name: "Wyłącznik awaryjny" }).click();
  page.once("dialog", (d) => void d.accept());
  await page.getByRole("button", { name: "Zrotuj klucz danych" }).click();
  await expect(toast()).toContainText("Nowy klucz danych jest aktywny");
  await checkA11y(page, "security-key", testInfo);
  // Files written under the previous key are still served (they are re-encrypted in the background by the worker).
  const docs = await page.request.get(`/api/o/${officeId}/c/${companyId}/documents?Source=KSEF&Size=1`);
  expect(docs.ok()).toBeTruthy();
  const first = ((await docs.json()) as { items: { id: string }[] }).items[0]!;
  const original = await page.request.get(`/api/o/${officeId}/c/${companyId}/documents/${first.id}/original`);
  expect(original.ok()).toBeTruthy();
  expect(await original.text()).toContain("<Faktura");
});

test("6d. support: a member files a support request and sees it pending, with the privacy warning", async () => {
  const testInfo = test.info();
  const subject = `Synchronizacja DEMO ${Date.now()}`;
  await nav("Pomoc").click();
  await expect(page.getByRole("heading", { name: "Pomoc", level: 1 })).toBeVisible();
  await expect(page.getByText("Nie wpisuj danych wrażliwych")).toBeVisible();
  await page.getByLabel("Kategoria").selectOption("KSEF");
  await page.getByLabel("Temat").fill(subject);
  await page.getByLabel("Opis problemu").fill("Syntetyczny opis problemu z testu E2E.");
  await page.getByRole("button", { name: "Wyślij zgłoszenie" }).click();
  await expect(toast()).toContainText("Wysłano zgłoszenie");
  const row = page.getByRole("row").filter({ hasText: subject });
  await expect(row).toContainText("oczekuje");
  await row.getByRole("button", { name: "Pokaż" }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog).toContainText("Syntetyczny opis problemu z testu E2E.");
  await expect(dialog).toContainText("Brak odpowiedzi.");
  await checkA11y(page, "support", testInfo);
  await page.keyboard.press("Escape");
  await expect(dialog).toBeHidden();
});

test("6f. plans: a plan is chosen and paid through the DEMO payment simulation (no money is charged)", async () => {
  const testInfo = test.info();
  // The largest plan, so that companies created by earlier runs in this office stay within its limits.
  const plans = (await (await page.request.get("/api/plans")).json()) as { code: string; name: string; maxActiveCompanies: number }[];
  const plan = [...plans].sort((a, b) => b.maxActiveCompanies - a.maxActiveCompanies)[0]!;
  await nav("Plany").click();
  await expect(page.getByRole("heading", { name: "Plany i rozliczenia", level: 1 })).toBeVisible();
  await checkA11y(page, "plans", testInfo);
  const card = page.getByRole("article", { name: new RegExp(`^${plan.name}`) });
  await card.getByRole("button", { name: /Wybierz plan|Odnów \/ opłać/ }).click();
  const dlg = page.getByRole("dialog", { name: "Płatność DEMO" });
  await expect(dlg.getByText("To nie jest prawdziwa płatność")).toBeVisible();
  await expect(dlg).toContainText(plan.code);
  await checkA11y(page, "plans-demo-checkout", testInfo);
  await dlg.getByRole("button", { name: "Symuluj udaną płatność" }).click();
  await expect(toast()).toContainText("Płatność DEMO zakończona — plan aktywny.");
  await expect(dlg).toBeHidden();
  await expect(card.getByText("obecny", { exact: true })).toBeVisible();
  const subscription = page.getByRole("region", { name: "Subskrypcja" }).or(page.locator("section").filter({ has: page.getByRole("heading", { name: "Subskrypcja" }) })).first();
  await expect(subscription).toContainText("Aktywna");
  await expect(subscription).toContainText(plan.name);
});

test("7. security smoke: CSP header on the SPA and no CSP violations during the journey", async ({ request }) => {
  for (const path of ["/", `/o/${officeId}/today`, "/login"]) {
    const res = await request.get(path);
    expect(res.status(), path).toBe(200);
    expect(res.headers()["content-type"]).toContain("text/html");
    const policy = res.headers()["content-security-policy"] ?? "";
    expect(policy, `CSP on ${path}`).toContain("default-src 'self'");
    expect(policy).toContain("script-src 'self'");
    expect(policy).toContain("frame-ancestors 'none'");
    expect(policy).toContain("object-src 'none'");
    expect(policy).not.toContain("'unsafe-inline'");
    expect(policy).not.toContain("'unsafe-eval'");
    expect(res.headers()["x-content-type-options"]).toBe("nosniff");
  }
  const dom = await csp.collectDomViolations();
  expect(csp.cspConsole, "console errors from CSP violations").toEqual([]);
  expect(dom, "securitypolicyviolation events").toEqual([]);
});
