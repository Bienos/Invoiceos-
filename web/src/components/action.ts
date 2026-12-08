import { useMutation, useQueryClient, type QueryKey } from "@tanstack/react-query";
import { ApiError } from "../api/client";
import { useToast } from "./toast";

/**
 * A user-initiated write. Shows the outcome, refreshes the affected views, and never retries by itself: after a network failure the
 * result is unknown and the user is told to refresh before repeating.
 */
export function useAction<V, R>(fn: (v: V) => Promise<R>, opts: { success?: string | ((r: R, v: V) => string); invalidate?: QueryKey[]; onSuccess?: (r: R, v: V) => void } = {}) {
  const qc = useQueryClient();
  const toast = useToast();
  return useMutation({
    mutationFn: fn,
    onSuccess: async (r, v) => {
      if (opts.success) toast("ok", typeof opts.success === "function" ? opts.success(r, v) : opts.success);
      await Promise.all((opts.invalidate ?? []).map((k) => qc.invalidateQueries({ queryKey: k })));
      opts.onSuccess?.(r, v);
    },
    onError: async (e) => {
      toast("bad", e instanceof ApiError ? `${e.message} (${e.code})` : "Operacja nie powiodła się.");
      // Server state may have changed (conflicts, partial batches): refresh what is on screen.
      await Promise.all((opts.invalidate ?? []).map((k) => qc.invalidateQueries({ queryKey: k })));
    },
  });
}
