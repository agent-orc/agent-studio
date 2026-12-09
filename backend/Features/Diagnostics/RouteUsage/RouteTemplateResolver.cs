using AgentStudio.Git;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Routing.Template;

namespace AgentStudio.Diagnostics;

/// <summary>
/// Maps a method and a concrete path to the route template this host would
/// select, outside a request (AGT-4739). The audit-log import and the report
/// marks use it; live requests take their template from the endpoint routing
/// already selected. Candidates are this host's route endpoints; the first
/// match by endpoint order and then inbound precedence wins, the order the
/// router itself uses. Inline constraints are checked where a constraint can
/// decide without a request.
/// </summary>
public sealed class RouteTemplateResolver(IEnumerable<EndpointDataSource> sources, ParameterPolicyFactory policies)
{
    private IReadOnlyList<Candidate>? _candidates;

    /// <summary>Every registered route: one row per method, or <c>*</c> when the endpoint accepts any method.</summary>
    public IReadOnlyList<RouteDefinition> Routes()
        => Candidates()
            .SelectMany(candidate => candidate.Methods is null
                ? [new RouteDefinition("*", candidate.Template)]
                : candidate.Methods.Select(method => new RouteDefinition(method, candidate.Template)))
            .Distinct()
            .ToList();

    /// <summary>The template of the route that serves <paramref name="method"/> <paramref name="path"/>, or null.</summary>
    public string? Resolve(string method, string path)
    {
        var trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
        foreach (var candidate in Candidates())
        {
            if (candidate.Methods is not null && !candidate.Methods.Contains(method, StringComparer.OrdinalIgnoreCase)) continue;
            var values = new RouteValueDictionary();
            if (!candidate.Matcher.TryMatch(trimmed, values)) continue;
            if (Constrained(candidate.Endpoint.RoutePattern, values)) return candidate.Template;
        }
        return null;
    }

    private bool Constrained(RoutePattern pattern, RouteValueDictionary values)
    {
        foreach (var (name, references) in pattern.ParameterPolicies)
        {
            var parameter = pattern.GetParameter(name);
            foreach (var reference in references)
            {
                try
                {
                    if (policies.Create(parameter, reference) is IRouteConstraint constraint
                        && !constraint.Match(null, null, name, values, RouteDirection.IncomingRequest))
                        return false;
                }
                catch (Exception error) when (error is InvalidOperationException or ArgumentException or NullReferenceException)
                {
                    // A constraint that needs a live request cannot decide here; the template still matched.
                    SilentCatch.Note(error, "RouteTemplateResolver: constraint needs a request");
                }
            }
        }
        return true;
    }

    private IReadOnlyList<Candidate> Candidates()
        => _candidates ??= sources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Distinct()
            .Where(endpoint => endpoint.Metadata.GetMetadata<ISuppressMatchingMetadata>() is not { SuppressMatching: true })
            .Select(endpoint => new Candidate(
                endpoint,
                GitReadRouteKey.Template(endpoint),
                endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods
                    ? methods.Select(method => method.ToUpperInvariant()).ToList() : null,
                new TemplateMatcher(new RouteTemplate(endpoint.RoutePattern), new RouteValueDictionary(endpoint.RoutePattern.Defaults))))
            .OrderBy(candidate => candidate.Endpoint.Order)
            .ThenBy(candidate => candidate.Endpoint.RoutePattern.InboundPrecedence)
            .ToList();

    private sealed record Candidate(RouteEndpoint Endpoint, string Template, IReadOnlyList<string>? Methods, TemplateMatcher Matcher);
}
