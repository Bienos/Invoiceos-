// Polish-locale formatting. Amounts are displayed exactly as received; the UI never computes financial totals (the server does, in decimal).

const dateFmt = new Intl.DateTimeFormat("pl-PL", { year: "numeric", month: "2-digit", day: "2-digit", timeZone: "Europe/Warsaw" });
const dateTimeFmt = new Intl.DateTimeFormat("pl-PL", {
  year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", timeZone: "Europe/Warsaw",
});
const intFmt = new Intl.NumberFormat("pl-PL");

/** Missing values are shown as "brak", never as zero. */
export const MISSING = "brak";

export function money(amount: number | null | undefined, currency: string | null | undefined): string {
  if (amount === null || amount === undefined) return MISSING;
  if (!currency) return `${new Intl.NumberFormat("pl-PL", { minimumFractionDigits: 2, maximumFractionDigits: 2 }).format(amount)} (waluta nieznana)`;
  return new Intl.NumberFormat("pl-PL", { style: "currency", currency, currencyDisplay: "code" }).format(amount);
}

export function integer(n: number | null | undefined): string {
  return n === null || n === undefined ? MISSING : intFmt.format(n);
}

/** ISO date (yyyy-MM-dd) without timezone conversion. */
export function date(d: string | null | undefined): string {
  if (!d) return MISSING;
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(d);
  return m ? `${m[3]}.${m[2]}.${m[1]}` : dateFmt.format(new Date(d));
}

export function dateTime(d: string | null | undefined): string {
  return d ? dateTimeFmt.format(new Date(d)) : MISSING;
}

/** "5 min temu", "3 godz. temu", "2 dni temu" — freshness of a source. */
export function ago(d: string | null | undefined, now: Date = new Date()): string {
  if (!d) return "nigdy";
  const s = Math.max(0, Math.round((now.getTime() - new Date(d).getTime()) / 1000));
  if (s < 60) return "przed chwilą";
  if (s < 3600) return `${Math.floor(s / 60)} min temu`;
  if (s < 86400) return `${Math.floor(s / 3600)} godz. temu`;
  const days = Math.floor(s / 86400);
  return days === 1 ? "wczoraj" : `${days} dni temu`;
}

export function todayIso(now: Date = new Date()): string {
  const p = new Intl.DateTimeFormat("en-CA", { timeZone: "Europe/Warsaw", year: "numeric", month: "2-digit", day: "2-digit" }).format(now);
  return p; // en-CA formats as yyyy-MM-dd
}

export function monthIso(now: Date = new Date()): string {
  return todayIso(now).slice(0, 7);
}

export function monthBounds(period: string): { from: string; to: string } {
  const [y, m] = period.split("-").map(Number) as [number, number];
  const last = new Date(Date.UTC(y, m, 0)).getUTCDate();
  return { from: `${period}-01`, to: `${period}-${String(last).padStart(2, "0")}` };
}

/**
 * Parses a user-entered decimal ("1 234,56", "1234.56") into a number for JSON transport. Returns null when the input is not a plain
 * decimal. No arithmetic is performed on the result, so the decimal value the user typed is what the server receives.
 */
export function parseDecimal(input: string): number | null {
  const t = input.replace(/\s/g, "").replace(",", ".");
  if (!/^-?\d{1,15}(\.\d{1,6})?$/.test(t)) return null;
  // At most 15 significant digits: every such decimal maps to a distinct double and serialises back unchanged.
  if (t.replace(/^-/, "").replace(".", "").replace(/^0+/, "").length > 15) return null;
  return Number(t);
}

export function shortHash(h: string | null | undefined): string {
  return h ? `${h.slice(0, 12)}…` : MISSING;
}

/** Exact decimal text (as sent by the server, e.g. "-1234.5") in Polish notation without converting through floating point. */
export function decimalText(v: string | null | undefined, minFraction = 0): string {
  if (v === null || v === undefined) return MISSING;
  const m = /^(-?)(\d+)(?:\.(\d+))?$/.exec(v);
  if (!m) return v;
  const int = (m[2] ?? "").replace(/\B(?=(\d{3})+(?!\d))/g, " ");
  const frac = (m[3] ?? "").padEnd(minFraction, "0");
  return `${m[1] ? "−" : ""}${int}${frac ? `,${frac}` : ""}`;
}
