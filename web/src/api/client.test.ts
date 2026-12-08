import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

type Handler = (req: Request) => Response | Promise<Response>;

const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

async function load(handler: Handler) {
  const seen: Request[] = [];
  vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const req = input instanceof Request ? input : new Request(new URL(String(input), "http://localhost"), init);
    seen.push(req.clone());
    return handler(req);
  }));
  vi.resetModules();
  const mod = await import("./client");
  return { ...mod, seen };
}

describe("API client", () => {
  beforeEach(() => vi.unstubAllGlobals());
  afterEach(() => vi.unstubAllGlobals());

  it("sends the antiforgery token on writes and retries once when it was stale", async () => {
    let tokens = 0;
    let posts = 0;
    const { api, call, seen } = await load((req) => {
      const path = new URL(req.url).pathname;
      if (path === "/api/auth/csrf") return json(200, { token: `t${++tokens}` });
      if (path === "/api/auth/logout") {
        posts++;
        return req.headers.get("X-XSRF-TOKEN") === "t2" ? new Response(null, { status: 204 }) : json(400, { code: "CSRF_INVALID", title: "stale" });
      }
      return json(404, {});
    });
    await call(() => api.POST("/api/auth/logout"));
    expect(posts).toBe(2);
    expect(tokens).toBe(2);
    expect(seen.filter((r) => r.method === "POST").map((r) => r.headers.get("X-XSRF-TOKEN"))).toEqual(["t1", "t2"]);
  });

  it("does not send the token on reads and does not retry other failures", async () => {
    let calls = 0;
    const { api, call, ApiError, seen } = await load(() => { calls++; return json(409, { code: "VERSION_CONFLICT", title: "Zmieniono w międzyczasie", traceId: "abc" }); });
    const err = await call(() => api.GET("/api/me")).catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect(err).toMatchObject({ status: 409, code: "VERSION_CONFLICT", message: "Zmieniono w międzyczasie", traceId: "abc" });
    expect(calls).toBe(1);
    expect(seen[0]!.headers.get("X-XSRF-TOKEN")).toBeNull();
  });

  it("reports a network failure as an unknown outcome", async () => {
    const { api, call } = await load(() => { throw new TypeError("offline"); });
    await expect(call(() => api.GET("/api/me"))).rejects.toMatchObject({ code: "NETWORK", message: expect.stringMatching(/nieznany/) });
  });

  it("uses a Polish fallback message when the server sends no problem details", async () => {
    const { api, call } = await load(() => new Response("oops", { status: 503 }));
    await expect(call(() => api.GET("/api/me"))).rejects.toMatchObject({ status: 503, code: "HTTP_503", message: expect.stringMatching(/mogła się nie wykonać/) });
  });
});
