# ADR 0003: BFF cookie sessions with managed OIDC, MFA and CSRF protection

Status: Accepted (recorded retroactively from code, 2026-12-09)

## Context
DROP-ONE requires managed OIDC with secure cookie sessions and CSRF, MFA via the provider, no custom auth, and a same-origin SPA/BFF.
Tokens in browser storage would expose them to XSS.

## Decision (as implemented in `src/Api/Security/AuthSetup.cs`)
- The API is a BFF. The SPA is served from the same origin (`UseDefaultFiles`/`UseStaticFiles`, `MapFallbackToFile`). The browser never
  sees OIDC tokens (`SaveTokens = false`).
- OIDC: authorization code flow with PKCE (`ResponseType = code`, `UsePkce = true`), scopes `openid profile email`, callback
  `/api/auth/callback`, no userinfo call, no inbound claim mapping. Response mode and pushed authorization requests are **left at the
  ASP.NET Core defaults** (form_post response mode; PAR used when the provider's discovery document advertises it). The code does not
  configure them explicitly, and this was not verified against the production IdP (to confirm in the pentest).
- On token validation: require `sub`, a verified e-mail, and (when `RequireMfa`, which is mandatory outside Development/Testing) an `amr`
  value from `otp|mfa|hwk|swk|webauthn`. Then upsert the user and issue an application principal containing only the internal user id,
  issuer, subject, name and an MFA flag.
- Session: cookie `__Host-ios`, HttpOnly, Secure, SameSite=Lax (needed for the redirect back from the IdP), absolute lifetime
  `Auth:SessionHours` (default 10, clamped 1–24), no sliding expiration. 401/403 instead of redirects for API calls.
- Data Protection key ring shared through PostgreSQL (`app.dataprotection_keys`), each key envelope-encrypted with the platform master
  key (`DataProtectionSetup.cs`), so all instances accept each other's cookies.
- CSRF: for every unsafe `/api` method except signed webhooks, reject foreign `Origin`, then validate the antiforgery token from header
  `X-XSRF-TOKEN` (cookie `__Host-ios-af`, SameSite=Strict, obtained from `GET /api/auth/csrf`).
- Dev authentication (`Auth:Mode=Dev`, `/api/auth/dev-login`) and insecure cookies are refused at startup outside Development/Testing.
- Fallback authorization policy: every endpoint requires an authenticated principal with the internal user id unless it is explicitly
  anonymous. Authorization per office or company is evaluated per request from the DB (ADR 0002).

## Evidence
`ApiWorkflowTests.Unauthenticated_requests_are_rejected_and_csrf_is_enforced`,
`ApiHostingTests.Session_and_antiforgery_survive_across_api_instances_with_encrypted_key_ring`,
`ApiHostingTests.Spa_static_files_api_results_and_errors_all_carry_security_headers`, `KeyRingEncryptionTests`. There is **no automated
test through a real OIDC provider**. The local Keycloak realm (`infra/local/keycloak/`) is for manual and E2E use.

## Consequences
- Sessions are stateless cookies: they cannot be revoked server-side before expiry (only membership revocation, or global key revocation).
- The production IdP is not chosen yet. The MFA guarantee depends on the IdP emitting `amr` correctly.
