namespace AgentRunner;

// Protocol-v0 compatibility declarations for the co-hosted legacy backend.
// Separated Task Server protocols use the shared TaskServer.Contracts package.
// The shared lease, log, artifact and chat models also cover the v0 fallback.
//
// The server serialises with the ASP.NET "web" defaults (camelCase names,
// case-insensitive binding), so plain PascalCase records serialise/deserialise
// cleanly in both directions via System.Text.Json with camelCase policy.

/// <summary>
/// Runner -> Server: register the runner as a client identity
/// (/api/clients/register). The server's X-Client-Id middleware rejects every
/// mutation (lease, log, artifact, completion) from an unregistered id
/// with 401 <c>client-unknown</c>, so the runner must register before it writes.
/// Registration is idempotent on <see cref="DisplayName"/> and the open-path
/// carve-out means it needs no prior identity itself.
/// </summary>
public sealed record ClientRegisterRequest(string DisplayName, string? Kind = null, string? Notes = null);

public sealed record RunnerGitCapabilityRequest(string Status, string? Detail, DateTime CheckedAt);

/// <summary>
/// Protocol-v0 projection of the existing typed runner-event endpoint. It is
/// used only to preserve protocol-novelty diagnostics while a co-hosted backend
/// remains inside the compatibility window.
/// </summary>
public sealed record RunnerEventIngestRequest(
    string TaskKey,
    string Kind,
    DateTime Timestamp,
    string? Message,
    string? RunnerId = null,
    string? LeaseId = null,
    long FencingToken = 0,
    string? EventId = null,
    string? Cli = null,
    string? Severity = null,
    string? Code = null);

/// <summary>Server projection of a registered client identity; only <see cref="Id"/> is used (as the X-Client-Id).</summary>
public sealed record ClientRegisterResponse(string Id, string DisplayName, string Kind);

/// <summary>
/// Server response from GET /api/clients/{id}. The runner only needs the
/// canonical id and lifecycle kind to prove that a configured identity exists
/// and is still active before it starts issuing mutations under that id.
/// </summary>
public sealed record ClientIdentityDetail(ClientIdentitySummary Identity);

public sealed record ClientIdentitySummary(string Id, string Kind);
