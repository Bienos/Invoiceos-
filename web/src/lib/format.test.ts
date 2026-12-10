import { describe, expect, it } from "vitest";
import { MISSING, ago, date, decimalText, integer, money, monthBounds, parseDecimal, shortHash } from "./format";

const plain = (s: string) => s.replace(/\s/g, " ");

describe("decimalText", () => {
  it("formats exact decimal strings without floating point and never turns missing into zero", () => {
    expect(decimalText("1234567.5", 2)).toBe("1\u00a0234\u00a0567,50");
    expect(decimalText("12345678901234567.89", 2)).toBe("12\u00a0345\u00a0678\u00a0901\u00a0234\u00a0567,89");
    expect(decimalText("-40", 2)).toBe("−40,00");
    expect(decimalText("1.125")).toBe("1,125");
    expect(decimalText(null)).toBe("brak");
    expect(decimalText("abc")).toBe("abc");
  });
});

describe("money", () => {
  it("shows missing amounts as 'brak', never as zero", () => {
    expect(money(null, "PLN")).toBe(MISSING);
    expect(money(undefined, "PLN")).toBe(MISSING);
  });
  it("formats with the currency code in Polish locale", () => {
    expect(plain(money(12345.5, "PLN"))).toBe("12 345,50 PLN");
    // Polish CLDR does not group four-digit numbers.
    expect(plain(money(1234.5, "PLN"))).toBe("1234,50 PLN");
    expect(plain(money(0, "EUR"))).toBe("0,00 EUR");
  });
  it("flags an unknown currency instead of assuming PLN", () => {
    expect(plain(money(10, null))).toBe("10,00 (waluta nieznana)");
  });
});

describe("dates and counts", () => {
  it("formats ISO dates without timezone shifts", () => {
    expect(date("2026-01-31")).toBe("31.01.2026");
    expect(date(null)).toBe(MISSING);
  });
  it("formats integers and missing values", () => {
    expect(plain(integer(12345))).toBe("12 345");
    expect(integer(null)).toBe(MISSING);
  });
  it("describes freshness relative to now", () => {
    const now = new Date("2026-03-10T12:00:00Z");
    expect(ago(null, now)).toBe("nigdy");
    expect(ago("2026-03-10T11:59:30Z", now)).toBe("przed chwilą");
    expect(ago("2026-03-10T11:45:00Z", now)).toBe("15 min temu");
    expect(ago("2026-03-10T09:00:00Z", now)).toBe("3 godz. temu");
    expect(ago("2026-03-09T11:00:00Z", now)).toBe("wczoraj");
    expect(ago("2026-03-05T12:00:00Z", now)).toBe("5 dni temu");
  });
  it("computes month bounds including leap years", () => {
    expect(monthBounds("2028-02")).toEqual({ from: "2028-02-01", to: "2028-02-29" });
    expect(monthBounds("2026-02")).toEqual({ from: "2026-02-01", to: "2026-02-28" });
    expect(monthBounds("2026-12")).toEqual({ from: "2026-12-01", to: "2026-12-31" });
  });
  it("shortens hashes and marks missing ones", () => {
    expect(shortHash("abcdef0123456789")).toBe("abcdef012345…");
    expect(shortHash(null)).toBe(MISSING);
  });
});

describe("parseDecimal", () => {
  it("accepts Polish and plain notation including grouping spaces", () => {
    expect(parseDecimal("1 234,56")).toBe(1234.56);
    expect(parseDecimal("1 234,56")).toBe(1234.56);
    expect(parseDecimal("1 234,56")).toBe(1234.56);
    expect(parseDecimal("1234.56")).toBe(1234.56);
    expect(parseDecimal("-0,01")).toBe(-0.01);
    expect(parseDecimal("0,000001")).toBe(0.000001);
  });
  it("rejects anything that is not a plain decimal", () => {
    for (const bad of ["", "abc", "1,2,3", "1e5", "1.2345678", "--1", "1.", ",5", "Infinity", "0x10"]) expect(parseDecimal(bad)).toBeNull();
  });
  it("rejects values a double cannot carry exactly instead of silently rounding them", () => {
    expect(parseDecimal("123456789012345")).toBe(123456789012345);
    expect(parseDecimal("1234567890123,45")).toBe(1234567890123.45);
    expect(parseDecimal("1234567890123,456")).toBeNull();
    expect(parseDecimal("999999999999999,9")).toBeNull();
  });
  it("round-trips every accepted value through JSON unchanged", () => {
    for (const s of ["0,1", "0,2", "0,3", "100,07", "1,005", "99999999,99", "12345678901,2345"]) {
      const n = parseDecimal(s)!;
      expect(JSON.stringify(n)).toBe(s.replace(",", "."));
    }
  });
});
