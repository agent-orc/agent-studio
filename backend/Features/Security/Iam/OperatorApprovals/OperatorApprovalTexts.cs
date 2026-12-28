namespace AgentStudio.Security;

/// <summary>
/// The plain texts of every operation that can wait for the Owner (AGT-5467):
/// one sentence, the effect, and whether it can be undone. The first text
/// whose method, route and condition fit the request is used, so a route's
/// own text stands before the general one. When the condition needs a body
/// value that cannot be read, <see cref="Unreadable"/> is used. A guard test fails for an
/// operation or a catalogued route without a text.
/// </summary>
internal static class OperatorApprovalTexts
{
    private const string Environment = "{@environmentId|an environment that is not shown}";
    private const string Lane = "{lane:@targetState|another lane}";
    private const string MoveBack = "yes, by moving the card back";
    private const string NothingChanges = "yes, because nothing changes";
    private const string NewRequest = "yes, by setting the earlier value again";
    private const string Merged = "no, once its change is in the shared version only a new change takes it back";
    private const string UsedQuota = "no, a started run has already used quota";

    /// <summary>Stands for any operation whose text depends on a body value the server cannot read (AGT-5508).</summary>
    public static readonly OperatorApprovalText Unreadable = Any("The server cannot read from this request what it will do.",
        "Read the full request at the agent before you decide.", "not known");

    /// <summary>True when a request for the operation can open an approval: it has a level, and the level is not fixed at free.</summary>
    public static bool CanWait(string operationId)
        => OperatorConfirmationLevels.Applies(operationId)
           && !(OperatorConfirmationLevels.IsFixed(operationId)
                && OperatorConfirmationLevels.Default(operationId) == OperatorConfirmationLevels.Free);

    public static IReadOnlyList<OperatorApprovalText> For(string? operationId)
        => operationId is not null && ByOperation.TryGetValue(operationId, out var texts) ? texts : [];

    private static OperatorApprovalText On(string method, string route, string sentence, string effect, string undo)
        => new(method, route, sentence, effect, undo);

    private static OperatorApprovalText Any(string sentence, string effect, string undo) => new(null, null, sentence, effect, undo);

    private static readonly IReadOnlyDictionary<string, OperatorApprovalText[]> ByOperation =
        new Dictionary<string, OperatorApprovalText[]>(StringComparer.Ordinal)
    {
        // --- Cards -----------------------------------------------------------
        [OperatorOperationIds.CardRequeue] =
        [
            On("POST", "/api/tasks/{card}/move", $"Move card {{card}} to {Lane}",
                "The card waits in that lane and can start a new run from there.", MoveBack),
            On("POST", "/api/tasks/{card}/restore-from-failed-pickup", "Put card {card} back in the queue after a failed start",
                "The card can start a new run.", MoveBack),
            On("POST", "/api/tasks/{card}/park", "Hold card {card} back from new runs",
                "The card stays in its lane and does not start until somebody releases it.", "yes, by releasing the card again"),
            On("POST", "/api/tasks/{card}/unpark", "Let card {card} start again",
                "The card is no longer held back and can start a run.", "yes, by holding the card back again"),
            On("POST", "/api/workspaces/{workspace}/team-members/{member}/operations/{operation}",
                "Let team member {member} put a card back in the queue", "The card can start a new run.", MoveBack),
            Any("Put {target} back in the queue", "The card can start a new run.", MoveBack),
        ],
        [OperatorOperationIds.CardSteer] =
        [
            On("POST", "/api/tasks/{card}/continue", "Continue card {card} with a new instruction",
                "An agent works on the card again and follows the instruction in the request.", UsedQuota),
            On("POST", "/api/operator/attention/{project}/cards/{card}/send-back", "Send card {card} back for another round",
                "The card is not accepted. An agent works on it again and follows the instruction in the request.", UsedQuota),
            Any("Continue {target} with a new instruction", "An agent works on the card again.", UsedQuota),
        ],
        [OperatorOperationIds.CardAttention] =
        [
            On("POST", "/api/tasks/{card}/attention", "Let the operator take care of card {card}",
                "Studio shows the operator as the one who looks after this card. The card itself does not change.",
                "yes, by taking the card over yourself"),
            Any("Let the operator take care of {target}", "Studio shows the operator as the one who looks after this card.",
                "yes, by taking the card over yourself"),
        ],
        [OperatorOperationIds.CardArchive] =
        [
            On("POST", "/api/tasks/{card}/move", "Archive card {card}",
                "The card leaves the board and is not worked on any more. No unfinished work is lost.",
                "yes, by restoring the card from the archive"),
            Any("Archive {target}", "The card leaves the board and is not worked on any more.", "yes, by restoring the card from the archive"),
        ],
        [OperatorOperationIds.CardArchiveOverride] =
        [
            On("POST", "/api/tasks/{card}/move", "Archive card {card} although its work is not in the shared version",
                "The card leaves the board, and its finished work is not used.",
                "yes, by restoring the card from the archive"),
            Any("Archive {target} although its work is not in the shared version", "The card leaves the board.",
                "yes, by restoring the card from the archive"),
        ],
        [OperatorOperationIds.CardAccept] =
        [
            On("POST", "/api/tasks/{card}/move", "Accept card {card}",
                "The card counts as finished. Studio does this only when its checks have passed.", Merged),
            On("POST", "/api/operator/attention/{project}/cards/{card}/accept", "Accept card {card}",
                "The card counts as finished. Studio does this only when its checks have passed.", Merged),
            Any("Accept {target}", "The card counts as finished.", Merged),
        ],
        [OperatorOperationIds.CardAcceptOverride] =
        [
            On("POST", "/api/tasks/{card}/move", "Accept card {card} although not every check has passed",
                "The card counts as finished, and the open check does not stop it any more.", Merged),
            On("POST", "/api/operator/attention/{project}/cards/{card}/accept-with-reason",
                "Accept card {card} although not every check has passed",
                "The card counts as finished, and the open check does not stop it any more.", Merged),
            On("POST", "/api/operator/attention/{project}/cards/{card}/accept-and-move-gap-with-override",
                "Accept card {card} although not every check has passed, and move the open part to another card",
                "The card counts as finished. The part that is missing is tracked on another card.", Merged),
            Any("Accept {target} although not every check has passed", "The card counts as finished.", Merged),
        ],
        [OperatorOperationIds.CardRoute] =
        [
            On("PUT", "/api/tasks/{card}/route", "Let card {card} run with {@model|another model} on {@cliType|another provider}",
                "The next run of the card uses this model. A finished run does not change.", NewRequest),
            Any("Change the model of {target}", "The next run of the card uses another model.", NewRequest),
        ],
        [OperatorOperationIds.CardExclusive] =
        [
            new("PUT", "/api/tasks/{card}/exclusive", "Let card {card} run together with other cards again",
                "The card no longer needs its project for itself.", "yes, by marking the card again") { When = "@exclusive=false" },
            On("PUT", "/api/tasks/{card}/exclusive", "Let card {card} run alone in its project",
                "While this card runs, no other card of the project starts.", "yes, by removing the mark"),
            Any("Change whether {target} runs alone", "Other cards of the project may have to wait.", NewRequest),
        ],
        [OperatorOperationIds.CardImprovement] =
        [
            On("PUT", "/api/tasks/{card}/improvement", "Set the figure that card {card} should improve",
                "After the change is live, Studio measures this figure and shows whether the card reached its target.", NewRequest),
            On("DELETE", "/api/tasks/{card}/improvement", "Remove the figure that card {card} should improve",
                "Studio no longer checks a target for this card.", "yes, by setting the figure again"),
            On("PUT", "/api/tasks/{card}/improvement/lesson", "Write what the team learned from card {card}",
                "The page Improvements and the improvement scout use this decision. An earlier one stays in the audit log.", "yes, by writing the lesson again"),
            Any("Change the figure that {target} should improve", "Studio checks another target for the card, or none.", NewRequest),
        ],
        [OperatorOperationIds.CardPromptAppend] =
        [
            On("POST", "/api/tasks/{card}/prompt/append", "Add a section to the instructions of card {card}",
                "The next run of the card also follows the added text. Read it in the request.",
                "yes, by editing the instructions before the next run"),
            Any("Add a section to the instructions of {target}", "The next run of the card also follows the added text.",
                "yes, by editing the instructions before the next run"),
        ],

        // --- Models and distribution ------------------------------------------
        [OperatorOperationIds.StepRouteSet] =
        [
            new("POST", "/api/projects/{project}/step-routes", "Test another model for review steps of project {project}",
                "Studio only calculates the result. No setting changes.", NothingChanges) { When = "@dryRun=true" },
            On("POST", "/api/projects/{project}/step-routes",
                "Use {@model|another model} for review steps of project {project}",
                "The next reviews in this project use this model for the steps named in the request.", "yes, by undoing the change"),
            On("POST", "/api/projects/{project}/step-routes/{change}/undo", "Take back model change {change} of project {project}",
                "The review steps use their earlier model again.", "yes, by setting the model again"),
            Any("Change the model of review steps in {target}", "The next reviews use another model.", "yes, by undoing the change"),
        ],
        [OperatorOperationIds.DistributionApply] =
        [
            On("POST", "/api/quota-distribution/moves", "Move {@cardKey|cards that are not shown} to {@targetCli|another provider} for a limited time",
                "The next runs of these cards use the quota of the other provider.", "yes, by undoing the move"),
            On("POST", "/api/quota-distribution/moves/{move}/undo", "Take back card move {move}",
                "The card uses its earlier provider again.", "yes, by moving the card again"),
            On("POST", "/api/quota-distribution/step-moves/{move}/undo", "Take back model move {move} of a review step",
                "The review step uses its earlier model again, unless somebody changed it since.", "yes, by setting the model again"),
            On("POST", "/api/quota-distribution/rounds/{round}/undo", "Take back all card moves of round {round}",
                "The cards of this round use their earlier provider again.", "yes, by moving the cards again"),
            Any("Change which provider runs cards in {target}", "The next runs use the quota of another provider.", "yes, by undoing the move"),
        ],
        [OperatorOperationIds.ProviderPreferenceSet] =
        [
            On("DELETE", "/api/model-selection/policy/provider-preference", "Stop preferring one provider for cards in {target}",
                "Studio chooses the provider of new and waiting cards by its normal rules again.", NewRequest),
            On("PUT", "/api/model-selection/policy/provider-preference",
                "Prefer provider {@provider|that is not shown} for new and waiting cards",
                "Studio gives new runs to this provider first and uses its quota.", "yes, by ending the preference"),
            Any("Change the preferred provider for cards in {target}", "Studio gives new runs to another provider first.", NewRequest),
        ],
        [OperatorOperationIds.RouteRequestPreview] =
        [
            On("POST", "/api/projects/{project}/operator-admission/route-change/requests",
                "Prepare a model change for {@target|a card or step} in project {project}",
                "Studio calculates the change and keeps it as a proposal. Nothing uses it yet.", NothingChanges),
            Any("Prepare a model change in {target}", "Studio keeps a proposal. Nothing uses it yet.", NothingChanges),
        ],
        [OperatorOperationIds.RouteRequestApply] =
        [
            On("POST", "/api/projects/{project}/operator-admission/route-change/requests/{request}/undo",
                "Take back the model change for {@target|a card or step} in project {project}",
                "The earlier model is used again.", "yes, by preparing and applying the change again"),
            On("POST", "/api/projects/{project}/operator-admission/route-change/requests/{request}/extend",
                "Keep the model change for {@target|a card or step} in project {project} for longer",
                "The changed model stays in use after its first end time.", "yes, by taking the model change back"),
            On("POST", "/api/projects/{project}/operator-admission/route-change/requests/{request}/apply",
                "Use another model for {@target|a card or step} in project {project}",
                "The next runs use the model named in the request until the change ends.", "yes, by taking the model change back"),
            Any("Change the model of one card or step in {target}", "The next runs use another model.", "yes, by taking the model change back"),
        ],

        // --- Goals, Dossiers, milestones ---------------------------------------
        [OperatorOperationIds.GoalChange] =
        [
            On("POST", "/api/projects/{project}/goals/{goal}/move", "Change the state of goal {goal} in project {project}",
                "The goal shows the new state, and planning follows it.", "yes, by moving the goal back"),
            On("POST", "/api/projects/{project}/goals/{goal}/milestones", "Add a milestone to goal {goal}",
                "The goal shows one more milestone.", "no, a milestone stays in the history of the goal"),
            On("PUT", "/api/projects/{project}/goals/{goal}/milestones/{milestone}", "Change milestone {milestone} of goal {goal}",
                "The goal shows the changed milestone.", NewRequest),
            On("POST", "/api/projects/{project}/goals/{goal}/milestones/{milestone}/criteria/{criterion}",
                "Update criterion {criterion} of milestone {milestone} on goal {goal}",
                "The milestone shows the new state of this criterion.", NewRequest),
            On("POST", "/api/projects/{project}/goals/{goal}/milestones/{milestone}/move", "Move the date of milestone {milestone} on goal {goal}",
                "The goal shows the new date. The earlier date stays in its history.", "yes, by moving the date back"),
            On("POST", "/api/projects/{project}/goals/{goal}/milestones/{milestone}/reach", "Mark milestone {milestone} of goal {goal} as reached",
                "The goal counts this milestone as done.", "no, the result stays in the history of the goal"),
            On("POST", "/api/projects/{project}/goals/{goal}/milestones/{milestone}/miss", "Mark milestone {milestone} of goal {goal} as missed",
                "The goal counts this milestone as missed.", "no, the result stays in the history of the goal"),
            On("PUT", "/api/projects/{project}/workbenches/{dossier}/goals", "Set the goals that Dossier {dossier} belongs to",
                "The Dossier is shown under the goals named in the request.", NewRequest),
            Any("Change a goal of {target}", "Planning follows the changed goal.", NewRequest),
        ],
        [OperatorOperationIds.DossierCreate] =
        [
            On("POST", "/api/projects/{project}/dossiers", "Create a draft Dossier in project {project}",
                "The project has one more draft document.", "yes, by deleting the draft"),
            Any("Create a draft Dossier in {target}", "The project has one more draft document.", "yes, by deleting the draft"),
        ],
        [OperatorOperationIds.DossierPublish] =
        [
            On("PUT", "/api/projects/{project}/dossiers/{dossier}/page", "Publish a new page of Dossier {dossier} in project {project}",
                "Readers see the new page instead of the earlier one.", "yes, by publishing the earlier page again"),
            Any("Publish a Dossier page in {target}", "Readers see the new page.", "yes, by publishing the earlier page again"),
        ],
        [OperatorOperationIds.DossierSet] =
        [
            On("PUT", "/api/projects/{project}/dossiers/{dossier}/fields", "Change the title or labels of Dossier {dossier} in project {project}",
                "Lists and search show the Dossier with the new values.", NewRequest),
            Any("Change the title or labels of a Dossier in {target}", "Lists and search show the new values.", NewRequest),
        ],
        [OperatorOperationIds.DossierMove] =
        [
            On("POST", "/api/projects/{project}/dossiers/{dossier}/move", "Change the status of Dossier {dossier} to {@to|another status}",
                "The Dossier shows the new status. An archived Dossier leaves the normal lists.", "yes, by setting the earlier status again"),
            Any("Change the status of a Dossier in {target}", "The Dossier shows the new status.", "yes, by setting the earlier status again"),
        ],
        [OperatorOperationIds.DossierDecision] =
        [
            On("POST", "/api/projects/{project}/dossiers/{dossier}/decisions", "Edit or confirm a decision in Dossier {dossier}",
                "The document shows the decision as the request states it, and work can follow it.", "yes, by changing the decision again"),
            Any("Edit or confirm a decision in a document of {target}", "Work can follow the decision.", "yes, by changing the decision again"),
        ],
        [OperatorOperationIds.MilestonePropose] =
        [
            On("POST", "/api/projects/{project}/milestones", "Propose a milestone for project {project}",
                "A proposal waits for confirmation. Nothing else changes.", "yes, by rejecting the proposal"),
            Any("Propose a milestone for {target}", "A proposal waits for confirmation.", "yes, by rejecting the proposal"),
        ],
        [OperatorOperationIds.MilestoneDecide] =
        [
            On("POST", "/api/projects/{project}/milestones/{milestone}/confirm", "Confirm milestone {milestone} of project {project}",
                "The milestone becomes part of the project history, and Studio records the decision.", "no"),
            On("POST", "/api/projects/{project}/milestones/{milestone}/reject", "Reject milestone {milestone} of project {project}",
                "The proposal is closed, and Studio records the decision.", "no, but the milestone can be proposed again"),
            Any("Decide a proposed milestone of {target}", "Studio records the decision.", "no"),
        ],
        [OperatorOperationIds.MilestoneSeen] =
        [
            On("POST", "/api/projects/{project}/milestones/{milestone}/seen", "Mark milestone {milestone} of project {project} as seen",
                "Studio no longer shows the milestone as new to the operator.", "no"),
            Any("Mark a milestone of {target} as seen", "Studio no longer shows it as new to the operator.", "no"),
        ],
        [OperatorOperationIds.MilestoneCourseCorrect] =
        [
            On("POST", "/api/projects/{project}/milestones/{milestone}/course-corrections",
                "Send the team lead of project {project} a correction for milestone {milestone}",
                "The team lead gets the text in the request and plans further work by it.", "no, but another correction can follow"),
            Any("Send the team lead of {target} a correction", "The team lead plans further work by it.", "no, but another correction can follow"),
        ],

        // --- Operator records ---------------------------------------------------
        [OperatorOperationIds.AttentionDismiss] =
        [
            On("POST", "/api/operator/attention/dismiss", "Dismiss {@ids|open notices} from the list of things that need you",
                "The notices disappear from the list. Their cause is not solved.",
                "no, but a notice comes back when its cause appears again"),
            Any("Dismiss notices of {target}", "The notices disappear from the list. Their cause is not solved.",
                "no, but a notice comes back when its cause appears again"),
        ],
        [OperatorOperationIds.OperatorArtifactRetry] =
        [
            Any("Build or fetch one software package again for {target}", "The host tries the same package once more.",
                "no, but the retry changes no settings"),
        ],
        [OperatorOperationIds.OperatorLogAppend] =
        [
            On("POST", "/api/projects/{project}/goals/{goal}/journal", "Add a note to the journal of goal {goal}",
                "The goal journal shows one more note.", "no, notes stay in the journal"),
            On("POST", "/api/operator/log/article", "Attach an article to the operator log of {target}",
                "The log shows the article with its entry.", "no, entries stay in the log"),
            Any("Add an entry to the operator log of {target}", "The log shows one more entry.", "no, entries stay in the log"),
        ],

        // --- Hosts ---------------------------------------------------------------
        [OperatorOperationIds.HostInspect] =
        [
            On("POST", "/api/hosts/{host}/inspect", "Read the state of host {host}", "Studio reads facts about the host.", NothingChanges),
            On("POST", "/api/clients/{host}/capabilities/reprobe", "Check again what host {host} can do",
                "Studio tests the ability named in the request and shows the new result.", NothingChanges),
            Any("Read the state of a host of {target}", "Studio reads facts about the host.", NothingChanges),
        ],
        [OperatorOperationIds.ServiceRestart] =
        [
            On("POST", "/api/hosts/{host}/restart", "Restart service {@input.service|that is not shown} on host {host}",
                "The service stops for a short time and starts again. Work that uses it can be interrupted.", "no, but the service starts again by itself"),
            Any("Restart a service of {target}", "The service stops for a short time and starts again.", "no, but the service starts again by itself"),
        ],
        [OperatorOperationIds.HostDrain] =
        [
            On("POST", "/api/hosts/{host}/drain", "Stop new work on host {host}",
                "Running work ends normally. The host takes no new work until it is resumed.", "yes, by resuming the host"),
            On("POST", "/api/clients/{host}/drain", "Stop new work on host {host}",
                "Running work ends normally. The host takes no new work until it is resumed.", "yes, by resuming the host"),
            On("POST", "/api/clients/{host}/deploy-switch", "Record that the update of host {host} has started",
                "The host stays without new work until the update is checked.", "yes, by resuming the host after the update"),
            Any("Stop new work on a host of {target}", "The host takes no new work until it is resumed.", "yes, by resuming the host"),
        ],
        [OperatorOperationIds.HostResume] =
        [
            On("POST", "/api/hosts/{host}/resume", "Let host {host} take new work again", "Studio gives runs to this host again.",
                "yes, by stopping new work on the host"),
            On("POST", "/api/clients/{host}/resume", "Let host {host} take new work again", "Studio gives runs to this host again.",
                "yes, by stopping new work on the host"),
            On("POST", "/api/clients/{host}/deploy-cancel", "Cancel the update of host {host}",
                "The host keeps its version and takes new work again.", "yes, by starting the update again"),
            Any("Let a host of {target} take new work again", "Studio gives runs to this host again.", "yes, by stopping new work on the host"),
        ],
        [OperatorOperationIds.HostLogsCollect] =
        [
            On("POST", "/api/hosts/{host}/logs", "Read the log {@input.source|that is not shown} of host {host}",
                "The operator gets a part of this log. The host does not change.", "no, the operator has then read the log"),
            Any("Read logs of a host of {target}", "The operator gets a part of the log.", "no, the operator has then read the log"),
        ],
        [OperatorOperationIds.HostConfigurationApply] =
        [
            On("POST", "/api/hosts/{host}/configuration", "Put configuration {@input.configuration|that is not shown} on host {host}",
                "The host uses the reviewed file instead of its present one.", "yes, by applying the earlier file again"),
            Any("Change the configuration of a host of {target}", "The host uses another reviewed file.", "yes, by applying the earlier file again"),
        ],
        [OperatorOperationIds.HostCertificateIssue] =
        [
            new("POST", "/api/hosts/{host}/certificates", "Renew the certificate that proves the identity of host {host}",
                "Deployments can check that they reach the right host.", "yes, by revoking the certificate") { When = "@kind=deploy-host" },
            On("POST", "/api/hosts/{host}/certificates", "Give the operator short access to host {host}",
                "The operator gets a certificate to sign in to the host. It ends by itself after a short time.", "yes, by revoking the certificate"),
            Any("Give the operator short access to a host of {target}", "The operator can sign in to the host for a short time.",
                "yes, by revoking the certificate"),
        ],
        [OperatorOperationIds.HostCertificateRevoke] =
        [
            On("POST", "/api/hosts/{host}/certificates/{certificate}/revoke", "End access certificate {certificate} for host {host}",
                "Nobody can sign in to the host with this certificate any more.", "no, but a new certificate can be issued"),
            Any("End an access certificate for a host of {target}", "Nobody can sign in with this certificate any more.",
                "no, but a new certificate can be issued"),
        ],
        [OperatorOperationIds.HostEnrollment] =
        [
            On("DELETE", "/api/clients/{host}/permanent", "Delete host {host} from Studio for good",
                "Studio forgets this host. It cannot take work any more.", "no, the host must be set up again"),
            On("DELETE", "/api/clients/{host}", "Remove host {host} from Studio",
                "The host cannot take work any more.", "no, the host must be set up again"),
            On("POST", "/api/clients/{host}/retire", "Retire host {host}",
                "Running work ends normally. After that the host takes no work any more.", "no, the host must be set up again"),
            Any("Add or remove a host of {target}", "The request decides which computer may work for Studio.", "no, the host must be set up again"),
        ],

        // --- Checks, releases and deploys -----------------------------------------
        [OperatorOperationIds.GateRerun] =
        [
            On("POST", "/api/tasks/{card}/integration/retry", "Try again to add the change of card {card} to the shared version",
                "The tests run again. When they pass, the change becomes part of the shared version.", Merged),
            On("POST", "/api/tasks/{card}/review/retry", "Review card {card} again",
                "A new review starts and replaces the result of the last one.", UsedQuota),
            On("POST", "/api/tasks/{card}/pipeline/steps/{step}/run", "Run step {step} of card {card} again",
                "The step runs once more, and the card shows the new result.", UsedQuota),
            On("POST", "/api/projects/{project}/develop-check/fresh-run", "Test the shared version of project {project} again",
                "The full tests start once more and show a new result.", UsedQuota),
            Any("Run a check of {target} again", "The check runs once more and shows a new result.", UsedQuota),
        ],
        [OperatorOperationIds.DeployRecord] =
        [
            On("POST", "/api/projects/{project}/deploy/records", "Record a deployment of commit {@toCommit|that is not shown} for project {project}",
                "The deployment history shows one more entry. Nothing is deployed.", "no, entries stay in the history"),
            On("POST", "/api/projects/{project}/deploy/version-summary", "Write what is new in commit {@commit|that is not shown} of project {project}",
                "The message to the Owner about this version uses the text. Nothing is deployed.", "yes, by writing another text"),
            Any("Record a deployment of {target}", "The deployment history shows one more entry.", "no, entries stay in the history"),
        ],
        [OperatorOperationIds.StageDeploy] =
        [
            On("POST", "/api/projects/{project}/environments/releases", "Release commit {@commit|that is not shown} of project {project} to the test environment",
                "The test environment runs this version. Production does not change.", "yes, by deploying the earlier version again"),
            On("POST", "/api/projects/{project}/deploy/releases/{release}/deployments", $"Deploy release {{release}} of project {{project}} to {Environment}",
                "This test environment runs the release. Production does not change.", "yes, by deploying the earlier version again"),
            Any("Deploy a new version of {target} to the test environment", "Production does not change.", "yes, by deploying the earlier version again"),
        ],
        [OperatorOperationIds.ProductionPromote] =
        [
            On("POST", "/api/projects/{project}/environments/promotions/approve", "Put version {@artifact|that is not shown} of project {project} into production",
                "The people who use this project get the new version.", "yes, by deploying the earlier version again"),
            On("POST", "/api/projects/{project}/deploy/releases/{release}/deployments", $"Put release {{release}} of project {{project}} into production ({Environment})",
                "The people who use this project get the new version.", "yes, by deploying the earlier version again"),
            Any("Put a new version of {target} into production", "The people who use this project get the new version.",
                "yes, by deploying the earlier version again"),
        ],
        [OperatorOperationIds.GateBypass] =
        [
            On("POST", "/api/tasks/{card}/move", $"Move card {{card}} to {Lane} without the usual checks",
                "The card takes this step although Studio has not checked its work.", MoveBack),
            On("POST", "/api/tasks/{card}/brief-check/run-anyway", "Start card {card} although its instructions have open points",
                "The check of the instructions does not hold the card back any more.", UsedQuota),
            On("POST", "/api/tasks/{card}/brief-check/skip", "Skip the check of the instructions of card {card}",
                "The card can start although nobody checked its instructions.", UsedQuota),
            On("POST", "/api/operator/attention/{project}/cards/{card}/accept-and-move-gap",
                "Accept card {card} and move the open part to another card",
                "The card counts as finished. The part that is missing is tracked on another card.", Merged),
            On("POST", "/api/tasks/{card}/merge/preview", "Show what happens when another card is joined with card {card}",
                "Studio only calculates the result.", NothingChanges),
            On("POST", "/api/tasks/{card}/merge/undo", "Separate the cards that were joined in card {card}",
                "The joined card appears on its own again.", "yes, by joining the cards again"),
            On("POST", "/api/tasks/{card}/merge", "Join card {@secondaryId|that is not shown} with card {card}",
                "One card continues with the content of both.", "yes, by separating the cards within 24 hours"),
            On("POST", "/api/tasks/{card}/external-completion", "Record card {card} as done outside Studio",
                "The card moves on with the result in the request. No agent of Studio did or checked this work.", MoveBack),
            On("POST", "/api/projects/{project}/environments/releases",
                "Release commit {@commit|that is not shown} of project {project} although its tests are not complete",
                "The test environment runs a version that Studio has not fully tested.", "yes, by deploying the earlier version again"),
            On("POST", "/api/projects/{project}/environments/promotions/approve",
                "Put version {@artifact|that is not shown} of project {project} into production although its tests are not complete",
                "The people who use this project get a version that Studio has not fully tested.", "yes, by deploying the earlier version again"),
            On("POST", "/api/projects/{project}/deploy/releases/{release}/deployments",
                $"Deploy release {{release}} of project {{project}} to {Environment} although its tests are not complete",
                "This environment runs a version that Studio has not fully tested.", "yes, by deploying the earlier version again"),
            Any("Skip a check of {target}", "The work continues although Studio has not checked it.", "no"),
        ],
        [OperatorOperationIds.DeployBlockerOverride] =
        [
            On("POST", "/api/operator/preflight/{operation}/override", "Allow the {operation} of Studio although a safety check stops it",
                "The operator may continue in spite of the problem that the check found. Running work can be interrupted.",
                "no, once the {operation} has started"),
            Any("Allow a restart or deploy in {target} although a safety check stops it", "Running work can be interrupted.", "no, once it has started"),
        ],
        [OperatorOperationIds.PostMergeStopLift] =
        [
            On("POST", "/api/projects/{project}/develop-check/lift-environment-stop", "Let project {project} continue although its last full test failed",
                "Finished work can join the shared version again. The failure counts as a fault of the test computer, not of the code.",
                "no, but the next failed test stops the project again"),
            Any("Let {target} continue although its last full test failed", "Finished work can join the shared version again.",
                "no, but the next failed test stops the project again"),
        ],

        // --- Projects, team, secrets, access --------------------------------------
        [OperatorOperationIds.HostedGitCreate] =
        [
            On("POST", "/api/projects/{project}/hosted-repository", "Create a code repository for project {project}",
                "Studio keeps the code of this project in a new repository of its own.", "no, the project stays connected to the new repository"),
            Any("Create a code repository for {target}", "Studio keeps the code in a new repository.", "no, the project stays connected to the new repository"),
        ],
        [OperatorOperationIds.ProjectTestingSet] =
        [
            On("PUT", "/api/projects/{project}/testing", "Set the test strategy of project {project} to {@strategy|a value that is not shown}",
                "The strategy decides how much is tested before work joins the shared version.", "yes, by setting the earlier strategy again"),
            Any("Change the test strategy of {target}", "The strategy decides how much is tested before work joins the shared version.",
                "yes, by setting the earlier strategy again"),
        ],
        [OperatorOperationIds.RunnerCapacityTrial] =
        [
            On("POST", "/api/projects/{project}/operator-admission/{family}/permits/{permit}/confirm-capacity-trial",
                "Start capacity trial {permit} for project {project}",
                "One host works with another limit for a short time, so more or fewer runs go at once.", "yes, by restoring the earlier limit"),
            On("POST", "/api/projects/{project}/operator-admission/{family}/permits/{permit}/restore-capacity-trial",
                "End capacity trial {permit} of project {project}", "The host uses its earlier limit again.", "yes, by starting a new trial"),
            Any("Change how many runs a host of {target} takes", "More or fewer runs go at once.", "yes, by restoring the earlier limit"),
        ],
        [OperatorOperationIds.TeamMemberChangeRequest] =
        [
            On("POST", "/api/workspaces/{workspace}/team-members/{member}/change-requests",
                "Change team member {member}: {@action|a change that is not shown}",
                "The team member works with the change from its next session on.", "yes, by changing the team member back"),
            On("POST", "/api/bench/runs", "Start a benchmark run with {@templateRepository|a template that is not shown}",
                "Studio creates a test project and works on it until the budget or the time limit in the request is used.", UsedQuota),
            Any("Change a team member of {target}", "The team member works with the change from its next session on.",
                "yes, by changing the team member back"),
        ],
        [OperatorOperationIds.SecretsChange] =
        [
            .. Secrets("/api/projects/{project}/environments/{environment}/secrets", "environment {environment} of project {project}"),
            .. Secrets("/api/projects/{project}/secrets", "project {project}"),
            .. Secrets("/api/secrets/workspace", "the whole workspace"),
            On("PUT", "/api/projects/{project}/secret-bindings/{environment}/{secret}",
                "Choose which stored secret {secret} uses in environment {environment} of project {project}",
                "The next deployment gets the chosen secret.", NewRequest),
            On("PUT", "/api/secrets/backends", "Change where the secrets of {@scope|an area that is not shown} are stored",
                "Studio reads and writes these secrets in the store named in the request.", NewRequest),
            Any("Change how secrets of {target} are stored", "Programs may read their secrets from another place.", "no"),
        ],
        [OperatorOperationIds.KeysRotate] =
        [
            On("POST", "/api/projects/{project}/environments/{environment}/telemetry/tokens",
                "Create a key that sends measurements of environment {environment} in project {project}",
                "A program with this key can send measurements to Studio.", "yes, by revoking the key"),
            On("DELETE", "/api/projects/{project}/environments/{environment}/telemetry/tokens/{key}",
                "Revoke measurement key {key} of environment {environment} in project {project}",
                "Programs with this key cannot send measurements any more.", "no, but a new key can be created"),
            Any("Replace or revoke access keys of {target}", "Programs with the earlier key lose their access.", "no, but a new key can be created"),
        ],
        [OperatorOperationIds.ExposureChange] =
        [
            On("POST", "/api/projects/{project}/publish/website", "Publish the website of project {project}",
                "Everybody who can open the website sees the new version.", "yes, by publishing the earlier version again"),
            new("POST", "/api/projects/{project}/publish/package", "Test the release of package version {@version|that is not shown} of project {project}",
                "Studio only tries the steps. Nothing is published.", NothingChanges) { When = "@dryRun=true" },
            On("POST", "/api/projects/{project}/publish/package", "Publish package version {@version|that is not shown} of project {project}",
                "Everybody who can use the package registry can install this version.", "no, a published version stays available"),
            On("POST", "/api/projects/{project}/urls", "Add a web address to project {project}",
                "Studio shows and opens the address in the request for this project.", "yes, by removing the address"),
            On("DELETE", "/api/projects/{project}/urls/{address}", "Remove web address {address} from project {project}",
                "Studio does not show this address any more.", "yes, by adding the address again"),
            On("DELETE", "/api/projects/{project}/urls/{address}/process", "Stop the program behind web address {address} of project {project}",
                "The address does not answer until the program starts again.", "yes, by starting the program again"),
            On("POST", "/api/projects/{project}/urls/{address}/start", "Start the program behind web address {address} of project {project}",
                "The address can be opened from Studio.", "yes, by stopping the program"),
            Any("Change the web addresses of {target}", "The request decides what can be opened from Studio.", NewRequest),
        ],
        [OperatorOperationIds.DataDelete] =
        [
            On("DELETE", "/api/tasks/orphan-folder", "Delete leftover folder {@folder|that is not shown}",
                "The folder and its files are gone. No card uses it.", "no"),
            On("DELETE", "/api/tasks/{card}", "Delete card {card}", "The card and its files are gone from Studio.", "no"),
            On("DELETE", "/api/projects/{project}/dossiers/{dossier}", "Delete draft Dossier {dossier} of project {project}",
                "The draft and its pages are gone from the project.", "no"),
            On("POST", "/api/projects/{project}/environments/{environment}/volumes/{volume}/backups/{backup}/restore",
                "Replace the data in volume {volume} of environment {environment} in project {project} with backup {backup}",
                "Everything that was saved after this backup is lost.", "no"),
            On("POST", "/api/projects/{project}/environments/{environment}/volumes/{volume}/backups",
                "Back up volume {volume} of environment {environment} in project {project}",
                "Studio keeps one more copy of the data.", "no, but the data itself does not change"),
            On("PUT", "/api/projects/{project}/environments/{environment}/volumes/{volume}/schedule",
                "Change the backup time of volume {volume} of environment {environment} in project {project}",
                "The daily backup runs at the time in the request.", NewRequest),
            On("POST", "/api/clients/retired/purge", "Delete retired hosts from {target}",
                "Studio forgets the retired hosts that match the request. With a dry run it only lists them.", "no"),
            Any("Delete data of {target}", "The data is gone from Studio.", "no"),
        ],
        [OperatorOperationIds.HistoryRewrite] =
        [
            On("POST", "/api/tasks/{card}/integration/rebase", "Rebuild the change of card {card} on the present shared version",
                "The branch of the card gets a new history, and its checks run again.", "no"),
            On("POST", "/api/git/cleanup/execute", "Delete merged branches of project {?project}",
                "The branches named in the request are gone. Their changes are already in the shared version.", "no"),
            On("POST", "/api/git/branch-sweep/execute", "Delete old branches of project {?project}",
                "The branches named in the request are gone, also from the server.", "no"),
            On("POST", "/api/git/branch-sweep/run", "Clean up old branches of project {?project}",
                "Studio lists old branches. When clean-up is switched on, it also deletes those that its rules allow.", "no"),
            On("PUT", "/api/git/branch-sweep/settings", "Change when old branches of project {?project} are deleted",
                "The next clean-up follows the times in the request.", NewRequest),
            On("POST", "/api/git/branch-reclaim/promotion", "Delete branches of project {?project} that are already released",
                "Studio removes the branches whose change is in the released version.", "no"),
            Any("Rewrite the code history of {target}", "Earlier versions can be lost.", "no"),
        ],
        [OperatorOperationIds.AccessChange] =
        [
            Any("Change who may use {target}", "The request gives, changes or removes the rights of a person or program.", NewRequest),
        ],
        [OperatorOperationIds.GrantChange] =
        [
            Any("Change what an operator may do without asking in {target}", "The operator can run other operations without your approval.", NewRequest),
        ],
        [OperatorOperationIds.CatalogueChange] =
        [
            Any("Change which operations of {target} ask you first", "Some operations may run without your approval, or start to ask for it.", NewRequest),
        ],
    };

    private static OperatorApprovalText[] Secrets(string route, string owner) =>
    [
        On("POST", route, $"Save secret {{@name|that is not shown}} for {owner}",
            "Programs that use this name get the new value. The value is not shown to you.", "no, the earlier value must be entered again"),
        On("POST", route + "/{secret}/rotate", $"Replace the value of secret {{secret}} for {owner}",
            "Programs that use this secret get the new value. The value is not shown to you.", "no, the earlier value must be entered again"),
        On("POST", route + "/{secret}/revoke", $"Revoke secret {{secret}} for {owner}",
            "Programs that need this secret can stop working.", "no, a new value must be entered"),
        On("DELETE", route + "/{secret}", $"Delete secret {{secret}} for {owner}",
            "Programs that need this secret can stop working.", "no, the value must be entered again"),
    ];
}
