using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>Compatibility for earlier runners, Studio clients and studio-op installations.</summary>
internal static class TeamMemberRouteAliases
{
    // RFC 9745 structured date. 2026-12-10 00:00 UTC.
    private const string DeprecatedOn = "@1796860800";

    public static void UseTeamMemberRouteAliases(this WebApplication app) => app.Use(async (context, next) =>
    {
        if (!TryRoute(context.Request.Path, TeamMemberDataNames.LegacyCollection, "team-members", out var path))
        {
            await next(context);
            return;
        }

        // Rewrite before routing so authorization, binding and the handler use the canonical route.
        var originalPath = context.Request.Path;
        context.Request.Path = path;
        context.Response.Headers["Deprecation"] = DeprecatedOn;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["Deprecation"] = DeprecatedOn;
            return Task.CompletedTask;
        });

        var body = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context);
            context.Response.Body = body;
            buffer.Position = 0;
            if (buffer.Length == 0 || context.Response.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
            {
                await buffer.CopyToAsync(body, context.RequestAborted);
                return;
            }

            using var json = await JsonDocument.ParseAsync(buffer, cancellationToken: context.RequestAborted);
            using var legacy = new MemoryStream();
            using (var writer = new Utf8JsonWriter(legacy))
                WriteLegacy(writer, json.RootElement);
            if (context.Response.ContentLength is not null) context.Response.ContentLength = legacy.Length;
            legacy.Position = 0;
            await legacy.CopyToAsync(body, context.RequestAborted);
        }
        finally
        {
            context.Response.Body = body;
            context.Request.Path = originalPath;
        }
    });

    private static bool TryRoute(PathString path, string oldSegment, string newSegment, out PathString replacement)
    {
        var segments = path.Value?.Split('/') ?? [];
        var shape = segments.Select(segment => segment.ToLowerInvariant()).ToArray();
        var index = shape switch
        {
            ["", "api", _, ..] when Matches(segments[2], oldSegment) => 2,
            ["", "api", "runner", _, ..] when Matches(segments[3], oldSegment) => 3,
            ["", "api", "workspaces", _, _, ..] when Matches(segments[4], oldSegment) => 4,
            ["", "api", "projects", _, "dispatch", _, ..] when Matches(segments[5], oldSegment) => 5,
            ["", "api", "admin", "instructions", _, ..] when Matches(segments[4], oldSegment) => 4,
            _ => -1,
        };
        replacement = path;
        if (index < 0) return false;
        segments[index] = newSegment;
        replacement = new PathString(string.Join('/', segments));
        return true;
    }

    private static bool Matches(string value, string segment)
        => value.Equals(segment, StringComparison.OrdinalIgnoreCase);

    private static void WriteLegacy(Utf8JsonWriter writer, JsonElement value, string? property = null)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var entry in value.EnumerateObject())
                {
                    writer.WritePropertyName(TeamMemberDataNames.LegacyProperty(entry.Name));
                    WriteLegacy(writer, entry.Value, entry.Name);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteLegacy(writer, item, property);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String when property is "kind" or "error" or "operation" or "operations" or "areas":
                writer.WriteStringValue(TeamMemberDataNames.LegacyToken(value.GetString()!));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
