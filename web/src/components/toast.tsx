import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from "react";
import type { Tone } from "../lib/labels";

interface Toast {
  id: number;
  tone: Tone;
  text: string;
}

const Ctx = createContext<(tone: Tone, text: string) => void>(() => {});

let seq = 0;

/** Announces results politely (status) or assertively (errors) without moving focus. */
export function ToastProvider({ children }: { children: ReactNode }) {
  const [items, setItems] = useState<Toast[]>([]);
  const push = useCallback((tone: Tone, text: string) => {
    const id = ++seq;
    setItems((x) => [...x.slice(-3), { id, tone, text }]);
    window.setTimeout(() => setItems((x) => x.filter((t) => t.id !== id)), tone === "bad" ? 10000 : 5000);
  }, []);
  const value = useMemo(() => push, [push]);
  return (
    <Ctx.Provider value={value}>
      {children}
      <div className="toasts" role="status" aria-live="polite">
        {items.filter((t) => t.tone !== "bad").map((t) => (
          <div key={t.id} className={`toast tone-${t.tone}`}>{t.text}</div>
        ))}
      </div>
      <div className="toasts errors" role="alert" aria-live="assertive">
        {items.filter((t) => t.tone === "bad").map((t) => (
          <div key={t.id} className="toast tone-bad">{t.text}</div>
        ))}
      </div>
    </Ctx.Provider>
  );
}

export function useToast() {
  return useContext(Ctx);
}
