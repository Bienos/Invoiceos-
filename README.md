# InvoiceOS — DROP ONE
One full product build, one master prompt, no separate PoCs or approval between development tasks. This is a specification and agent starter, not implemented application code.

1. Extract into a clean private repository. Use a disposable Claude Code environment with synthetic data only; no production identity, customer data, or mounted personal credentials.
2. Open `PROMPT.md` and give its contents to Claude Code. Use normal tool permissions; allow routine build/test/install operations in that isolated environment. Set up repository-scoped GitHub access. Do not grant production permissions.
3. Claude implements all Drop One deliverables, runs available checks and records blockers in BUILD_STATUS.md. Continue across tasks without waiting for phase approvals. If session ends, resume from BUILD_STATUS.md with the same prompt.
4. Review actual evidence before production. Missing KSeF TEST credentials, vendor documentation, legal/accounting review or security verification block the affected live capability, not unrelated implementation.

Current instructions: CLAUDE.md, docs/DROP-ONE.md, docs/ACCEPTANCE.md, PROMPT.md. Historical research: reference/v4.1 (non-authoritative for scope). Local compose is a starting point only. `python3 tools/check_pack.py` checks the package, not the application.
