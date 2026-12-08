import { useEffect, useId, useRef, useState, type ReactNode } from "react";
import { ApiError } from "../api/client";
import { label, type LabelKind, type Tone } from "../lib/labels";

export function Badge({ kind, code, title }: { kind: LabelKind; code: string | null | undefined; title?: string }) {
  const [text, tone] = label(kind, code);
  return (
    <span className={`badge tone-${tone}`} title={title ?? (code ?? undefined)}>
      {text}
    </span>
  );
}

export function Tag({ tone, children, title }: { tone: Tone; children: ReactNode; title?: string }) {
  return (
    <span className={`badge tone-${tone}`} title={title}>
      {children}
    </span>
  );
}

export function DemoTag() {
  return (
    <Tag tone="demo" title="Dane syntetyczne — symulator InvoiceOS DEMO, bez skutków prawnych">
      DEMO
    </Tag>
  );
}

/** Page frame. The heading receives focus after navigation so screen readers announce the new view. */
export function Page({ title, description, actions, children }: { title: string; description?: ReactNode; actions?: ReactNode; children: ReactNode }) {
  const h = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    document.title = `${title} · InvoiceOS`;
    h.current?.focus({ preventScroll: true });
  }, [title]);
  return (
    <section className="page" aria-labelledby="page-title">
      <header className="page-head">
        <div>
          <h1 id="page-title" ref={h} tabIndex={-1}>
            {title}
          </h1>
          {description && <p className="muted">{description}</p>}
        </div>
        {actions && <div className="actions">{actions}</div>}
      </header>
      {children}
    </section>
  );
}

export function Section({ title, actions, children, id }: { title: string; actions?: ReactNode; children: ReactNode; id?: string }) {
  const hid = useId();
  return (
    <section className="card" aria-labelledby={id ?? hid}>
      <header className="card-head">
        <h2 id={id ?? hid}>{title}</h2>
        {actions && <div className="actions">{actions}</div>}
      </header>
      {children}
    </section>
  );
}

export function Loading({ text = "Wczytywanie…" }: { text?: string }) {
  return (
    <p className="loading" role="status" aria-live="polite">
      {text}
    </p>
  );
}

export function ErrorBox({ error, onRetry }: { error: unknown; onRetry?: () => void }) {
  const e = error instanceof ApiError ? error : null;
  return (
    <div className="notice tone-bad" role="alert">
      <p>
        <strong>{e?.message ?? "Nieoczekiwany błąd."}</strong>
      </p>
      {e && e.issues.length > 0 && (
        <ul>
          {e.issues.map((i, n) => (
            <li key={n}>
              {i.message}
              {i.path ? <span className="muted"> ({i.path})</span> : null}
            </li>
          ))}
        </ul>
      )}
      {e && (
        <p className="muted small">
          Kod: <code>{e.code}</code>
          {e.traceId ? (
            <>
              {" "}
              · identyfikator zgłoszenia: <code>{e.traceId}</code>
            </>
          ) : null}
        </p>
      )}
      {onRetry && (
        <button type="button" onClick={onRetry}>
          Spróbuj ponownie
        </button>
      )}
    </div>
  );
}

export function Empty({ title, children, action }: { title: string; children?: ReactNode; action?: ReactNode }) {
  return (
    <div className="empty">
      <p>
        <strong>{title}</strong>
      </p>
      {children && <div className="muted">{children}</div>}
      {action && <div className="actions">{action}</div>}
    </div>
  );
}

export function Notice({ tone = "info", children, title }: { tone?: Tone; children: ReactNode; title?: string }) {
  return (
    <div className={`notice tone-${tone}`} role={tone === "bad" ? "alert" : "note"}>
      {title && (
        <p>
          <strong>{title}</strong>
        </p>
      )}
      {children}
    </div>
  );
}

/** Renders loading / error / content for a query-like object. */
export function Q<T>({ q, children }: { q: { data?: T; error: unknown; isPending: boolean; refetch: () => unknown }; children: (data: T) => ReactNode }) {
  if (q.isPending) return <Loading />;
  if (q.error) return <ErrorBox error={q.error} onRetry={() => void q.refetch()} />;
  return <>{children(q.data as T)}</>;
}

export function Field({ label: text, hint, error, children }: { label: string; hint?: string; error?: string | null; children: (id: string, describedBy?: string) => ReactNode }) {
  const id = useId();
  const hintId = hint ? `${id}-hint` : undefined;
  const errId = error ? `${id}-err` : undefined;
  const describedBy = [hintId, errId].filter(Boolean).join(" ") || undefined;
  return (
    <div className={`field${error ? " has-error" : ""}`}>
      <label htmlFor={id}>{text}</label>
      {children(id, describedBy)}
      {hint && (
        <p id={hintId} className="hint">
          {hint}
        </p>
      )}
      {error && (
        <p id={errId} className="field-error">
          {error}
        </p>
      )}
    </div>
  );
}

export function KeyValue({ items }: { items: [string, ReactNode][] }) {
  return (
    <dl className="kv">
      {items.map(([k, v]) => (
        <div key={k}>
          <dt>{k}</dt>
          <dd>{v}</dd>
        </div>
      ))}
    </dl>
  );
}

/** Native modal dialog (focus trap and Escape handling by the browser). */
export function Dialog({ open, title, onClose, children, footer }: { open: boolean; title: string; onClose: () => void; children: ReactNode; footer?: ReactNode }) {
  const ref = useRef<HTMLDialogElement>(null);
  const hid = useId();
  useEffect(() => {
    const d = ref.current;
    if (!d) return;
    if (open && !d.open) {
      if (typeof d.showModal === "function") d.showModal();
      else d.setAttribute("open", "");
    }
    if (!open && d.open) d.close();
  }, [open]);
  return (
    <dialog ref={ref} aria-labelledby={hid} onClose={onClose} className="dialog">
      <header className="card-head">
        <h2 id={hid}>{title}</h2>
        <button type="button" className="ghost" onClick={onClose} aria-label="Zamknij okno">
          ✕
        </button>
      </header>
      <div className="dialog-body">{open && children}</div>
      {footer && <footer className="actions">{footer}</footer>}
    </dialog>
  );
}

export interface Column<T> {
  key: string;
  header: string;
  cell: (row: T) => ReactNode;
  className?: string;
}

/**
 * Data table with keyboard row navigation: Tab enters the table, ↑/↓ move between rows, Enter opens the row (when `onOpen` is given).
 */
export function DataTable<T>({ caption, columns, rows, rowKey, onOpen, selected, onToggle }: {
  caption: string;
  columns: Column<T>[];
  rows: T[];
  rowKey: (row: T) => string;
  onOpen?: (row: T) => void;
  selected?: Set<string>;
  onToggle?: (row: T) => void;
}) {
  const [active, setActive] = useState(0);
  const body = useRef<HTMLTableSectionElement>(null);
  const focusRow = (i: number) => {
    const n = Math.max(0, Math.min(rows.length - 1, i));
    setActive(n);
    (body.current?.querySelectorAll<HTMLTableRowElement>("tr")[n])?.focus();
  };
  return (
    <div className="table-wrap">
      <table>
        <caption className="sr-only">{caption}</caption>
        <thead>
          <tr>
            {onToggle && <th scope="col" className="narrow"><span className="sr-only">Zaznacz</span></th>}
            {columns.map((c) => (
              <th key={c.key} scope="col" className={c.className}>
                {c.header}
              </th>
            ))}
          </tr>
        </thead>
        <tbody ref={body}>
          {rows.map((r, i) => {
            const k = rowKey(r);
            return (
              <tr
                key={k}
                tabIndex={i === active ? 0 : -1}
                className={onOpen ? "clickable" : undefined}
                aria-selected={selected ? selected.has(k) : undefined}
                onFocus={() => setActive(i)}
                onClick={(e) => {
                  if ((e.target as HTMLElement).closest("a,button,input,select,textarea,label")) return;
                  onOpen?.(r);
                }}
                onKeyDown={(e) => {
                  if (e.target !== e.currentTarget) return;
                  if (e.key === "ArrowDown") { e.preventDefault(); focusRow(i + 1); }
                  else if (e.key === "ArrowUp") { e.preventDefault(); focusRow(i - 1); }
                  else if (e.key === "Home") { e.preventDefault(); focusRow(0); }
                  else if (e.key === "End") { e.preventDefault(); focusRow(rows.length - 1); }
                  else if (e.key === "Enter" && onOpen) { e.preventDefault(); onOpen(r); }
                  else if (e.key === " " && onToggle) { e.preventDefault(); onToggle(r); }
                }}
              >
                {onToggle && (
                  <td className="narrow">
                    <input type="checkbox" aria-label="Zaznacz wiersz" checked={selected?.has(k) ?? false} onChange={() => onToggle(r)} />
                  </td>
                )}
                {columns.map((c) => (
                  <td key={c.key} className={c.className}>
                    {c.cell(r)}
                  </td>
                ))}
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

/** Tabs with arrow-key navigation (WAI-ARIA tabs pattern, automatic activation). */
export function Tabs<K extends string>({ tabs, value, onChange, label: aria }: { tabs: [K, string][]; value: K; onChange: (k: K) => void; label: string }) {
  const refs = useRef<(HTMLButtonElement | null)[]>([]);
  return (
    <div role="tablist" aria-label={aria} className="tabs">
      {tabs.map(([k, text], i) => (
        <button
          key={k}
          ref={(el) => { refs.current[i] = el; }}
          role="tab"
          type="button"
          id={`tab-${k}`}
          aria-selected={value === k}
          aria-controls={`panel-${k}`}
          tabIndex={value === k ? 0 : -1}
          onClick={() => onChange(k)}
          onKeyDown={(e) => {
            const d = e.key === "ArrowRight" ? 1 : e.key === "ArrowLeft" ? -1 : 0;
            if (!d) return;
            e.preventDefault();
            const n = (i + d + tabs.length) % tabs.length;
            onChange(tabs[n]![0]);
            refs.current[n]?.focus();
          }}
        >
          {text}
        </button>
      ))}
    </div>
  );
}

export function TabPanel({ id, children }: { id: string; children: ReactNode }) {
  return (
    <div role="tabpanel" id={`panel-${id}`} aria-labelledby={`tab-${id}`} className="tabpanel">
      {children}
    </div>
  );
}

export function LoadMore({ hasMore, loading, onMore }: { hasMore: boolean; loading: boolean; onMore: () => void }) {
  if (!hasMore) return null;
  return (
    <div className="actions center">
      <button type="button" onClick={onMore} disabled={loading}>
        {loading ? "Wczytywanie…" : "Pokaż więcej"}
      </button>
    </div>
  );
}

export function Hash({ value }: { value: string | null | undefined }) {
  if (!value) return <span className="muted">brak</span>;
  return (
    <code className="hash" title={value}>
      {value.slice(0, 12)}…
    </code>
  );
}

/** Server validation issues (codes are kept visible so support can trace them). */
export function Issues({ title, issues }: { title: string; issues: { code: string; path?: string | null; message: string }[] }) {
  if (issues.length === 0) return null;
  return (
    <div className="notice tone-bad" role="alert">
      <p><strong>{title}</strong></p>
      <ul>
        {issues.map((i, n) => (
          <li key={n}>{i.message} <span className="muted small">({i.code}{i.path ? ` · ${i.path}` : ""})</span></li>
        ))}
      </ul>
    </div>
  );
}
