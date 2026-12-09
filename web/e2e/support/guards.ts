import AxeBuilder from "@axe-core/playwright";
import { expect, type Page, type TestInfo } from "@playwright/test";

export const AXE_TAGS = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"];
const BLOCKING = new Set(["serious", "critical"]);

export interface A11yFinding {
  page: string;
  url: string;
  rule: string;
  impact: string;
  help: string;
  nodes: number;
  targets: string[];
}

/** Every axe violation found during the run (any impact), for the final report. */
export const a11yFindings: A11yFinding[] = [];

/**
 * Runs axe with the WCAG 2.0/2.1 A and AA tags on the current page state. All violations are recorded and attached;
 * serious and critical ones fail the step (soft assertion, so the rest of the journey still runs and is reported).
 */
export async function checkA11y(page: Page, name: string, testInfo: TestInfo): Promise<void> {
  await page.waitForLoadState("networkidle").catch(() => undefined);
  const results = await new AxeBuilder({ page }).withTags(AXE_TAGS).analyze();
  const found = results.violations.map<A11yFinding>((v) => ({
    page: name,
    url: new URL(page.url()).pathname,
    rule: v.id,
    impact: v.impact ?? "unknown",
    help: v.help,
    nodes: v.nodes.length,
    targets: v.nodes.slice(0, 5).map((n) => n.target.join(" ")),
  }));
  a11yFindings.push(...found);
  await testInfo.attach(`axe-${name}`, { body: JSON.stringify(results.violations, null, 2), contentType: "application/json" });
  const blocking = found.filter((f) => BLOCKING.has(f.impact));
  expect.soft(blocking, `axe serious/critical violations on "${name}" (${page.url()})`).toEqual([]);
}

export interface CspEvent {
  url: string;
  text: string;
}

/**
 * Collects CSP violations: console errors that mention Content Security Policy, plus `securitypolicyviolation` DOM events recorded by an
 * init script (Playwright injects init scripts through the DevTools protocol, so this does not need or relax any CSP source).
 */
export function watchCsp(page: Page): { cspConsole: CspEvent[]; otherConsoleErrors: CspEvent[]; collectDomViolations: () => Promise<CspEvent[]> } {
  const cspConsole: CspEvent[] = [];
  const otherConsoleErrors: CspEvent[] = [];
  page.on("console", (msg) => {
    if (msg.type() !== "error") return;
    const text = msg.text();
    const ev = { url: page.url(), text };
    if (/content security policy|content-security-policy/i.test(text)) cspConsole.push(ev);
    else otherConsoleErrors.push(ev);
  });
  const dom: CspEvent[] = [];
  void page.addInitScript(() => {
    const w = window as unknown as { __cspViolations?: string[] };
    w.__cspViolations = [];
    document.addEventListener("securitypolicyviolation", (e) => {
      w.__cspViolations!.push(`${e.violatedDirective} blocked ${e.blockedURI || "(inline)"} at ${e.sourceFile}:${e.lineNumber}`);
    });
  });
  // Violations are recorded per document: harvest them before every full navigation or reload (the SPA itself navigates client-side).
  const collectDomViolations = async () => {
    const list = await page.evaluate(() => (window as unknown as { __cspViolations?: string[] }).__cspViolations ?? []).catch(() => [] as string[]);
    for (const text of list) dom.push({ url: page.url(), text });
    await page.evaluate(() => { (window as unknown as { __cspViolations?: string[] }).__cspViolations = []; }).catch(() => undefined);
    return dom;
  };
  return { cspConsole, otherConsoleErrors, collectDomViolations };
}
