---
id: empty-access-state-after-power-loss
title: "Studio does not start after a power loss because access-state.json is empty"
status: fixed
first-seen: 2026-12-22T11:44:00Z
last-seen: 2026-12-22T12:15:00Z
severity: blocker
category: filesystem
tags: [power-loss, state-file, access-state, restart, fsync, security]
affects:
  - backend/Infrastructure/Persistence/DurableFile.cs
  - backend/Features/Security/AccessSecurityStore.cs
  - backend/Features/Security/AccessSecurityStore.StateRecovery.cs
  - backend/Host/Program.cs
related-tasks: [AGT-5348, AGT-4570]
related-adrs: []
---

# empty-access-state-after-power-loss

**Symptom.** After a power loss the API stops at every start, or answers every
request with 500, with `Security state at '.../.security/access-state.json'
cannot be read safely`. The file has 0 bytes or ends in the middle of the JSON.
Other state files can be empty too, for example
`telemetry/structure/last-reports.json`.

**Cause.** The store wrote a temp file with `File.WriteAllText` and replaced the
state file with `File.Move`. Nothing flushed the content to the disk before the
rename, so the rename survived the power loss and the content did not
(runner-01, 2026-12-22, 11:44Z to 12:15Z; restored by hand from a backup two
days old).

**Fix (AGT-5348).** State files are replaced with `DurableFile`: temp file,
`Flush(flushToDisk: true)`, one rename, folder flush on Linux. The access store
keeps up to 24 hourly copies `.security/access-state.good-<UTC>.json` (setting
`Security:StateCopies:Keep`). When the file is empty or not readable at start,
Studio keeps it as `.security/access-state.json.damaged-<UTC>`, loads the newest
good copy, ends every sign-in session, operator session and open approval of the
copy, writes an `access-state.restore` audit entry and raises the Needs you item
"Access state restored from a copy". Changes after the copy time are lost.

**Check.**

```text
ls -l $STUDIO_DATA_DIR/workspace/.security/access-state*
grep access-state.restore $STUDIO_DATA_DIR/workspace/.security/iam-audit.jsonl
```

**Without a good copy** the start stops with one message:
`Studio cannot start: the access state '...' is empty and no good copy
(access-state.good-*.json) exists in '...'. Nothing was changed. Restore
access-state.json from a backup, then start Studio again.` Restore the file from
a backup ([studio-backup-restore](../../setup/studio-backup-restore.md)) and
start again. A file that cannot be opened at all (permissions, disk errors) is
not treated as damage: repair the host and restart.

## Occurrences

| Date | Host | What happened | Outcome |
|---|---|---|---|
| 2026-12-22 | runner-01 | Power supply failure; `access-state.json` and `last-reports.json` had 0 bytes; API crashed at every start | Restored by hand from a two-day-old backup; AGT-5348 |
