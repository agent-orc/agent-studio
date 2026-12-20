# Measures

Fix attempts and their status. Status vocabulary: `tried`, `applied`, `works`, `regressed`.

| Status | Date (UTC) | Measure | Owner | Outcome |
|---|---|---|---|---|
| tried | 2026-09-15 | Reduce the review role to `RUNNER_MAX_PARALLELISM=2` | operator | Stopped the deadlocks and created a 20+ card review backlog. Superseded. |
| works | 2026-09-15 | `ReviewBuildServerIsolation` applied to the candidate, baseline and preparation environments | AGT-2831 | Four concurrent attempts of one subject each report `MSBUILDDISABLENODEREUSE=1`, `DOTNET_CLI_USE_MSBUILD_SERVER=0`, `UseSharedCompilation=false` and a private `MSBUILDDEBUGPATH`. Isolated probe mode leaves zero reusable nodes and zero attempt-owned compiler servers. |
| works | 2026-09-15 | `CommandProgressWatchdog` reaps a verify command whose process tree stops consuming CPU and classifies it `ReviewInfra/NoCpuProgress` | AGT-2831 | Four attempts blocked on one host-shared handle end on the watchdog window instead of the command budget. Without the watchdog the same test was still running after 90 s against a 3600 s budget. |
| works | 2026-09-15 | `scripts/review-build-server-isolation-probe.sh` as an operator probe | AGT-2831 | Reports rendezvous-point location, adoptable node pool and per-mode leakage; writes to `$JOB_RESULTS_DIR`. |
| applied | 2026-12-20 | Per-command Roslyn server via `TestCommandEnvelope` | AGT-5217 | Two-core full rebuild on kori-docker: 198.4 s without shared compilation, 116.5 s with a private compiler ID. Peak sampled summed RSS was 5143.0 MiB and 5229.9 MiB respectively. The solution-build reservation is raised to 6 GiB. |
| applied | 2026-12-20 | Per-attempt Roslyn compiler server for detached Linux coding workers | AGT-5219 | The worker and CLI receive the persisted random ID. Exact-ID cleanup runs before result delivery and during cancellation or slot cleanup. The release build script inherits the command environment. |
