# Human co-author on Studio commits

AGT-4784. Studio and its runners write commits under agent identities, so
those commits do not appear on a person's GitHub profile. The project setting
**Human co-author** adds one trailer to every commit Studio or a runner writes
for the project:

```
Co-authored-by: Robin Owner <4242+robin@users.noreply.github.com>
```

Author and committer stay the agents. Existing history is not rewritten.

## When GitHub counts the commit

GitHub counts a co-authored commit on a profile under the same conditions as a
commit the person authored:

- the trailer email is linked to the GitHub account, and
- the commit is on the repository's default branch (or `gh-pages`), and
- the repository is not a fork.

Commits that stay on `develop`, a task branch, or a runner salvage branch do not
count until they reach the default branch. Studio does not change the default
branch.

## Which address to use

Use the GitHub noreply address `<id>+<login>@users.noreply.github.com`
(GitHub: Settings, Emails, "Keep my email addresses private" shows it). It is
linked to the account and keeps a private address out of public history.

## Setting it

Only the Owner can change the setting.

- Studio UI: project Settings, card **Repository**, field **Human co-author**.
  Clear both fields to turn it off.
- Studio API: `PUT /api/projects/{project}/commit-co-author` with
  `{"name": "Robin Owner", "email": "4242+robin@users.noreply.github.com"}`.
  `{"name": null, "email": null}` clears it. The route requires
  `workspace.administer`. A half-filled pair, angle brackets or line breaks in
  the name, or an email that is not one address returns 400.
- Task Server: `PUT /api/v1/studio/projects/{project}/commit-co-author` with the
  same body; requires the `management` scope.
- `GET /api/projects/settings` returns `commitCoAuthor` (`{name, email}` or null)
  for each project.

The setting applies to commits written after the change.

## Which commits carry it

| Commit | Written by |
|---|---|
| Card commit (`AGT-123: ...`, the agent's uncommitted work) | runner, `GitWorkspace` teardown |
| Merge of the integration branch into a continuation round | runner, `GitWorkspace` preparation |
| Integration merge published by the runner integration daemon | runner, `IntegrationPublisher` |
| Integration merge (`Integrate AGT-123: ...`), its mechanical and recovery fallbacks | Studio, `GitService` |
| Net change commit (`Integrate net change from ...`) and replayed delivery commits | Studio, `GitService` |
| Post-merge train commit and batch gate merge | Studio, `GitService` |
| Platform document commits (Dossier decisions, document moves and removals) | Studio, `Git:StudioCommitIdentity` |
| Commit gate and document key commits, package release commit | Studio |

Each message gets the trailer at most once. A message that already names the
same email in a `Co-authored-by` line (any case) is left as it is, and no
trailer is added when the commit author is already that person. Rebases that
keep existing commit messages, and commits in Studio's own workspace repository
(task artifacts), are not changed.

## Runners and compatibility

The runner receives the setting with the run, as `commitCoAuthor` in the claim
or work permit acceptance and in the run spec. A runner built before AGT-4784
ignores the field and writes its commits without the trailer. A server built
before AGT-4784 sends no field, so a new runner writes no trailer either.

## After deploy

The operator sets the Agent Studio project's co-author to the owner's noreply
address. That step is not done by the change itself.
