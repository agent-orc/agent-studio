# Script index

This index covers scripts at the repository root and under `scripts/`, plus
scripts at the frontend root and under `frontend/scripts/`. It includes
support modules and script tests. Frontend lint parity fixtures are listed in
the [parity expectations](../frontend/scripts/lint/parity/expected-findings.json).

See the [contribution guide](../docs/start/contribution-and-style-guide.html)
for repository conventions and the [frontend package scripts](../frontend/package.json)
for supported frontend commands. Update this index when adding, moving or
retiring a script in these directories.

## Repository root

- [`api.sh`](../api.sh) checks port ownership before start, status, stop and
  restart. On Linux it tries `lsof`, `ss`, then `netstat`. When all three are
  absent, it reads IPv4 and IPv6 listeners from `/proc/net/tcp` and
  `/proc/net/tcp6` and matches socket inodes to `/proc/<pid>/fd` links.
  If a listener on the requested port has no visible owner in this scan,
  the command names the occupied port and exits with an error.
- [`install.sh`](../install.sh)
- [`update-service.sh`](../update-service.sh)

## General scripts

Run `node scripts/lint-repository.mjs` from the repository root to check
documentation index coverage, Windows process spawns, the task-api skill, and the product scenario.
Run `npm --prefix frontend run lint` for the frontend lint manifest.

- [`agent-check-remote`](agent-check-remote)
- [`agent-check.py`](agent-check.py)
- [`agent-check.sh`](agent-check.sh)
- [`agent-check.test.py`](agent-check.test.py)
- [`agent-host-resource-governance.sh`](agent-host-resource-governance.sh)
- [`agent_check_scope.py`](agent_check_scope.py) plans the scope of the self-check. It reads the guard classes per place from [`agent-check-guard-readers.json`](../backend.Tests/Architecture/agent-check-guard-readers.json).
- [`api-port-files.test.sh`](api-port-files.test.sh)
- [`api-prebuilt-start.test.sh`](api-prebuilt-start.test.sh)
- [`api-proc-listeners.test.sh`](api-proc-listeners.test.sh)
- [`api-start-windows-launcher.test.sh`](api-start-windows-launcher.test.sh)
- [`backfill-cycle-time-completions.mjs`](backfill-cycle-time-completions.mjs)
- [`backfill-cycle-time-completions.test.mjs`](backfill-cycle-time-completions.test.mjs)
- [`base-product-start.sh`](base-product-start.sh)
- [`check-doc-index.mjs`](check-doc-index.mjs) checks index coverage against the [baseline](doc-index-baseline.txt).
- [`check-doc-index.test.mjs`](check-doc-index.test.mjs)
- [`check-public-docs.mjs`](check-public-docs.mjs)
- [`check-public-docs.test.mjs`](check-public-docs.test.mjs)
- [`check-release-build.sh`](check-release-build.sh)
- [`compose-bootstrap.test.sh`](compose-bootstrap.test.sh)
- [`compose-distributed-bootstrap.sh`](compose-distributed-bootstrap.sh)
- [`compose-rotate-credentials.sh`](compose-rotate-credentials.sh)
- [`compose-rotate.sh`](compose-rotate.sh)
- [`compose-runner-bootstrap.sh`](compose-runner-bootstrap.sh)
- [`compose-secret-bootstrap.sh`](compose-secret-bootstrap.sh)
- [`compose-smoke-test.sh`](compose-smoke-test.sh)
- [`compose-smoke-version.test.sh`](compose-smoke-version.test.sh)
- [`compose-smoke-vm-test.sh`](compose-smoke-vm-test.sh)
- [`compose-upgrade-test.sh`](compose-upgrade-test.sh)
- [`concept-e2e-cli.mjs`](concept-e2e-cli.mjs)
- [`concept-e2e-fixture.sh`](concept-e2e-fixture.sh)
- [`concept-e2e-fixture.test.sh`](concept-e2e-fixture.test.sh)
- [`container-image-contracts.test.sh`](container-image-contracts.test.sh)
- [`control-plane-topology-test.sh`](control-plane-topology-test.sh)
- [`deploy-lifecycle-e2e-fixture.sh`](deploy-lifecycle-e2e-fixture.sh)
- [`deployment-story-publication.test.mjs`](deployment-story-publication.test.mjs)
- [`dispatch-conflicts-backfill.sh`](dispatch-conflicts-backfill.sh)
- [`docker-scenario-images.sh`](docker-scenario-images.sh)
- [`docker-scenario-images.test.sh`](docker-scenario-images.test.sh)
- [`docker-scenario-retention.sh`](docker-scenario-retention.sh)
- [`e2e-source-fingerprint.sh`](e2e-source-fingerprint.sh)
- [`e2e-source-fingerprint.test.mjs`](e2e-source-fingerprint.test.mjs)
- [`enrol-host-principal.sh`](enrol-host-principal.sh)
- [`fetch-gate-artifact.sh`](fetch-gate-artifact.sh)
- [`find-free-port.mjs`](find-free-port.mjs)
- [`first-run-e2e-fixture.sh`](first-run-e2e-fixture.sh)
- [`fresh-host-recovery-drill.sh`](fresh-host-recovery-drill.sh)
- [`frontend-watchdog.sh`](frontend-watchdog.sh)
- [`generate-doc-inventory.mjs`](generate-doc-inventory.mjs)
- [`generate-project-map.mjs`](generate-project-map.mjs)
- [`generate-project-proposals.mjs`](generate-project-proposals.mjs)
- [`github-app-host-key.sh`](github-app-host-key.sh)
- [`harden-agent-runner-host.sh`](harden-agent-runner-host.sh)
- [`host-readiness-baseline.py`](host-readiness-baseline.py)
- [`host-readiness-baseline.test.py`](host-readiness-baseline.test.py)
- [`host-release-preflight.mjs`](host-release-preflight.mjs)
- [`identity-host-scripts.test.sh`](identity-host-scripts.test.sh)
- [`import-model-call-night.py`](import-model-call-night.py)
- [`install-principal-rotation.py`](install-principal-rotation.py)
- [`lint-repository.mjs`](lint-repository.mjs)
- [`measure-instance-suite.py`](measure-instance-suite.py)
- [`measure-temp-residue.sh`](measure-temp-residue.sh)
- [`model-benchmark-aggregate.mjs`](model-benchmark-aggregate.mjs)
- [`model-benchmark-aggregate.test.mjs`](model-benchmark-aggregate.test.mjs)
- [`model-call-ledger-backup.py`](model-call-ledger-backup.py)
- [`monolith-compose-smoke.sh`](monolith-compose-smoke.sh)
- [`monolith-networked-backup-browser-capture.cjs`](monolith-networked-backup-browser-capture.cjs)
- [`monolith-networked-backup-restore.plan.test.sh`](monolith-networked-backup-restore.plan.test.sh)
- [`monolith-networked-backup-restore.test.sh`](monolith-networked-backup-restore.test.sh)
- [`monolith-networked-backup-work-verify.py`](monolith-networked-backup-work-verify.py)
- [`monolith-networked-backup.test.py`](monolith-networked-backup.test.py)
- [`monolith-networked-baseline.test.py`](monolith-networked-baseline.test.py)
- [`monolith-networked-ca.test.sh`](monolith-networked-ca.test.sh)
- [`monolith-networked-compose-render.test.sh`](monolith-networked-compose-render.test.sh)
- [`monolith-networked-compose-smoke-preflight.test.sh`](monolith-networked-compose-smoke-preflight.test.sh)
- [`monolith-networked-compose-smoke.sh`](monolith-networked-compose-smoke.sh)
- [`monolith-networked-edge.test.sh`](monolith-networked-edge.test.sh)
- [`monolith-networked-firewall.test.sh`](monolith-networked-firewall.test.sh)
- [`monolith-networked-host-tools.test.py`](monolith-networked-host-tools.test.py)
- [`monolith-networked-key-escrow.test.sh`](monolith-networked-key-escrow.test.sh)
- [`monolith-networked-live-interface.test.py`](monolith-networked-live-interface.test.py)
- [`monolith-seed-cli-auth.sh`](monolith-seed-cli-auth.sh)
- [`monolith-seed-cli-auth.test.sh`](monolith-seed-cli-auth.test.sh)
- [`networked-https-e2e-key.sh`](networked-https-e2e-key.sh)
- [`networked-https-e2e-key.test.sh`](networked-https-e2e-key.test.sh)
- [`npm-frontend.sh`](npm-frontend.sh)
- [`operations-smoke.sh`](operations-smoke.sh)
- [`page-speed-capture.mjs`](page-speed-capture.mjs) measures the main pages of a running Studio with GET requests only ([page speed](../docs/operations/page-speed.md)).
- [`prepare-integration.test.mjs`](prepare-integration.test.mjs)
- [`prepare.test.mjs`](prepare.test.mjs)
- [`probe-project-repository.sh`](probe-project-repository.sh)
- [`process-spawn-guard.test.mjs`](process-spawn-guard.test.mjs)
- [`product-start-fixture-check.sh`](product-start-fixture-check.sh)
- [`reconcile-model-calls.py`](reconcile-model-calls.py)
- [`record-operator-candidate.py`](record-operator-candidate.py)
- [`record-operator-merge.sh`](record-operator-merge.sh)
- [`recovery-drill.sh`](recovery-drill.sh)
- [`register-quality-studio-coverage.mjs`](register-quality-studio-coverage.mjs)
- [`register-quality-studio-coverage.test.mjs`](register-quality-studio-coverage.test.mjs)
- [`registry-hotspots.py`](registry-hotspots.py) writes `registry-hotspots.json` and
  `registry-hotspots.md` to `--output`, defaulting to `JOB_RESULTS_DIR` or `results/`.
  With `--guard`, it prints warnings and card drafts and writes reports only
  when you supply `--output`.
- [`reissue-prompt-experiment-analysis.mjs`](reissue-prompt-experiment-analysis.mjs)
- [`reissue-prompt-experiment-analysis.test.mjs`](reissue-prompt-experiment-analysis.test.mjs)
- [`remote-runner-onboard.sh`](remote-runner-onboard.sh)
- [`remote-runner-onboard.test.sh`](remote-runner-onboard.test.sh)
- [`replay-batch-formations.sh`](replay-batch-formations.sh)
- [`reset-preparation-cache.sh`](reset-preparation-cache.sh)
- [`restart-continuity-drill.sh`](restart-continuity-drill.sh)
- [`review-build-server-isolation-probe.sh`](review-build-server-isolation-probe.sh)
- [`run-lint-steps.mjs`](run-lint-steps.mjs)
- [`scenario-remote-smoke.sh`](scenario-remote-smoke.sh)
- [`scenario.sh`](scenario.sh)
- [`scenario.test.sh`](scenario.test.sh)
- [`secret-transport.test.sh`](secret-transport.test.sh)
- [`seed-demo-workspace.mjs`](seed-demo-workspace.mjs)
- [`seed-demo-workspace.test.mjs`](seed-demo-workspace.test.mjs)
- [`serve-prebuilt-backend.sh`](serve-prebuilt-backend.sh)
- [`serve-prebuilt-backend.test.sh`](serve-prebuilt-backend.test.sh)
- [`split-backend-tests.py`](split-backend-tests.py)
- [`split-backend-tests.test.py`](split-backend-tests.test.py)
- [`stable-frontend-boot-probe.mjs`](stable-frontend-boot-probe.mjs)
- [`startup-fixture.sh`](startup-fixture.sh)
- [`sync-skills.sh`](sync-skills.sh)
- [`task-server-cutover-probe.mjs`](task-server-cutover-probe.mjs)
- [`task-server-url.sh`](task-server-url.sh)
- [`task-server-url.test.sh`](task-server-url.test.sh)
- [`test-frontend-watchdog.sh`](test-frontend-watchdog.sh)
- [`test-historical-runtime-assets.sh`](test-historical-runtime-assets.sh)
- [`test-tunnel-keeper-assets.sh`](test-tunnel-keeper-assets.sh)
- [`test-tunnel-watchdog-forced-kill.sh`](test-tunnel-watchdog-forced-kill.sh)
- [`test-update-stable.sh`](test-update-stable.sh)
- [`test_registry_hotspots.py`](test_registry_hotspots.py)
- [`tunnel-loss-drill.sh`](tunnel-loss-drill.sh)
- [`update-stable.sh`](update-stable.sh)
- [`upgrade-agent-runner-deploy.sh`](upgrade-agent-runner-deploy.sh)
- [`visual-qa-capture.mjs`](visual-qa-capture.mjs)
- [`work-container-containment-probe.sh`](work-container-containment-probe.sh)
- [`work-container-proof.sh`](work-container-proof.sh)
- [`work-container-seed.sh`](work-container-seed.sh)
- [`workload-identity-navigation.test.mjs`](workload-identity-navigation.test.mjs)
- [`worktree-test-stack.sh`](worktree-test-stack.sh)
- [`worktree-test-stack.test.sh`](worktree-test-stack.test.sh)

## Frontend root

- [`proxy.dynamic.cjs`](../frontend/proxy.dynamic.cjs)

## `scripts/api-stall-load`

- [`drive.mjs`](api-stall-load/drive.mjs)
- [`generate-workspace.mjs`](api-stall-load/generate-workspace.mjs)
- [`memory-load.sh`](api-stall-load/memory-load.sh)
- [`production-shape.mjs`](api-stall-load/production-shape.mjs)
- [`run.sh`](api-stall-load/run.sh)
- [`summarize.mjs`](api-stall-load/summarize.mjs)

## `scripts/demo-release`

- [`build-demo-release.mjs`](demo-release/build-demo-release.mjs)
- [`demo-release-lib.mjs`](demo-release/demo-release-lib.mjs)
- [`demo-release.test.mjs`](demo-release/demo-release.test.mjs)
- [`verify-demo-release.mjs`](demo-release/verify-demo-release.mjs)

## `scripts/demo-replay`

- [`seal-trace.mjs`](demo-replay/seal-trace.mjs)

## `scripts/fixtures`

- [`fake-docker-image-store.sh`](fixtures/fake-docker-image-store.sh)

## `scripts/migration`

- [`move-studio-to-server.mjs`](migration/move-studio-to-server.mjs)
- [`move-studio-to-server.sh`](migration/move-studio-to-server.sh)
- [`move-studio-to-server.test.mjs`](migration/move-studio-to-server.test.mjs)
- [`move-studio-to-server.test.sh`](migration/move-studio-to-server.test.sh)
- [`readiness-report.mjs`](migration/readiness-report.mjs)
- [`readiness-report.test.mjs`](migration/readiness-report.test.mjs)
- [`relocate-workspace-paths.mjs`](migration/relocate-workspace-paths.mjs)
- [`relocate-workspace-paths.test.mjs`](migration/relocate-workspace-paths.test.mjs)

## `scripts/operator`

- [`benchmark_backend_shards.py`](operator/benchmark_backend_shards.py)
- [`fastpath-verify-full.sh`](operator/fastpath-verify-full.sh)
- [`test_benchmark_backend_shards.py`](operator/test_benchmark_backend_shards.py)
- [`test_verify_full.py`](operator/test_verify_full.py)
- [`verify_full.py`](operator/verify_full.py)
- [`verify_full_capacity.py`](operator/verify_full_capacity.py)
- [`verify_full_reports.py`](operator/verify_full_reports.py)

## `scripts/presentation-capture`

- [`export-pinned-seed.mjs`](presentation-capture/export-pinned-seed.mjs)
- [`export-pinned-seed.test.mjs`](presentation-capture/export-pinned-seed.test.mjs)
- [`generate.sh`](presentation-capture/generate.sh)
- [`operator-page.test.mjs`](presentation-capture/operator-page.test.mjs)
- [`run-accessibility.sh`](presentation-capture/run-accessibility.sh)

## `scripts/release`

- [`changelog-section.sh`](release/changelog-section.sh)
- [`check-release-entry-points.sh`](release/check-release-entry-points.sh)
- [`extract-release-notes.sh`](release/extract-release-notes.sh)
- [`generate-build-manifest.mjs`](release/generate-build-manifest.mjs)
- [`generate-build-manifest.test.sh`](release/generate-build-manifest.test.sh)
- [`installation-card.py`](release/installation-card.py)
- [`installation-container-probe.sh`](release/installation-container-probe.sh)
- [`installation-docker-probe.sh`](release/installation-docker-probe.sh)
- [`installation-first-use.py`](release/installation-first-use.py)
- [`installation-scenarios.py`](release/installation-scenarios.py)
- [`installation-scenarios.test.py`](release/installation-scenarios.test.py)
- [`installation-windows-card.ps1`](release/installation-windows-card.ps1)
- [`installation-windows-connector-probe.ps1`](release/installation-windows-connector-probe.ps1)
- [`installation-windows-probe.ps1`](release/installation-windows-probe.ps1)
- [`installation_factor.py`](release/installation_factor.py)
- [`linux-install-script.test.sh`](release/linux-install-script.test.sh)
- [`locked-restore.test.sh`](release/locked-restore.test.sh)
- [`owner-bootstrap-install.test.sh`](release/owner-bootstrap-install.test.sh)
- [`package-release-windows.ps1`](release/package-release-windows.ps1)
- [`package-release.sh`](release/package-release.sh)
- [`product-scenario.mjs`](release/product-scenario.mjs)
- [`promote-develop-to-main.sh`](release/promote-develop-to-main.sh)
- [`promote-develop-to-main.test.sh`](release/promote-develop-to-main.test.sh)
- [`promote-images.sh`](release/promote-images.sh)
- [`promote-images.test.sh`](release/promote-images.test.sh)
- [`promotion-full-gate.sh`](release/promotion-full-gate.sh)
- [`promotion-full-gate.test.sh`](release/promotion-full-gate.test.sh)
- [`release-gate-window.sh`](release/release-gate-window.sh)
- [`release-gate-window.test.sh`](release/release-gate-window.test.sh)
- [`release-scripts.test.sh`](release/release-scripts.test.sh)
- [`release-workflow.test.py`](release/release-workflow.test.py)
- [`setup-e2e-probe.sh`](release/setup-e2e-probe.sh)
- [`simulated-install-user.py`](release/simulated-install-user.py)
- [`stable-release-chain.test.sh`](release/stable-release-chain.test.sh)
- [`test-installation-card.py`](release/test-installation-card.py)
- [`test-installation-first-use.py`](release/test-installation-first-use.py)
- [`tools-contract.test.mjs`](release/tools-contract.test.mjs)
- [`work-container-image-manifest.sh`](release/work-container-image-manifest.sh)

## `scripts/release/product-scenario`

- [`browser.mjs`](release/product-scenario/browser.mjs)
- [`config.mjs`](release/product-scenario/config.mjs)
- [`local-demo.sh`](release/product-scenario/local-demo.sh)
- [`local-owner.mjs`](release/product-scenario/local-owner.mjs)
- [`play.mjs`](release/product-scenario/play.mjs)
- [`report.mjs`](release/product-scenario/report.mjs)
- [`runner.mjs`](release/product-scenario/runner.mjs)
- [`session.mjs`](release/product-scenario/session.mjs)
- [`steps.mjs`](release/product-scenario/steps.mjs)
- [`studio-api.mjs`](release/product-scenario/studio-api.mjs)

## `scripts/release/product-scenario/test`

- [`fake-studio.mjs`](release/product-scenario/test/fake-studio.mjs)
- [`product-scenario.test.mjs`](release/product-scenario/test/product-scenario.test.mjs)

## `scripts/supervisor`

- [`dev-lifecycle.sh`](supervisor/dev-lifecycle.sh)
- [`restart-stable-after-batch.sh`](supervisor/restart-stable-after-batch.sh)
- [`resume-runner.sh`](supervisor/resume-runner.sh)
- [`run-stable-restart-watcher.sh`](supervisor/run-stable-restart-watcher.sh)
- [`run-system-review.sh`](supervisor/run-system-review.sh)
- [`system-health-check.mjs`](supervisor/system-health-check.mjs)
- [`test-restart-stable-gate-drain.sh`](supervisor/test-restart-stable-gate-drain.sh)
- [`test-restart-stable-main-advance.sh`](supervisor/test-restart-stable-main-advance.sh)
- [`test-resume-runner.sh`](supervisor/test-resume-runner.sh)
- [`test-system-health-check.sh`](supervisor/test-system-health-check.sh)

## `scripts/test-acceleration`

- [`summarize-dotnet-tests.py`](test-acceleration/summarize-dotnet-tests.py)
- [`test_summarize_dotnet_tests.py`](test-acceleration/test_summarize_dotnet_tests.py)

## `scripts/tests`

- [`test_install_principal_rotation.py`](tests/test_install_principal_rotation.py)

## `scripts/visual-docs`

- [`generate.sh`](visual-docs/generate.sh)
- [`validate.mjs`](visual-docs/validate.mjs)

## `scripts/wiki`

- [`generate-companion-metadata.mjs`](wiki/generate-companion-metadata.mjs)
- [`lint.sh`](wiki/lint.sh)
- [`new-problem.sh`](wiki/new-problem.sh)
- [`quick-check.sh`](quick-check.sh)
- [`quick-check.test.py`](quick-check.test.py)
- [`quick-warm-build.test.py`](quick-warm-build.test.py)
- [`quick-warm.mjs`](quick-warm.mjs)
- [`quick-warm.sh`](quick-warm.sh)
- [`quick-warm.test.py`](quick-warm.test.py)
- [`regenerate-index.sh`](wiki/regenerate-index.sh)

## `frontend/scripts`

- [`agt-2813-disclosure-shots.mjs`](../frontend/scripts/agt-2813-disclosure-shots.mjs)
- [`ass-1752-shots.mjs`](../frontend/scripts/ass-1752-shots.mjs)
- [`audit-components.mjs`](../frontend/scripts/audit-components.mjs)
- [`build-studio.mjs`](../frontend/scripts/build-studio.mjs)
- [`check-component-folders.mjs`](../frontend/scripts/check-component-folders.mjs)
- [`check-component-size.mjs`](../frontend/scripts/check-component-size.mjs)
- [`check-disclosure-markers.mjs`](../frontend/scripts/check-disclosure-markers.mjs)
- [`check-disclosure-markers.test.mjs`](../frontend/scripts/check-disclosure-markers.test.mjs)
- [`check-emoji.mjs`](../frontend/scripts/check-emoji.mjs)
- [`check-emoji.test.mjs`](../frontend/scripts/check-emoji.test.mjs)
- [`check-explicit-locales.mjs`](../frontend/scripts/check-explicit-locales.mjs)
- [`check-explicit-locales.test.mjs`](../frontend/scripts/check-explicit-locales.test.mjs)
- [`check-import-graph.mjs`](../frontend/scripts/check-import-graph.mjs)
- [`check-import-graph.test.mjs`](../frontend/scripts/check-import-graph.test.mjs)
- [`check-lane-strings.mjs`](../frontend/scripts/check-lane-strings.mjs)
- [`check-lane-strings.test.mjs`](../frontend/scripts/check-lane-strings.test.mjs)
- [`check-segmented-controls.mjs`](../frontend/scripts/check-segmented-controls.mjs)
- [`check-segmented-controls.test.mjs`](../frontend/scripts/check-segmented-controls.test.mjs)
- [`check-start-tests.mjs`](../frontend/scripts/check-start-tests.mjs)
- [`check-start-tests.test.mjs`](../frontend/scripts/check-start-tests.test.mjs)
- [`check-status-chips.mjs`](../frontend/scripts/check-status-chips.mjs)
- [`check-status-chips.test.mjs`](../frontend/scripts/check-status-chips.test.mjs)
- [`check-style-tokens.mjs`](../frontend/scripts/check-style-tokens.mjs)
- [`check-style-tokens.test.mjs`](../frontend/scripts/check-style-tokens.test.mjs)
- [`check-ui-library.mjs`](../frontend/scripts/check-ui-library.mjs)
- [`check-ui-library.test.mjs`](../frontend/scripts/check-ui-library.test.mjs)
- [`extract-inline-templates.mjs`](../frontend/scripts/extract-inline-templates.mjs)
- [`find-orphan-css-classes.mjs`](../frontend/scripts/find-orphan-css-classes.mjs)
- [`generate-e2e-coverage-map.mjs`](../frontend/scripts/generate-e2e-coverage-map.mjs)
- [`generate-smoke-specs.mjs`](../frontend/scripts/generate-smoke-specs.mjs)
- [`git-state-pill-shots.mjs`](../frontend/scripts/git-state-pill-shots.mjs)
- [`import-graph.mjs`](../frontend/scripts/import-graph.mjs)
- [`inject-tooltip-import.mjs`](../frontend/scripts/inject-tooltip-import.mjs)
- [`migrate-title-to-tooltip.mjs`](../frontend/scripts/migrate-title-to-tooltip.mjs)
- [`monolith-networked-browser-smoke.mjs`](../frontend/scripts/monolith-networked-browser-smoke.mjs)
- [`ngsw-navigation-urls.test.mjs`](../frontend/scripts/ngsw-navigation-urls.test.mjs)
- [`reorganize-e2e-specs.mjs`](../frontend/scripts/reorganize-e2e-specs.mjs)
- [`run-mocked-e2e.sh`](../frontend/scripts/run-mocked-e2e.sh)
- [`run-prebuilt-e2e.sh`](../frontend/scripts/run-prebuilt-e2e.sh)
- [`run-task-switch-budget.mjs`](../frontend/scripts/run-task-switch-budget.mjs)
- [`run-unit-tests.mjs`](../frontend/scripts/run-unit-tests.mjs)
- [`run-unit-tests.test.mjs`](../frontend/scripts/run-unit-tests.test.mjs)
- [`serve-prebuilt-frontend.mjs`](../frontend/scripts/serve-prebuilt-frontend.mjs)
- [`serve-prebuilt-frontend.test.mjs`](../frontend/scripts/serve-prebuilt-frontend.test.mjs)
- [`style-inventory.mjs`](../frontend/scripts/style-inventory.mjs)
- [`summarize-playwright.mjs`](../frontend/scripts/summarize-playwright.mjs)
- [`task-header-slots.test.mjs`](../frontend/scripts/task-header-slots.test.mjs)
- [`ui-api-report.mjs`](../frontend/scripts/ui-api-report.mjs)
- [`windows-tracked-paths.test.mjs`](../frontend/scripts/windows-tracked-paths.test.mjs)
- [`workflow-lanes-t6a-shots.mjs`](../frontend/scripts/workflow-lanes-t6a-shots.mjs)

## `frontend/scripts/lint`

- [`oxlint-angular-plugin.mjs`](../frontend/scripts/lint/oxlint-angular-plugin.mjs)
- [`run.mjs`](../frontend/scripts/lint/run.mjs)

## `frontend/scripts/lint/oxlint-angular`

- [`class-rules.mjs`](../frontend/scripts/lint/oxlint-angular/class-rules.mjs)
- [`dom-names.mjs`](../frontend/scripts/lint/oxlint-angular/dom-names.mjs)
- [`input-output-rules.mjs`](../frontend/scripts/lint/oxlint-angular/input-output-rules.mjs)
- [`lifecycle-rules.mjs`](../frontend/scripts/lint/oxlint-angular/lifecycle-rules.mjs)
- [`selector-rules.mjs`](../frontend/scripts/lint/oxlint-angular/selector-rules.mjs)
- [`utils.mjs`](../frontend/scripts/lint/oxlint-angular/utils.mjs)

## `frontend/scripts/lint/parity`

- [`chain.mjs`](../frontend/scripts/lint/parity/chain.mjs)
- [`lint-parity.test.mjs`](../frontend/scripts/lint/parity/lint-parity.test.mjs)

## `frontend/scripts/lint/template-lint`

- [`cli.mjs`](../frontend/scripts/lint/template-lint/cli.mjs)
- [`config.mjs`](../frontend/scripts/lint/template-lint/config.mjs)
- [`directives.mjs`](../frontend/scripts/lint/template-lint/directives.mjs)
- [`engine.mjs`](../frontend/scripts/lint/template-lint/engine.mjs)
- [`index.mjs`](../frontend/scripts/lint/template-lint/index.mjs)
- [`inline-templates.mjs`](../frontend/scripts/lint/template-lint/inline-templates.mjs)
- [`parser.mjs`](../frontend/scripts/lint/template-lint/parser.mjs)
- [`rule-utils.mjs`](../frontend/scripts/lint/template-lint/rule-utils.mjs)

## `frontend/scripts/lint/template-lint/rules`

- [`alt-text.mjs`](../frontend/scripts/lint/template-lint/rules/alt-text.mjs)
- [`banana-in-box.mjs`](../frontend/scripts/lint/template-lint/rules/banana-in-box.mjs)
- [`click-events-have-key-events.mjs`](../frontend/scripts/lint/template-lint/rules/click-events-have-key-events.mjs)
- [`conditional-complexity.mjs`](../frontend/scripts/lint/template-lint/rules/conditional-complexity.mjs)
- [`elements-content.mjs`](../frontend/scripts/lint/template-lint/rules/elements-content.mjs)
- [`eqeqeq.mjs`](../frontend/scripts/lint/template-lint/rules/eqeqeq.mjs)
- [`interactive-supports-focus.mjs`](../frontend/scripts/lint/template-lint/rules/interactive-supports-focus.mjs)
- [`label-has-associated-control.mjs`](../frontend/scripts/lint/template-lint/rules/label-has-associated-control.mjs)
- [`mouse-events-have-key-events.mjs`](../frontend/scripts/lint/template-lint/rules/mouse-events-have-key-events.mjs)
- [`no-autofocus.mjs`](../frontend/scripts/lint/template-lint/rules/no-autofocus.mjs)
- [`no-distracting-elements.mjs`](../frontend/scripts/lint/template-lint/rules/no-distracting-elements.mjs)
- [`no-empty-control-flow.mjs`](../frontend/scripts/lint/template-lint/rules/no-empty-control-flow.mjs)
- [`no-inline-styles.mjs`](../frontend/scripts/lint/template-lint/rules/no-inline-styles.mjs)
- [`no-negated-async.mjs`](../frontend/scripts/lint/template-lint/rules/no-negated-async.mjs)
- [`prefer-control-flow.mjs`](../frontend/scripts/lint/template-lint/rules/prefer-control-flow.mjs)
- [`role-has-required-aria.mjs`](../frontend/scripts/lint/template-lint/rules/role-has-required-aria.mjs)
- [`table-scope.mjs`](../frontend/scripts/lint/template-lint/rules/table-scope.mjs)
- [`valid-aria.mjs`](../frontend/scripts/lint/template-lint/rules/valid-aria.mjs)
