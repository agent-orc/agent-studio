# Claude quota fixtures

`claude-usage-v2.1.202-api-billing.txt` is the ANSI-stripped PTY snapshot
captured from the real host CLI on 2026-07-23:

```text
claude --version
2.1.202 (Claude Code)
```

The interactive CLI was opened in an isolated temporary directory and `/usage`
was submitted. The fixture retains the quota panel text exactly as consumed by
`ClaudeQuotaProbe`; welcome-banner identity and terminal cursor-control bytes
were intentionally excluded.

`claude-usage-v2.1.354-slow-panel.json` holds raw PTY output, with control
sequences, recorded from Claude Code 2.1.354 on 2026-12-27 at 160 by 40 cells:

| Key | Output |
|---|---|
| `start` | start screen with the input line |
| `loading` | tab line and "Loading usage data…", after `/usage` |
| `numbers` | numbers painted over the loading panel 5 seconds later |
| `error` | "Couldn't load usage data" with "r to retry", painted over the loading panel |
| `retryLoading`, `retryNumbers` | the panel after pressing `r` |

The CLI ran with a temporary configuration, a made-up sign-in and a local
stand-in for the usage service, so the percentages are synthetic and there is no
account data. The working directory was replaced. The CLI repaints only changed
cells: read these recordings through `TerminalScreen`, not by removing the
control sequences.
