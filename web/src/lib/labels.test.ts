import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";
import { Permissions, entitlementText, has, label, reasonText, roleCeiling, vatRates } from "./labels";

describe("label", () => {
  it("returns Polish text and tone for known codes", () => {
    const [text, tone] = label("findingCode", "POSSIBLE_DUPLICATE");
    expect(text).not.toBe("POSSIBLE_DUPLICATE");
    expect(tone).toBeTypeOf("string");
  });
  it("shows unknown codes verbatim instead of guessing", () => {
    expect(label("findingCode", "SOMETHING_NEW")).toEqual(["SOMETHING_NEW", "neutral"]);
  });
  it("labels missing values as 'brak'", () => {
    expect(label("coverage", null)).toEqual(["brak", "neutral"]);
    expect(label("coverage", "")).toEqual(["brak", "neutral"]);
  });
  it("never shows unknown or incomplete coverage as good", () => {
    for (const code of ["UNKNOWN", "Unknown", "INCOMPLETE", "Incomplete", "STALE", "Stale", "NO_ACCESS", "NOT_CONNECTED"]) {
      expect(label("coverage", code)[1]).not.toBe("ok");
    }
  });
});

describe("texts", () => {
  it("translates entitlement reasons and keeps unknown codes visible", () => {
    expect(entitlementText("SUBSCRIPTION_NOT_ACTIVE")).toMatch(/Subskrypcja/);
    expect(entitlementText("NEW_REASON")).toBe("NEW_REASON");
  });
  it("translates resolution reasons", () => {
    expect(reasonText(null)).toBe("—");
    expect(reasonText("NO_ACTION_REQUIRED")).not.toBe("NO_ACTION_REQUIRED");
  });
  it("marks only the server-supported VAT codes as selectable", () => {
    expect(vatRates.filter((v) => v.supported).map((v) => v.code)).toEqual(["23", "8", "5", "0 KR", "zw"]);
  });
});

describe("permissions", () => {
  it("matches the server's company permission bits", () => {
    const cs = readFileSync(resolve(__dirname, "../../../src/Domain/Security/Permissions.cs"), "utf8");
    const server = Object.fromEntries([...cs.matchAll(/^\s*(\w+) = 1 << (\d+),/gm)].map((m) => [m[1], 1 << Number(m[2])]).filter(([, v]) => (v as number) < 1 << 20));
    expect(Permissions).toEqual(server);
  });
  it("applies role ceilings", () => {
    expect(has(roleCeiling.ReadOnly!, "DocumentsRead")).toBe(true);
    expect(has(roleCeiling.ReadOnly!, "DocumentsExport")).toBe(false);
    expect(has(roleCeiling.Accountant!, "ConnectionsManage")).toBe(false);
    expect(has(roleCeiling.Owner!, "ConnectionsManage")).toBe(true);
    expect(roleCeiling.SecurityAdmin).toBe(0);
    expect(roleCeiling.BillingAdmin).toBe(0);
  });
});
