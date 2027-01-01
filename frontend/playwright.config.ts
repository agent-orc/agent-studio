import { defineConfig, devices } from '@playwright/test';

/**
 * Playwright configuration for Agent Software Studio frontend E2E tests.
 *
 * Conventions (read this before writing tests):
 * - The default `npm run e2e` prepares prebuilt assets once and starts an
 *   isolated stack on dynamic ports. Direct `playwright test` retains the
 *   existing externally managed target behavior for interactive use.
 * - Externally managed targets: DEV at frontend 4010, STABLE at 4011.
 * - Choose target via env vars (in order of precedence):
 *     - PW_BASE_URL=http://...    explicit override
 *     - PW_TARGET=stable          http://localhost:4011
 *     - PW_TARGET=dev   (default) http://localhost:4010
 *   Task verification should use the isolated prebuilt stack instead.
 * - Single-browser target (chromium headless-shell) to keep the install small.
 * - Use stable selectors: prefer `data-testid="..."`, then role/label, then text.
 *   Never select by CSS class — they change with styling work.
 * - Tests must clean up any state they create (jobs, sessions). See
 *   `e2e/helpers/jobs.ts` for the API-level cleanup helpers.
 * - JobArtifactReporter activates when JOB_RESULTS_DIR env var is set (agent task orchestrator).
 *   It harvests test artifacts into <JOB_RESULTS_DIR>/playwright/ with summary index.json.
 *   Not used during local development.
 */
const pwTarget = (process.env.PW_TARGET ?? 'dev').toLowerCase();
const prebuilt = process.env.PW_PREBUILT === '1';
const profile = process.env.PW_E2E_PROFILE ?? 'standard';
const oneBoxPublication = profile === 'one-box-publication';
// Profiles served through the self-signed HTTPS test proxy.
const tls = profile === 'public-demo' || profile === 'networked-https'
  || profile === 'networked-checkout' || profile === 'networked-checkout-later' || profile === 'networked-https-demo' || profile === 'team-editor' || profile === 'run-host';
const backendPort = process.env.PW_E2E_BACKEND_PORT;
const frontendPort = process.env.PW_E2E_FRONTEND_PORT;
if (prebuilt && (!backendPort || !frontendPort || !process.env.PW_E2E_WORKSPACE)) {
  throw new Error('PW_PREBUILT=1 requires ports and an isolated PW_E2E_WORKSPACE. Run npm run e2e.');
}
const resolvedBaseUrl =
  process.env.PW_BASE_URL?.trim()
  || (pwTarget === 'stable' ? 'http://localhost:4011' : 'http://localhost:4010');

const reporters: any[] = [['list'], ['html', { open: 'never', outputFolder: 'playwright-report' }]];
// Activate job artifact reporter only when JOB_RESULTS_DIR is set (agent task orchestrator mode).
if (process.env.JOB_RESULTS_DIR) {
  reporters.push(['./e2e/helpers/job-artifact-reporter.ts']);
}

export default defineConfig({
  testDir: './e2e',
  timeout: 60_000,
  expect: { timeout: 10_000 },
  fullyParallel: false,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 1 : 0,
  failOnFlakyTests: !!process.env.CI,
  workers: 1,
  reporter: reporters,
  ...(prebuilt ? {
    globalSetup: './e2e/prebuilt-global-setup.ts',
    webServer: [
      ...(profile === 'project-registration' || oneBoxPublication ? [{
        command: 'dotnet ../task-server/bin/Debug/net10.0/task-server.dll',
        env: {
          LISTEN_URL: `http://127.0.0.1:${process.env.PW_E2E_TASK_PORT}`,
          STORE_PATH: `${process.env.PW_E2E_WORKSPACE}/task-server`, AUTH: 'bearer',
          STUDIO_AUTH_TOKEN: process.env.PW_E2E_EDGE_TOKEN!,
          OWNER_BOOTSTRAP_CODE: process.env.PW_E2E_OWNER_CODE!,
          BOOTSTRAP_RUNNER_ID: oneBoxPublication ? 'distributed-runner' : 'onboarding-coding',
          BOOTSTRAP_RUNNER_AUTH_TOKEN: process.env.PW_E2E_RUNNER_TOKEN!,
          ...(oneBoxPublication ? {
            TaskServer__UseDefaultReviewedPublication: 'true',
            BOOTSTRAP_REVIEW_RUNNER_ID: 'distributed-review-runner',
            BOOTSTRAP_REVIEW_RUNNER_AUTH_TOKEN: process.env.PW_E2E_REVIEW_TOKEN!,
            BOOTSTRAP_INTEGRATION_RUNNER_ID: 'distributed-integration-runner',
            BOOTSTRAP_INTEGRATION_RUNNER_AUTH_TOKEN: process.env.PW_E2E_INTEGRATION_TOKEN!,
            ENGINE_AUTH_TOKEN: process.env.PW_E2E_ENGINE_TOKEN!,
          } : {}),
        },
        url: `http://127.0.0.1:${process.env.PW_E2E_TASK_PORT}/readyz`, timeout: 120_000,
      }, {
        command: 'dotnet ../studio-bff/bin/Debug/net10.0/agent-studio-bff.dll',
        env: {
          ASPNETCORE_URLS: `http://127.0.0.1:${process.env.PW_E2E_BFF_PORT}`,
          TaskServer__BaseUrl: `http://127.0.0.1:${process.env.PW_E2E_TASK_PORT}`,
          TaskServer__AuthToken: process.env.PW_E2E_EDGE_TOKEN!, Studio__AllowedOrigins: resolvedBaseUrl,
        },
        url: `http://127.0.0.1:${process.env.PW_E2E_BFF_PORT}/healthz`, timeout: 120_000,
      }] : []),
      {
        command: 'bash ../scripts/serve-prebuilt-backend.sh',
        url: `http://127.0.0.1:${backendPort}/healthz`,
        timeout: Number(process.env.PW_E2E_BACKEND_STARTUP_MS ?? 100_000),
        reuseExistingServer: true,
        gracefulShutdown: { signal: 'SIGTERM' as const, timeout: 30_000 },
      },
      {
        command: `node scripts/serve-prebuilt-frontend.mjs dist/frontend/browser ${frontendPort} http://127.0.0.1:${backendPort}`,
        url: `${tls ? 'https' : 'http'}://127.0.0.1:${frontendPort}/`,
        ignoreHTTPSErrors: tls,
        timeout: 15_000,
        reuseExistingServer: true,
        gracefulShutdown: { signal: 'SIGTERM' as const, timeout: 5_000 },
      },
    ],
  } : {}),
  use: {
    baseURL: resolvedBaseUrl,
    trace: process.env.CI ? 'on-first-retry' : 'retain-on-failure',
    screenshot: 'only-on-failure',
    video: 'off',
    actionTimeout: 10_000,
    navigationTimeout: 15_000,
    serviceWorkers: 'block',
    ignoreHTTPSErrors: tls,
  },
  projects: [
    {
      name: 'chromium',
      ...(prebuilt ? {
        testMatch: profile === 'recovery' ? ['**/system/crash-recovery-prompt.spec.ts', '**/settings/first-run-checklist.spec.ts']
          : oneBoxPublication ? '**/workspace/one-box-publication.spec.ts'
          : profile === 'project-registration' ? '**/workspace/one-box-project-registration.spec.ts'
          : profile === 'ref-drift' ? '**/system/crash-recovery-prompt.spec.ts'
          : profile === 'first-run'
            ? ['**/settings/first-run-journey.spec.ts', '**/settings/first-run-off-stable-grade.spec.ts',
              '**/settings/first-run-review-host-restart.spec.ts', '**/settings/second-project-server-checkout.spec.ts',
              '**/settings/first-run-integration-release.spec.ts']
          : profile === 'concept-remote' ? '**/project/concept-remote-journey.spec.ts'
          : profile === 'deploy-lifecycle' ? '**/project/deploy-staging-retry-production-approval.spec.ts'
          : profile === 'networked-monolith' ? '**/settings/first-run-networked-monolith.spec.ts'
          : profile === 'networked-https' ? ['**/magazine/owner-notification.spec.ts', '**/security/product-session-networked-https.spec.ts', '**/security/owner-second-factor-human-pace.spec.ts', '**/security/owner-bootstrap-networked-https.spec.ts', '**/security/reviewer-role.networked-https.spec.ts', '**/security/terminal-sign-in.networked-https.spec.ts', '**/security/operator-batch.networked-https.spec.ts']
          : profile === 'networked-checkout' ? '**/security/networked-project-checkout.spec.ts'
          : profile === 'networked-checkout-later' ? '**/security/networked-project-checkout-later.spec.ts'
          : profile === 'networked-https-demo' ? '**/security/product-card-detail.spec.ts'
          : profile === 'team-editor' ? '**/team-member-team/team-editor.spec.ts'
          : profile === 'operator-cli' ? '**/operator/studio-op-operator-cli.spec.ts'
          : profile === 'run-host' ? '**/settings/run-host-enrollment.spec.ts'
          : profile === 'owner-day' ? ['**/batch-gate/owner-day-real-backend.spec.ts', '**/board/owner-day-acceptance.spec.ts', '**/task-detail/owner-day-demo-19-acceptance-refusal.spec.ts', '**/tokens/owner-day-token-usage.spec.ts', '**/usage-cockpit/subscription-week-real-receipts.spec.ts']
          : profile === 'demo' ? ['**/usage-cockpit/cockpit-integration-matrix.spec.ts', '**/project/dossier-decision-live.spec.ts',
            '**/orchestrator/chat-follow-up-queue.spec.ts', '**/orchestrator/chat-session-steering.spec.ts', '**/orchestrator/member-recipient-chip.spec.ts', '**/orchestrator/chat-second-opinion-live.spec.ts',
            '**/task-detail/concept-review-on-card.spec.ts', '**/task-detail/concept-previews-on-card.spec.ts', '**/studio-shell/increment3-*.spec.ts',
            '**/studio-shell/first-load-states.spec.ts', '**/perf/page-speed-capture.spec.ts']
          : profile === 'public-demo' ? '**/system/public-demo-shell.spec.ts' : '**/*.spec.ts',
        testIgnore: [/quick\//, profile === 'standard'
          ? /team-member-team\/team-editor\.spec\.ts|magazine\/owner-notification\.spec\.ts|workspace\/one-box-(project-registration|publication)\.spec\.ts|visual-evidence\/|board\/owner-day-acceptance\.spec\.ts|task-detail\/owner-day-demo-19-acceptance-refusal\.spec\.ts|tokens\/owner-day-token-usage\.spec\.ts|batch-gate\/owner-day-real-backend\.spec\.ts|system\/crash-recovery-prompt\.spec\.ts|settings\/first-run-journey\.spec\.ts|settings\/first-run-integration-release\.spec\.ts|settings\/first-run-review-host-restart\.spec\.ts|settings\/second-project-server-checkout\.spec\.ts|settings\/first-run-off-stable-grade\.spec\.ts|settings\/first-run-networked-monolith\.spec\.ts|settings\/run-host-enrollment\.spec\.ts|security\/(product-session-networked-https|owner-second-factor-human-pace|owner-bootstrap-networked-https|reviewer-role\.networked-https|terminal-sign-in\.networked-https|operator-batch\.networked-https|networked-project-checkout(?:-later)?|product-card-detail)\.spec\.ts|operator\/studio-op-operator-cli\.spec\.ts|usage-cockpit\/cockpit-integration-matrix\.spec\.ts|project\/(dossier-decision-live|concept-remote-journey|deploy-staging-retry-production-approval)\.spec\.ts|orchestrator\/(chat-follow-up-queue|chat-second-opinion-live|chat-session-steering|member-recipient-chip)\.spec\.ts|task-detail\/concept-(review|previews)-on-card\.spec\.ts|studio-shell\/(increment3-(shell|routes)|first-load-states)\.spec\.ts|perf\/page-speed-capture\.spec\.ts/
          : /visual-evidence\//],
      } : { testIgnore: [/quick\//, /visual-evidence\//] }),
      use: { ...devices['Desktop Chrome'], channel: undefined },
    },
    {
      name: 'visual-evidence',
      testMatch: profile === 'standard' ? /visual-evidence\/.*\.spec\.ts/
        : profile === 'demo' && process.env.PW_A11Y_PINNED_DEMO === '1'
          ? /visual-evidence\/accessibility-pinned-demo\.spec\.ts/
        : profile === 'demo' ? /visual-evidence\/(demo-result-image|design-walk)\.spec\.ts/ : /$^/,
      testIgnore: profile === 'demo' && !process.argv.some(arg => arg.includes('design-walk.spec.ts'))
        ? /design-walk\.spec\.ts/ : profile === 'standard' ? /(accessibility-pinned-demo|demo-result-image|design-walk)\.spec\.ts/ : undefined,
      use: { ...devices['Desktop Chrome'], channel: undefined, video: 'retain-on-failure' },
    },
  ],
  outputDir: 'test-results'
});
