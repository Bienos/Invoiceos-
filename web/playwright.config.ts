import { defineConfig, devices } from "@playwright/test";

// End-to-end suite for the local Docker Compose stack (infra/local/compose.yaml). DEMO/synthetic data only.
// The journey is stateful (one office, one DEMO company, one session), so it runs serially in one worker.
// The base URL must be http://localhost:8080 (not 127.0.0.1): it is the only redirect URI registered in the local Keycloak realm.
const baseURL = process.env.E2E_BASE_URL ?? "http://localhost:8080";

export default defineConfig({
  testDir: "./e2e",
  testMatch: "**/*.spec.ts",
  fullyParallel: false,
  workers: 1,
  retries: 0,
  forbidOnly: !!process.env.CI,
  timeout: 180_000,
  expect: { timeout: 15_000 },
  outputDir: "./test-results/e2e",
  reporter: [["list"], ["json", { outputFile: "./test-results/e2e-report.json" }]],
  use: {
    baseURL,
    locale: "pl-PL",
    timezoneId: "Europe/Warsaw",
    trace: "off",
    screenshot: "only-on-failure",
    video: "off",
    actionTimeout: 15_000,
    navigationTimeout: 30_000,
  },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"] } }],
});
