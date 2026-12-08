import { parseDecimal } from "../lib/format";
import { vatRates } from "../lib/labels";

export interface LineDraft { description: string; unit: string; quantity: string; unitNetPrice: string; vatRateCode: string }

export const emptyLine = (): LineDraft => ({ description: "", unit: "szt.", quantity: "1", unitNetPrice: "", vatRateCode: "23" });

export function fromInput(l: { description: string; unit: string; quantity: number; unitNetPrice: number; vatRateCode: string }): LineDraft {
  return { description: l.description, unit: l.unit, quantity: String(l.quantity).replace(".", ","), unitNetPrice: String(l.unitNetPrice).replace(".", ","), vatRateCode: l.vatRateCode };
}

/** Converts drafts to API lines; returns null when any number is not a valid decimal (nothing is rounded or computed here). */
export function toInput(lines: LineDraft[]) {
  const out = lines.map((l) => ({ description: l.description.trim(), unit: l.unit.trim(), quantity: parseDecimal(l.quantity), unitNetPrice: parseDecimal(l.unitNetPrice), vatRateCode: l.vatRateCode }));
  if (out.some((l) => l.quantity === null || l.unitNetPrice === null || !l.description || !l.unit)) return null;
  return out as { description: string; unit: string; quantity: number; unitNetPrice: number; vatRateCode: string }[];
}

export function LinesEditor({ lines, onChange, catalog }: { lines: LineDraft[]; onChange: (l: LineDraft[]) => void; catalog?: { id: string; name: string; unit: string; unitNetPrice: number; vatRateCode: string; active: boolean }[] }) {
  const set = (i: number, patch: Partial<LineDraft>) => onChange(lines.map((l, j) => (j === i ? { ...l, ...patch } : l)));
  return (
    <fieldset className="lines">
      <legend>Pozycje</legend>
      <table className="table compact">
        <caption className="sr-only">Pozycje faktury</caption>
        <thead><tr><th scope="col">Opis</th><th scope="col">J.m.</th><th scope="col">Ilość</th><th scope="col">Cena netto</th><th scope="col">VAT</th><th scope="col"><span className="sr-only">Akcje</span></th></tr></thead>
        <tbody>
          {lines.map((l, i) => {
            const qBad = l.quantity !== "" && parseDecimal(l.quantity) === null;
            const pBad = l.unitNetPrice !== "" && parseDecimal(l.unitNetPrice) === null;
            return (
              <tr key={i}>
                <td>
                  <input aria-label={`Opis pozycji ${i + 1}`} required maxLength={512} value={l.description} list={catalog ? "catalog-names" : undefined}
                    onChange={(e) => {
                      const item = catalog?.find((c) => c.active && c.name === e.target.value);
                      set(i, item ? { description: item.name, unit: item.unit, unitNetPrice: String(item.unitNetPrice).replace(".", ","), vatRateCode: item.vatRateCode } : { description: e.target.value });
                    }} />
                </td>
                <td><input aria-label={`Jednostka pozycji ${i + 1}`} required maxLength={20} size={5} value={l.unit} onChange={(e) => set(i, { unit: e.target.value })} /></td>
                <td><input aria-label={`Ilość pozycji ${i + 1}`} aria-invalid={qBad} required inputMode="decimal" size={7} value={l.quantity} onChange={(e) => set(i, { quantity: e.target.value })} /></td>
                <td><input aria-label={`Cena netto pozycji ${i + 1}`} aria-invalid={pBad} required inputMode="decimal" size={10} value={l.unitNetPrice} onChange={(e) => set(i, { unitNetPrice: e.target.value })} /></td>
                <td>
                  <select aria-label={`Stawka VAT pozycji ${i + 1}`} value={l.vatRateCode} onChange={(e) => set(i, { vatRateCode: e.target.value })}>
                    {vatRates.map((v) => <option key={v.code} value={v.code} disabled={!v.supported}>{v.label}{v.note ? ` — ${v.note}` : ""}</option>)}
                  </select>
                </td>
                <td><button type="button" disabled={lines.length === 1} onClick={() => onChange(lines.filter((_, j) => j !== i))} aria-label={`Usuń pozycję ${i + 1}`}>Usuń</button></td>
              </tr>
            );
          })}
        </tbody>
      </table>
      {catalog && <datalist id="catalog-names">{catalog.filter((c) => c.active).map((c) => <option key={c.id} value={c.name} />)}</datalist>}
      <div className="buttons">
        <button type="button" disabled={lines.length >= 1000} onClick={() => onChange([...lines, emptyLine()])}>Dodaj pozycję</button>
        <span className="muted">Kwoty i podatek oblicza serwer według zatwierdzonych zasad zaokrągleń — widoczne po walidacji.</span>
      </div>
    </fieldset>
  );
}
