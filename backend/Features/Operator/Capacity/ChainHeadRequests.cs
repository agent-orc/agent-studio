using System.Globalization;
using System.Text.RegularExpressions;
using AgentStudio.Shared;

namespace AgentStudio.Operator;

/// <summary>
/// The kind of step a held chain head needs (AGT-5229), derived from its
/// blocker text. Values are the wire names of the request.
/// </summary>
public static class ChainHeadStepCategories
{
    public const string CredentialOrLogin = "credential-or-login";
    public const string Permission = "permission";
    public const string Decision = "decision";
    public const string ExportOrData = "export-or-data";
    public const string Other = "other";

    // Permission goes first: "lacks the workflows permission" also reads as access.
    private static readonly (string Category, Regex Pattern)[] Rules =
    [
        (Permission, Words("permission", "permissions", "forbidden", "403", "not permitted", "not allowed", "scope", "scopes", "privilege", "privileges", "grant", "granted")),
        (CredentialOrLogin, Words("credential", "credentials", "login", "log in", "logged in", "sign in", "signed in", "token", "tokens", "secret", "secrets", "password", "api key", "ssh", "access", "authenticate", "authentication", "401", "expired", "issuer", "certificate")),
        (Decision, Words("decision", "decide", "decides", "choose", "choice", "option", "options", "approve", "approval", "question", "answer")),
        (ExportOrData, Words("export", "exports", "data", "dataset", "dump", "csv", "spreadsheet", "upload", "sample", "samples")),
    ];

    public static string Classify(string? blocker, bool decisionPark = false)
    {
        var text = blocker ?? "";
        foreach (var (category, pattern) in Rules)
            if (pattern.IsMatch(text)) return category;
        return decisionPark ? Decision : Other;
    }

    public static string Label(string category) => category switch
    {
        CredentialOrLogin => "credential or login",
        Permission => "permission",
        Decision => "decision",
        ExportOrData => "export or data",
        _ => "other",
    };

    private static Regex Words(params string[] words)
        => new(@"\b(" + string.Join("|", words.Select(word => Regex.Escape(word).Replace(@"\ ", @"\s+"))) + @")\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}

/// <summary>
/// AGT-5229: an escalated or parked card that has held at least one Ready card
/// through a direct dependency for more than <see cref="HeldFor"/> raises one
/// request per chain head. Reads the dependency and park blocks the coding
/// capacity projection already computed; it acts on no card.
/// </summary>
public static class ChainHeadRequests
{
    public static readonly TimeSpan HeldFor = TimeSpan.FromHours(24);

    public static IReadOnlyList<OperatorDecisionFact> Find(IEnumerable<CodingCapacityFact> rows,
        Func<string, TaskInfo?> resolve, DateTime now)
    {
        var held = new Dictionary<string, (TaskInfo Head, List<TaskInfo> Ready)>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in rows.SelectMany(row => row.Cards).DistinctBy(card => card.CardKey, StringComparer.OrdinalIgnoreCase))
        {
            if (resolve(card.CardKey) is not { State: TaskStates.Ready } ready) continue;
            foreach (var dependency in card.Blocks.Where(block => block.Class == "dependency" && block.Dependency is not null)
                .Select(block => block.Dependency!).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (resolve(dependency) is not { } head || StateOf(head) is null) continue;
                var key = CodingCapacityProjection.Key(head);
                if (!held.TryGetValue(key, out var entry)) held[key] = entry = (head, []);
                entry.Ready.Add(ready);
            }
        }
        var facts = new List<OperatorDecisionFact>();
        foreach (var (key, (head, ready)) in held)
        {
            var since = HeadSince(head);
            var heldSince = ready.Select(card => Max(Utc(card.EnteredLaneAt), since)).Min();
            if (now - heldSince <= HeldFor) continue;
            var cards = ready.Select(CodingCapacityProjection.Key).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal).ToArray();
            var blocker = Blocker(head);
            var category = ChainHeadStepCategories.Classify(blocker,
                head.ParkedBlocker is { } park && (park.RequiresDecisionCard || park.Decision is not null));
            var hours = (int)Math.Floor((now - heldSince).TotalHours);
            var reason = $"{key} is {StateOf(head)}: {blocker ?? "no blocker recorded"}. "
                + $"It needs a {ChainHeadStepCategories.Label(category)} step (category {category}) "
                + $"and holds {cards.Length} Ready card{(cards.Length == 1 ? "" : "s")} ({string.Join(", ", cards)}) for {hours} h.";
            facts.Add(new OperatorDecisionFact(OperatorDecisionTypes.ChainHeadHolding,
                string.Join("|", OperatorDecisionTypes.ChainHeadHolding, head.ProjectName, key,
                    since.ToString("O", CultureInfo.InvariantCulture)),
                head.ProjectName, key, reason, heldSince,
                [
                    new("card", "/api/tasks/" + Uri.EscapeDataString(head.Id)),
                    new("Capacity facts", "/api/operator/coding-capacity"),
                ],
                cards, head.Title)
            {
                StepCategory = category,
            });
        }
        return facts.OrderBy(fact => fact.Key, StringComparer.Ordinal).ToArray();
    }

    /// <summary>The chain-head state of a card, or null when it is neither escalated nor parked.</summary>
    public static string? StateOf(TaskInfo card)
        => card.State == TaskStates.Escalated ? "escalated"
            : card.ParkedBlocker is not null && card.State is not (TaskStates.Completed or TaskStates.Archive) ? "parked"
            : null;

    private static DateTime HeadSince(TaskInfo head)
        => head.State != TaskStates.Escalated && head.ParkedBlocker is { } park ? Utc(park.ParkedAt) : Utc(head.EnteredLaneAt);

    private static string? Blocker(TaskInfo head)
        => new[] { head.ParkedBlocker?.Reason, head.ParkedBlocker?.Decision?.Question, head.ParkedBlocker?.ConditionDescription }
            .Select(text => text?.Trim()).FirstOrDefault(text => !string.IsNullOrEmpty(text));

    private static DateTime Max(DateTime left, DateTime right) => left > right ? left : right;

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
