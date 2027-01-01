# First AGT-DEV to AGT-PROD promotion

**Readiness: pending.** KORI had no DEV Studio installation on 21 December
2026. The operator owns the first staffed window, including the live
rehearsal in step 0. Keep the promotion hold until its receipts pass.

## Decisions and inventory

AGT-4893 slice S9, with the Owner decisions of 13 December 2026, governs
this cutover.

| Decision | Operational effect |
|---|---|
| D1 | The existing installation on runner-01 becomes authoritative AGT-PROD. Keep its AGT board, cards, project registry, serving authority, workspace and backup history in place. |
| D4 | A staffed daily window follows 24 hours of qualified DEV observations. |
| D5 | Promote the exact green source revision and retained image digests. Native platform artifacts are retained and bound to that release before the window. |
| E1 | The Release manager decides under the team file. The Owner sees all promotions and can hold or override them. The Owner confirms while the role is inactive. |
| E2 | Explicit promotion approval follows the DEV soak. The gate can approve compatible releases automatically after 28 clean days without rollback, subject to all evidence checks. |

Fill in the private operator inventory at the start of the window, using the
actual paths and observed IDs. Preserve it with the operator log. Keep
credentials in their existing owner-only files.

| Item | AGT-PROD | AGT-DEV |
|---|---|---|
| Projects and cards | AGT and customer projects, registry IDs, card keys including archive, existing backups | Four rehearsal projects DFAST, DLONG, DDATA, DASSET and their retained rehearsal journals |
| Workspace and data | Existing workspace, repository roots, serving authority and backup archive IDs on runner-01 | KORI namespace studio-dev, independent studio-data and runner-state claims |
| Private deployment manifests | Networked manifest, exact plan, readiness receipt, PROD reporter token ID, PROD origin | Controller config, binding and journal, rehearsal config, environment repository clusters/dev/studio/release.env |
| Installed role releases | Capture the networked snapshot's liveIdentities, including API, web, Operations, engine, gate, native runner and review hosts | Capture Flux release record and observed API, frontend, Operations and coding/review pod images |
| Authority | Existing PROD GitHub App, provider accounts, runner enrollments, PROD studio-op profile and approved promotion identity | Separate DEV App, capped canary accounts, DEV enrollments, DEV studio-op profile and DEV deploy identity |

Use [identity setup](../setup/dev-prod-identities.md),
[DEV installation](../agt-dev/install.md), and
[continuous delivery](../agt-dev/continuous-delivery.md) to collect the
private manifests and installed role evidence. Record the current PROD
snapshot with the read-only networked deploy command. Record DEV delivery
status from the controller. Check the DEV registry using its owner read
token and every retained rehearsal journal (including archived rehearsals):

```sh
deploy/k8s/scripts/check-dev-data --token-file "$dev_read_token" --qualification "$qualification"
deploy/k8s/scripts/check-dev-isolation --inventory "$isolation_inventory"
deploy/k8s/scripts/dev-delivery --config "$dev_config" --journal "$dev_journal" status
bash deploy/networked/deploy.sh snapshot "$commit" --manifest "$manifest" > "$snapshot"
```

Repeat the --qualification argument for earlier rehearsal journals. For each
project the data check compares the actual registry identity and all visible
and archived card keys with those journals. The owner read token must see the
entire DEV registry. Review the retained release and qualification receipts
in the controller journal. Keep the original PROD workspace and backups
with their existing custody throughout this procedure.

## Staffed window

0. **Live recovery rehearsal on DEV (pending).** Once KORI is installed,
   run part 4 of [promotion and rollback](promotion-and-rollback.md#4-incompatible-downgrade-restore-or-forward-fix-and-rehearsal).
   Exercise compatible retained-image rollback, partial worker recovery and
   return to the exact candidate. Exercise incompatible downgrade refusal
   with the lower-schema release, then verify maintenance restore or forward
   fix on DEV. Retain the DEV rollback and convergence receipts, exact
   predecessor and candidate identities, worker settlement and reader
   evidence, the expected schema refusal, backup ID, verified restore,
   old-format archive reads and W3 journal replay. Use the
   [rehearsal receipt commands](../agt-dev/receipts.md). A missing or red
   receipt holds readiness. The fixture rehearsal of AGT-5036 is recorded
   in the rollback playbook. Restart the candidate soak after the live
   rehearsal and schedule the promotion in the next eligible staffed window.
1. Verify inventory and isolation. Qualify W1 to W4 and the four injections,
   canary and retirement. Require the exact green source release, continuous
   qualifying 24-hour observations, exact convergence and healthy metrics
   (G1 to G3). Reserve the candidate with the DEV controller. Prepare retained
   native artifacts and digest mirrors, current private PROD offline
   preflight, backup and restore, quiet-point and admission checks (G4).
2. Follow [approval and switch](promotion-and-rollback.md#2-approve-verify-and-hold-g5)
   using the actual private manifest, request, plan, commit and journal.
   Run the proposal, obtain the exact Release manager or Owner decision,
   then consume that decision through the networked deploy gate. Keep
   the Owner informed. The server-first switch verifies the edge and the
   four server image identities before proceeding to workers. Verify the
   native worker mapping, worker receipts and authorized limited PROD canary
   (G5). Record the decision, plan hash, release digests and receipts.
3. Check release history and card live attribution as described below.
   Cross-check the running PROD build and the exact installed host identities
   with the promoted candidate. Read the PROD card live-state endpoint for
   delivered cards and verify ancestry attribution and pending cards. Record
   the operator outcome. On any red evidence hold further rollout, keep
   admission held where applicable and enter the rollback playbook.
4. Reopen routine admission according to the promotion and rollback
   playbook after green G5 and the intended release's worker receipts.
   The promotion adapter performs the gated reopen. Verify actual PROD
   admission on every runner and record the outcome.
5. Run the DEV outage drill below, with DEV delivery held and its work
   settled. Restore DEV through GitOps and verify convergence and isolation.
   A failed drill holds further promotions until the Owner confirms recovery.
   This outage restarts DEV qualification for the next release.

## Separate release histories and timing

From the PROD operator seat use the PROD profile and an Owner read token to
capture the Studio source project's release projection. Use the observed
DEV build commit from its version endpoint. The two histories use different
authorities: DEV's confirmed convergence journal and PROD's existing
Studio Releases projection. Neither a DEV receipt nor a newer recorded PROD
deployment can change the running PROD card attribution.

```sh
curl -fsS -H @"$prod_read_headers" "$prod_origin/api/projects/$encoded_project/studio-releases" > "$prod_releases"
curl -fsS -H @"$prod_read_headers" "$prod_origin/api/system/version" > "$prod_version"
curl -fsS -H @"$dev_read_headers" "$dev_origin/api/system/version" > "$dev_version"
dev_commit=$(jq -er .commit "$dev_version")
deploy/k8s/scripts/release-history --dev-journal "$dev_journal" --prod-releases "$prod_releases" --prod-version "$prod_version" --dev-commit "$dev_commit"
```

The header files contain the corresponding Authorization header and are
owner-only. The encoded project is the URL-encoded PROD source project
handle. The history command checks PROD's running build against the projection's
runningRevision and reports its runningRelease tag. The PROD projection exposes
each card's verified live state through
/api/projects/{project}/studio-releases/cards/{key}. Check the existing
Releases page using the PROD profile. DEV's runningRevision comes from the
actual API observation, and its history includes confirmed convergences,
including rollback occurrences.

To compare integration-to-DEV and integration-to-PROD seconds for the same
exact commit, set integrated_at to the verified integration record timestamp
in UTC and commit to the corresponding full green wave SHA:

```sh
deploy/k8s/scripts/release-history --dev-journal "$dev_journal" --prod-releases "$prod_releases" --prod-version "$prod_version" --dev-commit "$dev_commit" --commit "$commit" --integrated-at "$integrated_at"
```

Timing uses the first confirmed DEV convergence and first measured PROD
deploy occurrence at or after integration. Null means no measured occurrence.
Build baselines and first observations do not supply a deploy duration.

## DEV outage drill

Run on the operator seat with an operator-authorized environment repository
SSH identity. The environment template reserves studio.yaml for the
operator. Use the existing DEV controller binding and a read-only KORI
observer context with read access to Flux Kustomizations, DEV Deployments and
DEV pods. The script commits a Flux replica patch affecting only
clusters/dev/studio/studio.yaml, confirms that Flux applied the environment
commit and the six DEV deployments have zero replicas and no DEV pods remain.
It checks PROD observations before and during the outage. No cluster mutation
credential is needed.

Use the supplied read-only observer on the operator seat. Set prod_profile
to the actual PROD studio-op profile config path, reporter_id to the installed
ProdPromotion:ReporterTokenId, and commit to the verified running PROD SHA.
The observer reads the project registry, active and paged archived cards,
studio-op hosts, the PROD health and version endpoints, and the reporter
token inventory. Its output includes the reporter ID, target, origin and
SHA-256 fingerprint of the owner-only deploy credential. It uses the PROD
profile read credential for requests.

```sh
observer_argv=$(jq -nc --arg script "$(pwd)/deploy/k8s/scripts/observe-prod-outage" --arg manifest "$manifest" --arg profile "$prod_profile" --arg reporter "$reporter_id" --arg commit "$commit" '[$script,"--manifest",$manifest,"--profile",$profile,"--reporter-id",$reporter,"--expected-commit",$commit]')
```

The observation maps are cardOwnership (card key to project ID),
runnerAdmission (runner ID to mode), and deployIdentity (reporter identity
and credential fingerprint). A custom operator observer can use the same
contract to include additional installation-specific identities.

Nonzero observer exit or unavailable observations fail the drill. The three
maps must be nonempty and contain stable identities and modes. Exclude
volatile timestamps and health counters from them. Retain the underlying
observations privately. The observer remains operator-controlled and uses no
DEV deploy credential for PROD reads.

```sh
deploy/k8s/scripts/dev-delivery --config "$dev_config" --journal "$dev_journal" hold
deploy/k8s/scripts/drill-dev-outage --dry-run --config "$dev_config" --journal "$dev_journal" --observe-command "$observer_argv" --result "$dry_result"
deploy/k8s/scripts/drill-dev-outage --config "$dev_config" --journal "$dev_journal" --observe-command "$observer_argv" --result "$outage_result"
```

Use fresh result paths in the private operator log. Dry run checks the
comparison and prints the intended patch, without a Git push. A live result
records the intended outage commit before publishing it, even if the push
reply is lost. After observation, use the authorized environment repository
checkout to restore DEV by reverting that exact outage commit. Fetch and
inspect the remote branch first; if a concurrent change conflicts, hold
delivery and have the operator reconcile the patch. A pending or failed
result still requires checking whether the commit reached the remote.
Verify restored Flux convergence, exact original release, health, worker
receipts and isolation before resuming the DEV delivery controller according
to its runbook. Retain the restoration commit and receipts with the result.

## Rollback entrypoint

On red PROD evidence, keep rollout held and follow
[promotion and rollback](promotion-and-rollback.md#3-fenced-compatible-rollback-and-partial-worker-recovery).
With the original approved plan, compatible prior image and serving fence:

```sh
bash deploy/networked/deploy.sh rollback "$commit" --manifest "$manifest" --plan-file "$plan" --journal "$journal"
```

For an incompatible schema, follow part 4 of that playbook and obtain the
Owner's recovery decision. The Owner confirms the hold and eventual admission
reopen. Record the terminal promotion or recovery outcome in the operator
log. After the first green promotion, the normal deploy route is DEV-to-PROD.
