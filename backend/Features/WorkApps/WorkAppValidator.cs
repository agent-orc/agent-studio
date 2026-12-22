using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace AgentStudio.WorkApps;

/// <summary>One finding of the work app validator; <c>Code</c> is stable, <c>Message</c> is for people.</summary>
public sealed record WorkAppIssue(string Code, string Message);

/// <summary>
/// The verdict on one work app file. <c>State</c> is the data block with English field
/// names when it could be read, so callers can show it even when other rules failed.
/// </summary>
public sealed record WorkAppValidationResult(
    IReadOnlyList<WorkAppIssue> Errors, IReadOnlyList<WorkAppIssue> Warnings, JsonObject? State, int? EngineVersion)
{
    public bool Valid => Errors.Count == 0;
}

/// <summary>
/// AGT-5177: checks a work app or report (Owner decision E6) against the format of
/// <c>docs/guides/work-apps.md</c>: one self-contained HTML file below the size limit, one
/// data block that matches <c>docs/app/schemas/work-app.schema.json</c> after the German
/// field names are mapped, unique reference ids and tabs, nothing loaded from outside, and a
/// supported engine marker. Pure: parses the HTML without running it.
/// </summary>
public static partial class WorkAppValidator
{
    public const int SupportedEngine = 1;
    public const int MaxBytes = 2 * 1024 * 1024;
    public const string EngineMetaName = "work-app-engine";
    public const string DataBlockId = "app-state";

    private static readonly string[] Required = ["id", "title", "question", "status", "updatedAt"];
    private static readonly string[] Statuses = ["draft", "running", "waiting", "done"];
    private static readonly string[] Tones = ["neutral", "good", "warn", "bad"];
    private static readonly string[] ChecklistStatuses = ["open", "done", "blocked"];
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        "id", "title", "question", "status", "updatedAt", "nextStep", "studioUrl",
        "metrics", "cards", "checklist", "decisions", "checks", "prompts", "log",
    };

    public static WorkAppValidationResult Validate(string? html)
    {
        var errors = new List<WorkAppIssue>();
        var warnings = new List<WorkAppIssue>();
        if (string.IsNullOrWhiteSpace(html))
            return new([new("empty", "The file is empty.")], [], null, null);
        var bytes = Encoding.UTF8.GetByteCount(html);
        if (bytes > MaxBytes)
            errors.Add(new("too-large", $"The file has {bytes} bytes; a work app has at most {MaxBytes} bytes."));

        var document = new HtmlParser().ParseDocument(html);
        var engine = Engine(document, errors, warnings);
        var state = ReadState(document, errors, warnings);
        CheckHtmlReferences(document, errors);
        CheckExternalLoads(document, errors);
        return new(errors, warnings, state, engine);
    }

    private static int? Engine(IDocument document, List<WorkAppIssue> errors, List<WorkAppIssue> warnings)
    {
        var marker = document.QuerySelector($"meta[name=\"{EngineMetaName}\"]");
        if (marker is null)
        {
            warnings.Add(new("missing-engine-marker",
                $"No <meta name=\"{EngineMetaName}\"> marker; start new work apps from the engine template."));
            return null;
        }
        var content = marker.GetAttribute("content")?.Trim();
        if (int.TryParse(content, NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            && version == SupportedEngine)
            return version;
        errors.Add(new("unsupported-engine",
            $"Engine marker '{content}' is not supported; this Studio reads engine {SupportedEngine}."));
        return null;
    }

    private static JsonObject? ReadState(IDocument document, List<WorkAppIssue> errors, List<WorkAppIssue> warnings)
    {
        var blocks = document.QuerySelectorAll("script").Where(script => script.Id == DataBlockId).ToArray();
        if (blocks.Length == 0)
        {
            errors.Add(new("missing-data-block",
                $"No data block <script type=\"application/json\" id=\"{DataBlockId}\">."));
            return null;
        }
        if (blocks.Length > 1)
            errors.Add(new("duplicate-data-block", $"The file has {blocks.Length} data blocks; keep exactly one."));
        var block = blocks[0];
        if (!string.Equals(block.GetAttribute("type")?.Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
            errors.Add(new("invalid-data-block", "The data block needs type=\"application/json\"."));

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(block.TextContent, documentOptions: new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
            });
        }
        catch (JsonException ex)
        {
            errors.Add(new("invalid-json", $"The data block is not valid JSON: {ex.Message}"));
            return null;
        }
        if (parsed is not JsonObject raw)
        {
            errors.Add(new("invalid-json", "The data block must be a JSON object."));
            return null;
        }

        var mappingErrors = new List<string>();
        var state = WorkAppFieldNames.ToEnglish(raw, mappingErrors);
        errors.AddRange(mappingErrors.Select(message => new WorkAppIssue("field-name-conflict", message)));
        DropNulls(state);
        CheckSchema(state, errors, warnings);
        CheckReferenceIds(state, errors);
        return state;
    }

    /// <summary>A null optional field reads as omitted; a null required field stays missing.</summary>
    private static void DropNulls(JsonObject node)
    {
        foreach (var name in node.Where(pair => pair.Value is null).Select(pair => pair.Key).ToArray())
            node.Remove(name);
        foreach (var child in node.Select(pair => pair.Value))
            if (child is JsonArray items)
                foreach (var item in items.OfType<JsonObject>()) DropNulls(item);
    }

    private static void CheckSchema(JsonObject state, List<WorkAppIssue> errors, List<WorkAppIssue> warnings)
    {
        foreach (var name in Required)
            if (!state.ContainsKey(name))
                errors.Add(new("missing-field", $"Required field '{name}' is missing."));

        Text(state, "id", "$", errors, required: false, pattern: IdPattern());
        Text(state, "title", "$", errors, required: false);
        Text(state, "question", "$", errors, required: false);
        Text(state, "status", "$", errors, required: false, allowed: Statuses);
        Text(state, "updatedAt", "$", errors, required: false);
        Text(state, "nextStep", "$", errors, required: false, allowEmpty: true);
        Text(state, "studioUrl", "$", errors, required: false, pattern: HttpPattern());

        foreach (var name in state.Select(pair => pair.Key).Where(name => !Known.Contains(name)))
            warnings.Add(new("unknown-field", $"Field '{name}' is not part of the schema; Studio ignores it."));

        Items(state, "metrics", errors, (item, path) =>
        {
            if (item["value"] is JsonValue number && number.GetValueKind() == JsonValueKind.Number)
                item["value"] = number.ToJsonString();
            Text(item, "label", path, errors);
            Text(item, "value", path, errors, allowEmpty: true);
            Text(item, "hint", path, errors, required: false, allowEmpty: true);
            Text(item, "tone", path, errors, required: false, allowed: Tones);
        });
        Items(state, "cards", errors, (item, path) =>
        {
            Text(item, "key", path, errors, pattern: ReferencePattern());
            Text(item, "title", path, errors);
            Text(item, "lane", path, errors, required: false, allowEmpty: true);
            Text(item, "note", path, errors, required: false, allowEmpty: true);
            Strings(item, "tags", path, errors);
        });
        Items(state, "checklist", errors, (item, path) =>
        {
            Text(item, "id", path, errors, pattern: ReferencePattern());
            Text(item, "what", path, errors);
            Text(item, "status", path, errors, required: false, allowed: ChecklistStatuses);
            Text(item, "note", path, errors, required: false, allowEmpty: true);
        });
        Items(state, "decisions", errors, (item, path) =>
        {
            Text(item, "id", path, errors, pattern: ReferencePattern());
            Text(item, "question", path, errors);
            Text(item, "choice", path, errors, required: false, allowEmpty: true);
            Strings(item, "options", path, errors);
        });
        Strings(state, "checks", "$", errors);
        Items(state, "prompts", errors, (item, path) =>
        {
            Text(item, "title", path, errors);
            Text(item, "text", path, errors);
        });
        Items(state, "log", errors, (item, path) =>
        {
            Text(item, "at", path, errors);
            Text(item, "what", path, errors);
        });
    }

    private static void Items(JsonObject state, string name, List<WorkAppIssue> errors, Action<JsonObject, string> check)
    {
        if (!state.TryGetPropertyValue(name, out var node)) return;
        if (node is not JsonArray items)
        {
            errors.Add(new("invalid-field", $"$.{name}: expected a list."));
            return;
        }
        for (var index = 0; index < items.Count; index++)
        {
            var path = $"$.{name}[{index}]";
            if (items[index] is JsonObject item) check(item, path);
            else errors.Add(new("invalid-field", $"{path}: expected an object."));
        }
    }

    private static void Text(JsonObject item, string field, string path, List<WorkAppIssue> errors,
        bool required = true, bool allowEmpty = false, string[]? allowed = null, Regex? pattern = null)
    {
        if (!item.TryGetPropertyValue(field, out var node))
        {
            if (required) errors.Add(new("missing-field", $"{path}: required field '{field}' is missing."));
            return;
        }
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            errors.Add(new("invalid-field", $"{path}.{field}: expected text."));
            return;
        }
        var text = value.GetValue<string>();
        if (!allowEmpty && text.Trim().Length == 0)
            errors.Add(new("invalid-field", $"{path}.{field}: must not be empty."));
        else if (allowed is not null && !allowed.Contains(text, StringComparer.Ordinal))
            errors.Add(new("invalid-field", $"{path}.{field}: '{text}' is not one of {string.Join(", ", allowed)}."));
        else if (pattern is not null && !pattern.IsMatch(text))
            errors.Add(new("invalid-field", $"{path}.{field}: '{text}' does not match {pattern}."));
    }

    private static void Strings(JsonObject item, string field, string path, List<WorkAppIssue> errors)
    {
        if (!item.TryGetPropertyValue(field, out var node)) return;
        if (node is not JsonArray values
            || values.Any(value => value is not JsonValue text || text.GetValueKind() != JsonValueKind.String))
            errors.Add(new("invalid-field", $"{path}.{field}: expected a list of text."));
    }

    /// <summary>Cards, checklist items and decisions share one reference namespace.</summary>
    private static void CheckReferenceIds(JsonObject state, List<WorkAppIssue> errors)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (list, field) in new[] { ("cards", "key"), ("checklist", "id"), ("decisions", "id") })
        {
            if (state[list] is not JsonArray items) continue;
            foreach (var item in items.OfType<JsonObject>())
            {
                if (item[field] is not JsonValue value || !value.TryGetValue<string>(out var id)) continue;
                if (!seen.Add(id))
                    errors.Add(new("duplicate-reference-id", $"Reference id '{id}' is used more than once in the data block."));
            }
        }
    }

    private static void CheckHtmlReferences(IDocument document, List<WorkAppIssue> errors)
    {
        foreach (var group in document.QuerySelectorAll("[data-ref]")
                     .GroupBy(element => element.GetAttribute("data-ref")!.Trim(), StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
            errors.Add(new("duplicate-reference-id", $"Reference id '{group.Key}' marks {group.Count()} blocks (data-ref)."));
        foreach (var group in document.QuerySelectorAll("section.tab[data-tab]")
                     .GroupBy(element => element.GetAttribute("data-tab")!.Trim(), StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
            errors.Add(new("duplicate-tab", $"Tab '{group.Key}' appears {group.Count()} times (data-tab)."));
    }

    private static void CheckExternalLoads(IDocument document, List<WorkAppIssue> errors)
    {
        void Load(string what) => errors.Add(new("external-load", $"{what}; a work app loads nothing from outside the file."));

        foreach (var script in document.QuerySelectorAll("script[src]"))
            Load($"<script src=\"{script.GetAttribute("src")}\">");
        foreach (var link in document.QuerySelectorAll("link[href]").Where(link => !IsInline(link.GetAttribute("href"))))
            Load($"<link href=\"{link.GetAttribute("href")}\">");
        foreach (var element in document.QuerySelectorAll("base[href], meta[http-equiv]")
                     .Where(element => element.LocalName == "base"
                         || string.Equals(element.GetAttribute("http-equiv")?.Trim(), "refresh", StringComparison.OrdinalIgnoreCase)))
            Load($"<{element.LocalName}> redirects the document");
        foreach (var element in document.All)
        {
            foreach (var attribute in new[] { "src", "srcset", "poster", "data" })
            {
                var value = element.GetAttribute(attribute);
                if (value is null || element.LocalName == "script" && attribute == "src") continue;
                if (attribute == "data" && element.LocalName != "object") continue;
                if (!IsInline(value)) Load($"<{element.LocalName} {attribute}=\"{value}\">");
            }
            if (element.LocalName is "image" or "use" or "feimage" or "feImage")
                foreach (var attribute in element.Attributes.Where(attribute => attribute.LocalName == "href"))
                    if (!IsInline(attribute.Value) && !attribute.Value.StartsWith('#'))
                        Load($"<{element.LocalName} href=\"{attribute.Value}\">");
            if (element.GetAttribute("style") is { } style) CheckCss(style, $"style attribute of <{element.LocalName}>", Load);
        }
        foreach (var style in document.QuerySelectorAll("style"))
            CheckCss(style.TextContent, "<style>", Load);
        foreach (var script in document.QuerySelectorAll("script:not([src])").Where(script => script.Id != DataBlockId))
            foreach (Match match in NetworkCall().Matches(script.TextContent))
                Load($"Script calls {match.Value.Trim()}");
    }

    private static void CheckCss(string css, string where, Action<string> load)
    {
        if (CssImport().IsMatch(css)) load($"{where} uses @import");
        foreach (Match match in CssUrl().Matches(css))
            if (!IsInline(match.Groups["url"].Value) && !match.Groups["url"].Value.StartsWith('#'))
                load($"{where} loads url({match.Groups["url"].Value})");
    }

    private static bool IsInline(string? value) =>
        value is null || value.Trim().Length == 0 || value.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ReferencePattern();

    [GeneratedRegex("^https?://", RegexOptions.CultureInvariant)]
    private static partial Regex HttpPattern();

    [GeneratedRegex(@"@import\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CssImport();

    [GeneratedRegex(@"url\(\s*['""]?(?<url>[^'"")]*)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CssUrl();

    [GeneratedRegex(@"\b(?:fetch\s*\(|XMLHttpRequest\b|WebSocket\b|EventSource\b|sendBeacon\b|importScripts\b|import\s*\(|new\s+(?:Shared)?Worker\s*\()",
        RegexOptions.CultureInvariant)]
    private static partial Regex NetworkCall();
}
