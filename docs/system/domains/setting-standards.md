# Installation settings and project overrides

## Resolution and compatibility

An installation has one standard for each catalogue id. Studio looks for a project value first, then the owning workspace's value for autonomy or the coding emergency limit, then the installation standard. Each standard starts at its built-in value. A project can explicitly pin a value equal to its standard. Clearing that value restores inheritance, including future workspace changes. Orchestrator model and thinking-level choices retain their existing resolver.

The service returns effective project settings through `Get` and `GetAll`. The deploy store reads the same snapshot. The nullable platform fallbacks still use their existing policies, including quota waiting, the automatic reissue budget and enabling review reuse on remote execution. The effective API evaluates those fallbacks. Class K3 always requires the Owner for a Beta release. The quick-change hold line must be below its goal for every affected project. Only the Studio source project may set the scope that includes its server.

## Catalogue

The stable JSON ids below come from [SettingCatalogue.cs](../../../backend/Features/Projects/Settings/SettingCatalogue.cs). It owns the types, built-in values, readers, writers, validation and access rules. The brief switch leaves model and CLI choices with the project. Execution location accepts a local location, a supported platform class or an active service runner. The old composite runner and remote-execution fields are compatibility mirrors. Testing is a strategy string. The batch gate uses the existing complete [formation options](../../../backend/Shared/Models/BatchGateFormationOptions.cs) object and its validation, including checks for a remote gate when enabled.

| Area | Ids |
| --- | --- |
| Start | `briefCheck`, `pickupMode`, `executionLocation`, `maxParallelism` |
| Review | `testing`, `scopedReviewAfterFinding`, `scopedReviewMaximumDeltaFiles`, `requireDifferentReviewHost`, `automaticFailureContinuationsEnabled`, `maxDeliveredReviewRounds`, `maxReviewConcernRounds`, `maxAutoReissueAttempts`, `causeBreakerEnabled`, `causeBreakerAttemptThreshold`, `causeBreakerCardThreshold`, `causeBreakerWindowHours` |
| Merge | `batchGate`, `autoPushStrategy`, `integrationGateReviewReuse` |
| Acceptance | `acceptanceRailMayAccept` |
| Going live | `deployClass`, `betaReleaseBy`, `holdAutomatic`, `quickChanges`, `quickScope`, `quickChangeGoal`, `quickChangeHoldLine`, `releaseAfterGreenDeploy` |
| Orchestrator and limits | `autonomyLevel`, `codingEmergencyLimitSeconds`, `waitOnQuotaEnabled`, `waitOnQuotaThresholdMinutes`, `crashRecoveryEnabled` |
| Speech | `dailyUpdateAloud`, `readMorningRoundAloud`, `voiceConversation` |

Identity, repositories and branches, commands, credentials, deploy destinations, budgets and model routes stay project-specific. [SettingStandardsTests.cs](../../../backend.Tests/SettingStandardsTests.cs) accounts for every project property and records why each exception is local.

## Storage and migration

The installation uses `project-settings.json` in the task repository, with the existing local state fallback. On first load Studio compares each legacy project and its effective deploy choices with the built-ins. Equal values follow the standard. Other values become own values. Both workspace-capable fields retain every explicit non-null project value, including an explicit built-in. Studio keeps the original map as `project-settings.json.before-standards`. Legacy `deployments/projects/<encoded-project>/deploy-settings.json` files stay in place as recovery copies. A failed migration logs the error, keeps the loaded values available for reads and refuses to publish changes until restart and retry.

Project rows keep their existing local fields and only their own catalogue values. The reserved `$installation` entry contains the shared standards, version, changes and deploy audit entries. The service validates a complete patch under the settings lock and uses the existing atomic JSON writer once. Successful publication advances the board version. Existing single-setting writes use the same project layer, including explicit values equal to defaults. A missing optional field on the deploy route preserves that field.

A restored legacy deploy file can supply a missing project deployment on its first deploy read. Studio saves the choices and audit together and advances the version before exposing them. If a legacy deployment fails to load during migration, readable projects and deployments stay available until restart. The project with the unreadable file is [held until then](../contracts/filesystem.md#project-settings-agt-5713).

The installation entry also records pending runtime actions with the settings that require them. Studio runs each action after publication. A failed action is logged and retried on the next successful settings batch, including a repeated patch, and every minute on the authority host. The pending list survives restart. Acknowledging completed actions preserves the published version. A crash before acknowledgement can cause a repeat.

## Settings in Studio

Open Settings to compare projects across workspaces. Overview uses the shell's loaded project directory and one standards read. A dot means that the project follows the standard. A filled value identifies a stored project choice, including an explicit value equal to the standard. Choose Different to see only projects with their own values. Select a project name for all its values or select a value to edit it for that project. On a phone, scroll the table sideways to compare more settings. The names stay in view.

Expand Suggested changes and choose an action to preview its effect. When several projects can return to a standard, choose a project for each preview. Dismiss hides that suggestion in the current browser until the facts change. Use Find a setting or press `/` to look up a current name, a former name, an explanation or a workspace page.

Standards groups settings in the order a card goes through Studio. Select a setting name or the count on its right to see who sets a value and who follows the standard. More settings contains the remaining controls. Batch controls share a single stored record. Read updates aloud controls both the daily update and the morning round. Mixed means the two saved switches differ. Editing another setting preserves the two choices.

Edit one or more values and choose Preview. Studio shows the effective changes returned by the server, the projects that keep their own values and any Owner or second factor requirement. Save applies the previewed version. If another person saved first, Studio keeps the draft and refreshes the preview for another review. Changes lists recent batches. Change back previews the old values of the whole batch. Confirm Change back in the dialog to submit the revert.

## Reads

All reads return a numeric `version` and a `settings` array. Use the version from the latest read for a write. Read again after HTTP 409.

| Operation | Response |
| --- | --- |
| `GET /api/settings/standards` | Each id, type, standard, built-in, number following the standard, project overrides with values, Owner and second factor requirements. |
| `GET /api/projects/{projectName}/settings/effective` | Each id, effective value, source (`project`, `workspace` or `standard`) and standard. |
| `GET /api/settings/changes` | Up to 200 batches, newest first. Each has an id, UTC time, actor, optional project, and edits with old and new stored values. An absent value means inheritance. A revert also identifies the original change. |

## Preview and writes

Use a `changes` object keyed by catalogue id. A project value of `null` removes its override. A standard value of `null` restores its built-in fallback. Omitted ids retain their previous state.

| Operation | Request |
| --- | --- |
| `POST /api/settings/preview` | Supply `changes` and optionally `projectName` for one project. Omit the project for standards. The server validates and returns the projected impact without saving or consuming a second factor. |
| `PUT /api/settings/standards` | Supply `version` and `changes`. |
| `PUT /api/projects/{projectName}/settings/own` | Supply `version` and `changes`. The route selects the project. |
| `POST /api/settings/changes/{id}/revert` | Supply `version`. Use the id from the history read. Studio restores the previous stored choices as a new batch, applying the same validation, permission and second factor checks. |

For example, the following body previews or saves a change to the number of simultaneous cards. Replace 12 with the current version before saving.

```json
{"version":12,"changes":{"maxParallelism":4}}
```

Preview and write return `version`, `saved` and `changes`. Each change lists the affected projects, their old and new effective values, and the Owner and second factor requirements. Pinning the current value can change the source with no immediate impact. A stale version returns 409. Unknown ids, wrong types, invalid combinations, empty patches and repeated reverts return 400. An unknown project or change returns 404. Persistence errors return a server error. A refused batch applies no settings.

## Access

Reading the installation catalogue, preview and history requires workspace read access. An effective read requires project read access. Writes require settings access across the target projects. A standard or its revert covers every watched and cached project, including projects outside the current watch paths. The Owner controls automatic acceptance, deployment, release after a green deploy and speech. The existing remote execution rule applies when moving to local execution. Release after a green deploy also consumes a fresh Owner second factor for that transaction. A member without the required rights gets 403, including on revert. The same catalogue flags appear in the preview.
