import { createHash } from "node:crypto";

/**
 * Builder for a strictly valid `invoiceos.erp-neutral/1` package (docs/formats/erp-neutral-v1.md): UTF-8 without BOM, LF line ends,
 * ';' delimiter, ',' decimal separator, amounts with exactly 2 decimals, every row inside the manifest's declared period,
 * direction and posting states. The manifest's SHA-256 and recordCount are computed from the exact CSV bytes.
 */
export interface ErpRow {
  externalId: string;
  ksefNumber: string | null;
  invoiceNumber: string;
  issuerNip: string;
  buyerNip: string;
  issueDate: string; // YYYY-MM-DD
  currency: string; // ISO-like 3 capital letters
  gross: string; // decimal text with '.' as separator and at most 2 decimals
  postingState: "posted" | "buffer";
  direction: "incoming" | "outgoing";
}

export interface ErpPackage {
  csv: Buffer;
  manifest: Buffer;
  sha256: string;
  recordCount: number;
}

const DATE = /^\d{4}-\d{2}-\d{2}$/;
const AMOUNT = /^-?\d{1,16}(\.\d{1,2})?$/;

/** Formats a decimal string ("1230.5", "8") as text with exactly two decimals and a ',' separator, without floating point. */
export function amountText(value: string): string {
  if (!AMOUNT.test(value)) throw new Error(`Amount is not a decimal with at most 2 decimals: ${value}`);
  const [int, frac = ""] = value.split(".");
  return `${int},${frac.padEnd(2, "0")}`;
}

/** Adds two decimal strings exactly (at most 2 decimals), using integer grosze. */
export function addAmounts(a: string, b: string): string {
  const toGrosze = (v: string) => {
    if (!AMOUNT.test(v)) throw new Error(`Bad amount ${v}`);
    const neg = v.startsWith("-");
    const [i, f = ""] = v.replace("-", "").split(".");
    const g = BigInt(i!) * 100n + BigInt(f.padEnd(2, "0"));
    return neg ? -g : g;
  };
  const sum = toGrosze(a) + toGrosze(b);
  const neg = sum < 0n;
  const abs = neg ? -sum : sum;
  return `${neg ? "-" : ""}${abs / 100n}.${(abs % 100n).toString().padStart(2, "0")}`;
}

function cell(v: string): string {
  // The neutral format quotes only when needed; synthetic values never contain the delimiter, quotes or line breaks.
  if (/[;"\r\n]/.test(v)) throw new Error(`Synthetic value must not need quoting: ${v}`);
  return v;
}

export function buildErpPackage(opts: {
  periodFrom: string;
  periodTo: string;
  direction: "incoming" | "outgoing";
  postingStates: ("posted" | "buffer")[];
  rows: ErpRow[];
  exportedAt: string;
}): ErpPackage {
  const { periodFrom, periodTo, direction, postingStates, rows } = opts;
  if (!DATE.test(periodFrom) || !DATE.test(periodTo) || periodTo < periodFrom) throw new Error("Invalid manifest period");
  const ids = new Set<string>();
  for (const r of rows) {
    if (!DATE.test(r.issueDate) || r.issueDate < periodFrom || r.issueDate > periodTo) throw new Error(`Row ${r.externalId} issue date ${r.issueDate} outside ${periodFrom}..${periodTo}`);
    if (r.direction !== direction) throw new Error(`Row ${r.externalId} direction ${r.direction} not declared (${direction})`);
    if (!postingStates.includes(r.postingState)) throw new Error(`Row ${r.externalId} posting state ${r.postingState} not declared`);
    if (!/^[A-Z]{3}$/.test(r.currency)) throw new Error(`Row ${r.externalId} currency ${r.currency}`);
    if (ids.has(r.externalId)) throw new Error(`Duplicate externalId ${r.externalId}`);
    ids.add(r.externalId);
  }
  const header = ["id_dok", "nr_ksef", "numer", "nip_wystawcy", "nip_nabywcy", "data_wyst", "waluta", "brutto", "stan", "kierunek"];
  const lines = [header.join(";")];
  for (const r of rows) {
    lines.push([
      r.externalId, r.ksefNumber ?? "", r.invoiceNumber, r.issuerNip, r.buyerNip, r.issueDate, r.currency,
      amountText(r.gross), r.postingState, r.direction,
    ].map(cell).join(";"));
  }
  const csv = Buffer.from(lines.join("\n") + "\n", "utf8");
  // Round-trip check: the bytes are valid UTF-8 and carry no BOM.
  if (csv[0] === 0xef || new TextDecoder("utf-8", { fatal: true }).decode(csv) !== lines.join("\n") + "\n") throw new Error("CSV is not clean UTF-8");
  const sha256 = createHash("sha256").update(csv).digest("hex");
  const manifest = {
    format: "invoiceos.erp-neutral/1",
    sourceSystem: "DEMO-ERP-E2E",
    exportedAt: opts.exportedAt,
    periodFrom,
    periodTo,
    direction,
    postingStates,
    completeness: "complete",
    recordCount: rows.length,
    file: { sha256, encoding: "utf-8", delimiter: ";", decimalSeparator: "," },
    columns: {
      externalId: "id_dok", ksefNumber: "nr_ksef", invoiceNumber: "numer", issuerNip: "nip_wystawcy", buyerNip: "nip_nabywcy",
      issueDate: "data_wyst", currency: "waluta", grossTotal: "brutto", postingState: "stan", direction: "kierunek",
    },
  };
  return { csv, manifest: Buffer.from(JSON.stringify(manifest, null, 2), "utf8"), sha256, recordCount: rows.length };
}

/** Checksum-valid synthetic NIP with the "99" prefix used by the DEMO simulator for fictitious parties. */
export function syntheticNip(seed: number): string {
  const weights = [6, 5, 7, 2, 3, 4, 5, 6, 7];
  for (let s = seed; ; s++) {
    const body = `99${String(Math.abs(s) % 10_000_000).padStart(7, "0")}`;
    const sum = [...body].reduce((acc, d, i) => acc + Number(d) * weights[i]!, 0);
    const check = sum % 11;
    if (check !== 10) return body + String(check);
  }
}
