import { StrictMode } from "react";
import { render, screen } from "@testing-library/react";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { MemoryRouter, Route, Routes } from "react-router";
import { beforeEach, describe, expect, it, vi } from "vitest";

// The API client captures globalThis.fetch when it is created, so the stub must exist before the modules load.
const mock = vi.hoisted(() => {
  const state = { mode: "Dev" as "Dev" | "Oidc", authenticated: false, devLogins: 0, devLoginBody: null as unknown };
  const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const req = input instanceof Request ? input : new Request(new URL(String(input), "http://localhost"), init);
    const path = new URL(req.url).pathname;
    if (path === "/api/auth/session") return json(200, { authenticated: state.authenticated, mode: state.mode, name: null, mfa: false });
    if (path === "/api/auth/csrf") return json(200, { token: "test-token" });
    if (path === "/api/auth/dev-login" && req.method === "POST") {
      state.devLogins++;
      state.devLoginBody = await req.json();
      state.authenticated = true;
      return json(200, { id: "00000000-0000-0000-0000-000000000001" });
    }
    return json(404, { code: "NOT_FOUND_IN_TEST", title: "Nie znaleziono." });
  });
  globalThis.fetch = fetchMock as unknown as typeof fetch;
  return { state };
});

import { LoginPage } from "./Entry";

function renderLogin() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <StrictMode>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={["/login?returnUrl=%2Fo%2Fx%2Ftoday"]}>
          <Routes>
            <Route path="/login" element={<LoginPage />} />
            <Route path="/o/x/today" element={<p>Ekran główny testu</p>} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </StrictMode>,
  );
}

describe("LoginPage", () => {
  beforeEach(() => {
    mock.state.mode = "Dev";
    mock.state.authenticated = false;
    mock.state.devLogins = 0;
    mock.state.devLoginBody = null;
  });

  it("signs the synthetic local identity in once, without a login form, and continues to the return URL", async () => {
    renderLogin();
    expect(await screen.findByText("Ekran główny testu")).toBeInTheDocument();
    expect(mock.state.devLogins).toBe(1);
    expect(mock.state.devLoginBody).toEqual({ email: "dev-local@example.test", name: "Użytkownik lokalny (syntetyczny)" });
    expect(screen.queryByRole("button", { name: "Zaloguj" })).toBeNull();
  });

  it("keeps the identity-provider sign-in in OIDC mode and never calls the local dev login", async () => {
    mock.state.mode = "Oidc";
    renderLogin();
    const link = await screen.findByRole("link", { name: "Zaloguj się" });
    expect(link).toHaveAttribute("href", "/api/auth/login?returnUrl=%2Fo%2Fx%2Ftoday");
    expect(mock.state.devLogins).toBe(0);
  });
});
