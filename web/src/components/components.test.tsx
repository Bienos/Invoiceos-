import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import { useState } from "react";
import { DataTable } from "./ui";
import { QrCode } from "./QrCode";
import { LinesEditor, emptyLine, fromInput, toInput, type LineDraft } from "./LinesEditor";

type Row = { id: string; name: string };
const rows: Row[] = [{ id: "a", name: "Pierwszy" }, { id: "b", name: "Drugi" }, { id: "c", name: "Trzeci" }];

function Table({ onOpen }: { onOpen: (r: Row) => void }) {
  const [sel, setSel] = useState(new Set<string>());
  return (
    <DataTable caption="Test" rows={rows} rowKey={(r) => r.id} onOpen={onOpen} selected={sel}
      onToggle={(r) => setSel((s) => { const n = new Set(s); if (n.has(r.id)) n.delete(r.id); else n.add(r.id); return n; })}
      columns={[{ key: "n", header: "Nazwa", cell: (r) => r.name }]} />
  );
}

describe("DataTable keyboard navigation", () => {
  it("moves with arrows/Home/End, opens with Enter and selects with Space", async () => {
    const user = userEvent.setup();
    const onOpen = vi.fn();
    render(<Table onOpen={onOpen} />);
    const trs = screen.getAllByRole("row").slice(1);
    expect(trs.map((t) => t.tabIndex)).toEqual([0, -1, -1]);
    trs[0]!.focus();
    await user.keyboard("{ArrowDown}");
    expect(document.activeElement).toBe(trs[1]);
    await user.keyboard("{End}");
    expect(document.activeElement).toBe(trs[2]);
    await user.keyboard("{ArrowDown}");
    expect(document.activeElement).toBe(trs[2]);
    await user.keyboard("{Home}");
    expect(document.activeElement).toBe(trs[0]);
    await user.keyboard("{Enter}");
    expect(onOpen).toHaveBeenCalledWith(rows[0]);
    await user.keyboard(" ");
    expect(trs[0]).toHaveAttribute("aria-selected", "true");
    expect(screen.getAllByRole("checkbox", { name: "Zaznacz wiersz" })[0]).toBeChecked();
  });

  it("does not open the row when a control inside it is clicked", async () => {
    const user = userEvent.setup();
    const onOpen = vi.fn();
    render(<Table onOpen={onOpen} />);
    await user.click(screen.getAllByRole("checkbox")[1]!);
    expect(onOpen).not.toHaveBeenCalled();
    await user.click(screen.getByText("Trzeci"));
    expect(onOpen).toHaveBeenCalledWith(rows[2]);
  });
});

describe("QrCode", () => {
  it("renders an accessible inline SVG and the URL as text", () => {
    const url = "https://example.invalid/verify/1234567890/2026-01-31/abc";
    render(<QrCode value={url} label="Kod QR" />);
    const img = screen.getByRole("img", { name: "Kod QR" });
    expect(img.tagName.toLowerCase()).toBe("svg");
    expect(img.querySelector("path")!.getAttribute("d")!.length).toBeGreaterThan(100);
    expect(screen.getByRole("link", { name: url })).toHaveAttribute("rel", "noopener noreferrer");
  });
});

describe("LinesEditor", () => {
  const line = (p: Partial<LineDraft>): LineDraft => ({ ...emptyLine(), description: "Usługa", unitNetPrice: "100,00", ...p });

  it("converts drafts to API lines without computing anything", () => {
    expect(toInput([line({ quantity: "2,5", unitNetPrice: "1 000,10", vatRateCode: "8" })])).toEqual([
      { description: "Usługa", unit: "szt.", quantity: 2.5, unitNetPrice: 1000.1, vatRateCode: "8" },
    ]);
  });
  it("refuses incomplete or invalid lines", () => {
    expect(toInput([line({ quantity: "abc" })])).toBeNull();
    expect(toInput([line({ unitNetPrice: "" })])).toBeNull();
    expect(toInput([line({ description: "  " })])).toBeNull();
    expect(toInput([line({ unit: "" })])).toBeNull();
  });
  it("round-trips server lines into editable drafts", () => {
    const d = fromInput({ description: "X", unit: "h", quantity: 1.5, unitNetPrice: 120.25, vatRateCode: "23" });
    expect(d).toEqual({ description: "X", unit: "h", quantity: "1,5", unitNetPrice: "120,25", vatRateCode: "23" });
    expect(toInput([d])).toEqual([{ description: "X", unit: "h", quantity: 1.5, unitNetPrice: 120.25, vatRateCode: "23" }]);
  });
  it("disables unsupported VAT codes and marks invalid numbers", async () => {
    const user = userEvent.setup();
    function Host() {
      const [l, setL] = useState([line({})]);
      return <LinesEditor lines={l} onChange={setL} />;
    }
    render(<Host />);
    const vat = screen.getByRole("combobox", { name: "Stawka VAT pozycji 1" });
    const opts = [...vat.querySelectorAll("option")];
    expect(opts.filter((o) => o.disabled).map((o) => o.value)).toEqual(["0 WDT", "0 EX", "oo", "np I", "np II"]);
    const qty = screen.getByRole("textbox", { name: "Ilość pozycji 1" });
    await user.clear(qty);
    await user.type(qty, "1,2,3");
    expect(qty).toHaveAttribute("aria-invalid", "true");
    expect(screen.getByRole("button", { name: "Usuń pozycję 1" })).toBeDisabled();
    await user.click(screen.getByRole("button", { name: "Dodaj pozycję" }));
    expect(screen.getByRole("button", { name: "Usuń pozycję 1" })).toBeEnabled();
  });
});
