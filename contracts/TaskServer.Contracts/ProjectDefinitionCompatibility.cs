namespace AgentStudio.TaskServer.Contracts;

public static partial class ProjectDefinitionReader
{
    private static void ValidateCompatibilityFields(IReadOnlyList<YamlLine> lines, List<ProjectDefinitionIssue> issues)
    {
        foreach (var field in new[] { "schemaVersion", "requiredCapabilities", "extensions" })
        {
            var headers = lines.Where(line => line.Indent == 0 && KeyValue(line.Text).Key == field).ToArray();
            if (headers.Length == 0) continue;
            if (headers.Length > 1)
            {
                issues.Add(new(field, "duplicate-field", $"Declare {field} only once.", headers[1].Number));
                continue;
            }
            if (field == "schemaVersion") continue;
            var value = KeyValue(headers[0].Text).Value;
            var children = Section(lines, field);
            if (field == "extensions")
            {
                if (!(value == "{}" && children.Count == 0) && !(value == "" && children.Count > 0
                    && children[0].Indent == 2 && children.Where(line => line.Indent == 2)
                        .All(line => MapEntry().IsMatch(line.Text))))
                    issues.Add(new(field, "extensions-invalid", "extensions must be a mapping."));
                continue;
            }
            // The general string-list reader permits scalars and skips malformed rows.
            // A mandatory requirement may never disappear while parsing.
            IEnumerable<string> names;
            if (value.StartsWith('[') && value.EndsWith(']') && children.Count == 0)
                names = value[1..^1].Trim().Length == 0 ? [] : value[1..^1].Split(',').Select(Value);
            else if (value == "" && children.Count > 0 && children.All(line =>
                line.Indent == 2 && line.Text.StartsWith("- ", StringComparison.Ordinal)))
                names = children.Select(line => Value(line.Text[2..]));
            else
            {
                issues.Add(new(field, "requirements-invalid", "requiredCapabilities must be a list of capability names."));
                continue;
            }
            var index = 0;
            foreach (var name in names)
            {
                if (RuntimeAssetContracts.Project.UnsupportedRequirement(name) is { } message)
                    issues.Add(new($"{field}[{index}]", "unsupported-capability", message));
                index++;
            }
        }
    }
}
