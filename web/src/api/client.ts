import createClient, { type Middleware } from "openapi-fetch";
import type { components, paths } from "./schema";

export type S = components["schemas"];

/** Error returned by the API (RFC 7807 problem details with a stable `code`). */
export class ApiError extends Error {
  readonly status: number;
  readonly code: string;
  readonly traceId: string | null;
  readonly issues: S["ValidationIssue"][];

  constructor(status: number, code: string, message: string, traceId: string | null, issues: S["ValidationIssue"][] = []) {
    super(message);
    this.name = "ApiError";
    this.status = status;
    this.code = code;
    this.traceId = traceId;
    this.issues = issues;
  }
}

let csrfToken: string | null = null;

/** Antiforgery tokens are bound to the signed-in identity: refresh after login/logout. */
export async function refreshCsrf(): Promise<string> {
  const res = await fetch("/api/auth/csrf", { credentials: "same-origin", headers: { Accept: "application/json" } });
  if (!res.ok) throw new ApiError(res.status, "CSRF_UNAVAILABLE", "Nie udało się pobrać tokenu zabezpieczającego.", null);
  csrfToken = ((await res.json()) as S["CsrfToken"]).token;
  return csrfToken;
}

const csrf: Middleware = {
  async onRequest({ request }) {
    if (request.method !== "GET" && request.method !== "HEAD") request.headers.set("X-XSRF-TOKEN", csrfToken ?? (await refreshCsrf()));
    return request;
  },
};

// Absolute same-origin base: identical to a relative URL in the browser, and also valid where Request rejects relative URLs.
export const api = createClient<paths>({ baseUrl: globalThis.location?.origin ?? "", credentials: "same-origin", headers: { Accept: "application/json" } });
api.use(csrf);

interface Problem {
  title?: string;
  code?: string;
  traceId?: string;
  issues?: S["ValidationIssue"][];
}

function toError(response: Response, body: unknown): ApiError {
  const p = (body && typeof body === "object" ? body : {}) as Problem;
  const fallback =
    response.status === 401 ? "Sesja wygasła — zaloguj się ponownie."
    : response.status === 403 ? "Brak uprawnień do tej operacji."
    : response.status === 404 ? "Nie znaleziono."
    : response.status === 429 ? "Zbyt wiele żądań — spróbuj za chwilę."
    : response.status >= 500 ? "Błąd serwera. Operacja mogła się nie wykonać — odśwież widok przed ponowieniem."
    : "Żądanie odrzucone.";
  return new ApiError(response.status, p.code ?? `HTTP_${response.status}`, p.title ?? fallback, p.traceId ?? null, p.issues ?? []);
}

type Result<T> = { data?: T; error?: unknown; response: Response };

/** Runs a typed API call; retries once when the antiforgery token was stale. Throws ApiError on failure. */
export async function call<T>(op: () => Promise<Result<T>>): Promise<T> {
  let r: Result<T>;
  try {
    r = await op();
  } catch {
    throw new ApiError(0, "NETWORK", "Brak połączenia z serwerem. Wynik operacji jest nieznany — odśwież widok przed ponowieniem.", null);
  }
  if (!r.response.ok && (r.error as Problem | undefined)?.code === "CSRF_INVALID") {
    await refreshCsrf();
    r = await op();
  }
  if (!r.response.ok) throw toError(r.response, r.error);
  return r.data as T;
}

/** Multipart upload (imports, chart CSV). */
export async function upload<T>(url: string, form: FormData): Promise<T> {
  const send = async () =>
    fetch(url, { method: "POST", body: form, credentials: "same-origin", headers: { "X-XSRF-TOKEN": csrfToken ?? (await refreshCsrf()), Accept: "application/json" } });
  let res = await send();
  let body: unknown = await res.json().catch(() => null);
  if (!res.ok && (body as Problem | null)?.code === "CSRF_INVALID") {
    await refreshCsrf();
    res = await send();
    body = await res.json().catch(() => null);
  }
  if (!res.ok) throw toError(res, body);
  return body as T;
}
