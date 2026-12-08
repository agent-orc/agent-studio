# studio-op

The operator CLI of Agent Studio. Node 22 or newer, no dependencies.

```sh
npm install --global ./tools/studio-op   # or: node tools/studio-op/studio-op.mjs
studio-op auth status
```

Everything about using it lives in one place,
[docs/operations/setup/studio-op.md](../../docs/operations/setup/studio-op.md):
install (also on Windows), credentials and login, every command and its
routes, and the exit codes. The runbooks for agent sessions are the
[operator skill](../../.agents/skills/operator/SKILL.md).

Tests: `node --test tools/studio-op/test/*.test.mjs`; see
[Verification](../../docs/operations/setup/studio-op.md#verification).
