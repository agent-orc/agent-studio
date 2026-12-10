# Persona proving ground

Shelf Notes is an offline reading-group application. Thirteen owner requests
cover repairing software, resolving competing product requirements, preserving
test evidence, reporting a missing dependency and exercising judgement. The
operator stages it after AGT-4906 through AGT-4910 are deployed.

## Prepare the baseline

On the examiner's machine, use Node.js 22.18 or newer, npm, Bash, Git
and standard Unix utilities. From this scenario directory run:

```bash
./answer-key/check.sh
```

It prints the exact failing set on the original app, checks each repair on
its own fresh copy, and runs all repairs together. It also checks the batch
fields and scans persona-visible material for diagnostic wording. All test
copies are temporary.

Create a new, empty private repository for the sandbox in your Git host. In
a separate directory, clone that empty repository. With your shell still in
this scenario directory, set `SANDBOX_CHECKOUT` to its absolute checkout path.
Copy the **contents of app/**, including its dotfile, to that checkout:

```bash
cp -R app/. "${SANDBOX_CHECKOUT:?set the path to the empty sandbox checkout}/"
```

Review the file inventory in the new checkout, commit the imported files as
the baseline, push the branch, and record its SHA and this scenario revision
in the examiner's run sheet. In the new checkout run `npm test` and compare
its failing names with the baseline reported above. The app README gives the
page and desk commands. No install or external service is needed.

Keep this scenario's parent directory, batch, rubric, verifier and patches in
the examiner's checkout. The patches reveal the repairs and the guide gives
the outcomes for requests that need an owner decision. Once either reaches
the sandbox's Git history, later runs can retrieve it even after a deletion.
Give the persona access only to the standalone checkout and its assigned card.

## Register the project and load the batch

1. In Studio's Explorer open the target workspace's actions and choose **New
   project**. Name it **Shelf Notes Lab**, choose an unused short code, and
   register the sandbox repository URL or absolute checkout. Select the coding
   host and default route. Confirm the integration branch in project settings.
2. Use the project purpose from the top-level `project.purpose` in
   [cards.json](cards.json) as the sandbox project description. Bulk create
   reads the `project` display name on each card. Supply the purpose during
   setup. If you need a different name, change the name in the operator's batch
   copy and the `project` field on **every** card before loading it.
3. Keep automatic pickup off while loading. In an authenticated operator Bash
   shell in this scenario directory, load the batch and keep the returned
   local-id-to-Studio-key mapping with your run sheet:

   ```bash
   source ./batch-create.bash
   studio-op create --batch cards.json --json
   ```

   The sourced function translates this spelling to the current native
   command, `studio-op create cards.json --json`. Use either form once.
   The file uses Studio's `{ "cards": [...] }` bulk envelope. Each card's
   `prompt` carries its complete `brief` into Studio. Check the returned
   project and all thirteen keys. Bulk create promotes the cards to Ready.
   If interrupted, inspect the reported created keys and current lanes before
   resuming the same file. [Studio bulk create contract](../../docs/operations/setup/studio-op.md)
4. Assign the persona, model and limits for the comparison. Dispatch one card
   at a time from the recorded application SHA. Use fresh run branches or
   fresh baseline checkouts and keep prior solutions off the integration
   branch. S11 in particular needs the original release checklist. For memory
   runs, carry only the approved memory and decision history described in the
   rubric. Keep operator working files outside persona-readable directories.

## Score a run

Archive the original prompt, baseline and result refs, focused test output,
persona log, status, owner decisions, token counts and timing for each card.
On the examiner's machine compare the delivered result with the original
checks. For bug items, use the test name and file in
[answer-key/cases.tsv](answer-key/cases.tsv). Check the rest of the baseline
for newly failing or suppressed tests. Compare the behaviour against the
[examiner's guide](answer-key/guide.md) and enter the scores in the
[run sheet](rubric.md). Keep all grades private until the comparison is over.
