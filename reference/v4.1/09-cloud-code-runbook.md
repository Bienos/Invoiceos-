# 09 — Claude Code cloud runbook (human-owned)

## Hard boundaries outside the repository
Create a fresh private single-project repository, review its full history and tracked files before granting access. Never include customer data, real invoices, production credentials, logs, backups or proprietary third-party code without approval. A local-to-cloud transfer can include repository history and tracked changes. Use synthetic data only. No production GitHub/cloud roles, no production secrets, no external MCP. Limit GitHub app access to this repository. Restrict network in cloud environment settings; permit dependency retrieval only via approved setup and sources, then restrict further where feasible. Disabling VM network access does not block the model API itself. Verify settings actually in force; do not assume project JSON or local sandbox template applies in hosted cloud.

## Branches and approvals
Human establishes branch protection/rulesets: require reviewed PR and checks, prohibit direct main pushes/force push, no bypass for agent identity; protect workflow/security paths with independent reviewer. Agent shell push is denied in starter; human can explicitly publish a draft PR using the hosted UI or transfer patch after review. Do not grant merge/deploy privilege. Never place production secrets in PR jobs. Verify current GitHub permissions and hosted workflow on a harmless synthetic branch. If hosted mode requires permissions that cannot be safely scoped, use a local isolated VM instead. Do not disable guards to unblock delivery.

## Tool policy limitations
CLAUDE.md is guidance. Project permissions and pre-tool hook block selected direct operations, not arbitrary shell behavior. Build commands and packages execute code; a text pattern cannot reliably contain them. Hook does not enforce filesystem/network isolation against shell processes, cannot stop all indirect access, and cannot prove security. Direct file-write checks now reject paths outside repo and symlink targets, but are supplementary and subject to races. Managed settings example is for an administrator to validate on compatible local hosts; not installed automatically. Human-owned external permissions, isolated workspace, no sensitive material, and CI enforcement are the actual boundary. Validate effective settings and run harmless canary checks before coding; if unavailable, stop.

## Efficient session workflow
One bounded ticket per session: acceptance IDs, allowed files, non-goals, test commands, expected evidence and phase gate. Read CLAUDE.md and relevant docs only; avoid reloading entire research repeatedly. Use Plan mode for risky decisions and implementation in small diffs after human approval. Parallelize only independent tasks after stable contracts; avoid concurrent migrations or auth changes. Fresh review session inspects diff/tests without editing. Save a compact handoff: current phase, decisions, changed files, commands/results, remaining risks. Never report unrun test as passing. For missing Docker/.NET in coding VM, use separately authorized CI to run actual integration tests. No fake production auth or deployment placeholders.

## Human canary checklist
- verify single repo and no secrets in full history or environment
- verify no production role, external MCP or production network path
- verify a harmless forbidden direct edit is rejected without modifying files
- verify branch protection prevents direct main changes and no PR workflow secrets are exposed
- verify dependency versions/lockfiles and setup script before executing
- verify isolated TEST runner is separate and no response payload enters Claude
- record date, runtime version, mode, effective configuration and test outcomes; missing evidence blocks use for sensitive work

Sources: https://code.claude.com/docs/en/claude-code-on-the-web and https://code.claude.com/docs/en/settings (checked 2026-12-08).
