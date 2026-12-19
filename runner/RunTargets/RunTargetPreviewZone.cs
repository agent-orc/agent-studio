using System.Security.Cryptography;
using System.Text;

namespace AgentRunner.RunTargets;

/// <summary>Card previews share the run-target edge, with independent compose projects and no workload secrets.</summary>
internal sealed class RunTargetPreviewZone(
    IRunTargetDocker docker,
    RunTargetStateStore store,
    RunTargetReconciler reconciler,
    RunTargetReconcilerSettings settings,
    RunTargetPreviewBuilder builder,
    string baseDomain,
    string edgeMode,
    Func<TimeSpan, CancellationToken, Task> delay,
    Action<string> log) : IPreviewRunZone
{
    public async Task<PreviewRunZoneResult> DeployAsync(PreviewRunZoneJob job, CancellationToken ct)
    {
        var key = Key(job);
        var domain = ValidateDeployment(job);
        var state = store.Load();
        if (state.DomainOwners.TryGetValue(domain, out var owner) && owner != key)
            throw new InvalidOperationException("Preview address is already routed by another app.");
        if (state.Previews.ContainsKey(key)) await RemoveAsync(key, state, ct);

        var preview = new RunTargetPreviewState
        {
            Domain = domain, Edge = edgeMode, Port = job.Template == "static" ? 80 : job.ContainerPort,
        };
        state.Previews.Add(key, preview);
        store.Save(state); // Own all subsequent effects before starting the build.
        try
        {
            var directory = DirectoryFor(key);
            await builder.BuildAsync(job, key, directory, ct);
            var spec = new RunTargetEnvironmentSpec(job.Project, "preview-" + job.CardKey, "preview",
                RunTargetPreviewBuilder.Image(key), preview.Port, "/", [domain], edgeMode,
                new Dictionary<string, string>(), [], new RunTargetResources(1, 512, 256), null, null, false);
            store.WriteIfChanged(ComposeFile(key),
                RunTargetComposeFile.App(spec, key, "app", directory, restartOnDaemonStartup: true));
            if (!await reconciler.EnsureEdgeAsync(state, ct) || !await reconciler.AttachAsync(key, preview.Domain, ct))
                throw new InvalidOperationException("Preview edge or network unavailable.");
            Require(await docker.ComposeUpAsync(ComposeProject(key), ComposeFile(key), ct));
            preview.Routed = true;
            preview.NeedsRouteRemoval = true;
            store.Save(state);
            if (!await reconciler.PublishRoutesAsync(state, ct, forceReload: true)
                || !state.DomainOwners.TryGetValue(domain, out var routedOwner) || routedOwner != key)
                throw new InvalidOperationException("Preview route unavailable.");
            store.Save(state);

            for (var attempt = 0; attempt < settings.HealthAttempts; attempt++)
            {
                if (attempt > 0) await delay(TimeSpan.FromSeconds(settings.HealthIntervalSeconds), ct);
                if (!await docker.ProbeAsync(job.Address, ct)) continue;
                var png = await builder.CaptureAsync(job.Address, directory, ct);
                if (png is null) log($"run-target: preview {preview.Domain}: screenshot-unavailable");
                ct.ThrowIfCancellationRequested();
                preview.Ready = true;
                store.Save(state);
                return new(true, png);
            }
        }
        catch
        {
            // The claim may have been cancelled. The persisted non-ready record lets the next cycle retry cleanup.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try { await RemoveAsync(key, state, cleanup.Token); }
            catch (Exception ex) { log($"run-target: preview {domain} cleanup pending ({ex.GetType().Name})"); }
            throw;
        }
        await RemoveAsync(key, state, ct);
        return new(false, null);
    }

    public Task RemoveAsync(PreviewRunZoneJob job, CancellationToken ct)
        => RemoveAsync(Key(job), store.Load(), ct);

    /// <summary>Retries interrupted builds and removals, including after a host restart.</summary>
    internal async Task RecoverAsync(CancellationToken ct)
    {
        var state = store.Load();
        foreach (var key in state.Previews.Where(item => !item.Value.Ready).Select(item => item.Key).ToArray())
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try { await RemoveAsync(key, state, timeout.Token); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log($"run-target: preview {key} cleanup pending ({ex.GetType().Name})");
            }
        }
    }

    private async Task RemoveAsync(string key, RunTargetHostState state, CancellationToken ct)
    {
        if (!state.Previews.TryGetValue(key, out var preview)) return;
        preview.Ready = false;
        preview.Routed = false;
        store.Save(state);
        // Force a reload even if a previous attempt wrote the file and died before reloading it.
        if (preview.NeedsRouteRemoval)
        {
            if (!await reconciler.EnsureEdgeAsync(state, ct) || !await reconciler.PublishRoutesAsync(state, ct, forceReload: true))
                throw new InvalidOperationException("Preview route removal failed.");
            preview.NeedsRouteRemoval = false;
            store.Save(state);
        }
        Require(await docker.RemoveContainerAsync(RunTargetPreviewBuilder.BuildContainer(key), ct));
        if (File.Exists(ComposeFile(key)))
            Require(await docker.ComposeDownAsync(ComposeProject(key), ComposeFile(key), ct));
        else
            Require(await docker.RemoveContainerAsync(ComposeProject(key), ct));
        Require(await docker.RemoveNetworkAsync(RunTargetNames.AppNetwork(key), ct));
        Require(await docker.RemoveImageAsync(RunTargetPreviewBuilder.Image(key), ct));
        if (Directory.Exists(DirectoryFor(key))) Directory.Delete(DirectoryFor(key), recursive: true);
        state.Previews.Remove(key);
        store.Save(state); // Acknowledgement is safe only when every removal succeeded.
    }

    internal static string ComposeProject(string key) => key + "-app";

    private static string Key(PreviewRunZoneJob job)
    {
        if (job.SecretRefs.Count != 0) throw new InvalidDataException("Preview jobs cannot receive secret references.");
        if (string.IsNullOrWhiteSpace(job.Project) || string.IsNullOrWhiteSpace(job.CardKey))
            throw new InvalidDataException("Preview identity is missing.");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new[] { job.Project, job.CardKey })));
        return "rt-preview-" + Convert.ToHexStringLower(hash)[..24];
    }

    private string ValidateDeployment(PreviewRunZoneJob job)
    {
        if (!Uri.TryCreate(job.Address, UriKind.Absolute, out var address) || address.Scheme != "https"
            || !address.IsDefaultPort || address.AbsolutePath != "/" || address.Query.Length != 0
            || address.Fragment.Length != 0 || address.UserInfo.Length != 0 || !RunTargetNames.IsDomain(address.Host)
            || !address.Host.EndsWith("." + baseDomain, StringComparison.Ordinal))
            throw new InvalidDataException("Preview address must be an HTTPS hostname under the configured preview base domain.");
        if (job.Template is not ("static" or "container")
            || (job.Template == "container" && job.ContainerPort is < 1 or > 65535)
            || job.SourceCommit.Length != 40 || !job.SourceCommit.All(Uri.IsHexDigit)
            || string.IsNullOrWhiteSpace(job.SourceRef) || string.IsNullOrWhiteSpace(job.SourceRepository))
            throw new InvalidDataException("Invalid preview source or template.");
        return address.Host;
    }

    private string DirectoryFor(string key) => Path.Combine(store.PreviewsDirectory, key);
    private string ComposeFile(string key) => Path.Combine(DirectoryFor(key), "compose.yaml");

    private static void Require(RunTargetDockerResult result)
    {
        if (!result.Ok) throw new InvalidOperationException("Preview Docker operation failed: " + result.Detail);
    }
}
