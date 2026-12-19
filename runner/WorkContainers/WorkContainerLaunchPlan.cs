using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentRunner.WorkContainers;

/// <summary>
/// One claimed attempt as the executor sees it. Lease, fence and authority
/// epoch come from the Task Server claim and are copied onto every container
/// and volume so a restarted host can reconcile them with authority.
/// </summary>
public sealed record WorkContainerAttempt(
    string HostId,
    string Role,
    string AttemptId,
    string LeaseId,
    long Fence,
    long AuthorityEpoch,
    string RepositoryKey,
    string RepositorySource,
    string ExactSha,
    IReadOnlyList<string> Command,
    IReadOnlyDictionary<string, string>? Environment = null)
{
    public WorkContainerSourceLineage? SourceLineage { get; init; }
    public bool PrepareProject { get; init; }
    public bool ExportResult { get; init; }
}

public sealed record WorkContainerSourceLineage(
    string WorkBranch, string IntegrationRef, string? DeliverySha, string? IntegrationSha);

public sealed record WorkContainerMount(string Type, string Source, string Target, bool ReadOnly);

/// <summary>The complete, validated container launch for one attempt.</summary>
public sealed record WorkContainerLaunchPlan(
    string ContainerName,
    string AttemptVolume,
    string Image,
    IReadOnlyDictionary<string, string> Labels,
    IReadOnlyList<WorkContainerMount> Mounts,
    IReadOnlyList<string> CreateArguments,
    WorkContainerLimits Limits,
    int Uid,
    IReadOnlyList<string> PrepareArguments)
{
    /// <summary>The one-shot ownership step's container, removed with the attempt.</summary>
    public string PrepareContainerName => ContainerName + "-prepare";
}

/// <summary>
/// Pure translation from attempt, image and admitted limits to the runtime
/// command line. Both Docker and Podman accept the same <c>create</c> flags.
/// </summary>
public static class WorkContainerLaunchPlanner
{
    public const string ManagedLabel = "agent-studio.work-container";
    public const string HostLabel = "agent-studio.host";
    public const string RoleLabel = "agent-studio.role";
    public const string AttemptLabel = "agent-studio.attempt";
    public const string LeaseLabel = "agent-studio.lease";
    public const string FenceLabel = "agent-studio.fence";
    public const string EpochLabel = "agent-studio.epoch";
    public const string GrantLabel = "agent-studio.grant-half-cores";
    public const string ImageLabel = "agent-studio.image";

    /// <summary>Non-root identity baked into every role image (see deploy/work-container/Dockerfile).
    /// SM-11: attempts run under their own <see cref="WorkContainerIdentity"/> UID instead.</summary>
    public const string ContainerUser = "10001:10001";
    public const string SecretDirectory = "/run/agent-secrets";
    public const string WorkDirectory = "/work";
    public const string SourceMountTarget = "/mnt/source";

    /// <summary>Exit code the entry script returns when HEAD is not the expected SHA.</summary>
    public const int ShaMismatchExitCode = 86;
    public const int PreparationFailedExitCode = 88;

    private static readonly Regex Sha = new("^(?:[0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Key = new("^[a-z0-9][a-z0-9._-]{0,127}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex EnvironmentName = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // A secret travels as a file in the tmpfs mount (DP-S5), never as a value.
    private static readonly string[] SecretNameFragments = ["TOKEN", "SECRET", "PASSWORD", "PASSWD", "API_KEY", "PRIVATE_KEY", "CREDENTIAL"];

    /// <summary>
    /// SM-11: caches are per repository. One shared mirror volume would show
    /// every attempt the mirrors, and so the source, of every other project.
    /// </summary>
    internal static readonly string[] SeedNames = ["npm", "nuget", "playwright", "repo"];

    public static string CacheVolume(string cache, string repositoryKey, int version)
        => $"agent-seed-{cache}-{repositoryKey}-v{version}";

    public static WorkContainerLaunchPlan Plan(
        WorkContainerAttempt attempt, string image, WorkContainerLimits limits, WorkContainerSettings settings,
        bool credentialRequired = false, int? uid = null)
    {
        Validate(attempt, image);
        var attemptUid = uid ?? WorkContainerIdentity.Allocate(attempt.AttemptId, attempt.Fence, new HashSet<int>());
        if (!WorkContainerIdentity.IsAttemptUid(attemptUid))
            throw new ArgumentException("A work container runs under an attempt UID.");
        var user = WorkContainerIdentity.User(attemptUid);
        var uidText = attemptUid.ToString(CultureInfo.InvariantCulture);
        var stem = $"agent-work-{Sanitize(attempt.AttemptId)}-f{attempt.Fence.ToString(CultureInfo.InvariantCulture)}";
        var labels = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            [ManagedLabel] = "1",
            [HostLabel] = attempt.HostId,
            [RoleLabel] = attempt.Role,
            [AttemptLabel] = attempt.AttemptId,
            [LeaseLabel] = attempt.LeaseId,
            [FenceLabel] = attempt.Fence.ToString(CultureInfo.InvariantCulture),
            [EpochLabel] = attempt.AuthorityEpoch.ToString(CultureInfo.InvariantCulture),
            [GrantLabel] = limits.HalfCores.ToString(CultureInfo.InvariantCulture),
            [ImageLabel] = image,
            [WorkContainerIdentity.UidLabel] = uidText,
        };

        var mounts = new List<WorkContainerMount> { new("volume", stem, WorkDirectory, false) };
        mounts.AddRange(SeedNames.Select(name =>
            new WorkContainerMount("volume", CacheVolume(name, attempt.RepositoryKey, settings.CacheVersion), $"/cache/{name}", true)));
        var source = attempt.RepositorySource;
        if (Path.IsPathRooted(source))
        {
            mounts.Add(new("bind", Path.GetFullPath(source), SourceMountTarget, true));
            source = SourceMountTarget;
        }
        foreach (var mount in mounts) ValidateMount(mount);

        var environment = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = $"{WorkDirectory}/home",
            ["DOTNET_CLI_HOME"] = $"{WorkDirectory}/home",
            ["DOTNET_PROCESSOR_COUNT"] = limits.ProcessorHint.ToString(CultureInfo.InvariantCulture),
            ["AGENT_SECRET_DIR"] = SecretDirectory,
            ["NUGET_FALLBACK_PACKAGES"] = "",
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        };
        foreach (var (name, value) in CheckoutEnvironment(attempt, source)) environment[name] = value;
        foreach (var (name, value) in PreparationCacheEnvironment.ContainerPaths("/work/cache")) environment[name] = value;
        foreach (var (name, value) in WorkerBuildServerHygiene.Variables) environment[name] = value;
        foreach (var (name, value) in attempt.Environment ?? new Dictionary<string, string>())
        {
            ValidateEnvironment(name);
            if (environment.ContainsKey(name)
                || name.StartsWith("AGENT_", StringComparison.Ordinal) || name.StartsWith("GIT_", StringComparison.Ordinal))
                throw new ArgumentException($"Environment '{name}' is reserved for the work container.");
            environment[name] = value;
        }
        // Git checks ownership of a bound bare source. Alternates only use the
        // object directory and never load repository configuration.
        var gitConfig = new List<(string Key, string Value)>
        {
            ("safe.directory", SourceMountTarget),
        };
        if (credentialRequired)
        {
            if (!HostedRepositoryCredentials.IsRepositoryUrl(attempt.RepositorySource)
                && GitHubRepositoryName.TryParse(attempt.RepositorySource)?.CloneUrl != attempt.RepositorySource)
                throw new ArgumentException("Brokered Git credentials require a canonical repository source.");
            environment["AGENT_SECRET_REQUIRED"] = "1";
            environment["GIT_TERMINAL_PROMPT"] = "0";
            gitConfig.Add(("credential.helper", "/usr/local/bin/agent-git-credential-helper"));
            gitConfig.Add(("credential.useHttpPath", "true"));
            gitConfig.Add(("http.followRedirects", "false"));
        }
        environment["GIT_CONFIG_COUNT"] = gitConfig.Count.ToString(CultureInfo.InvariantCulture);
        for (var index = 0; index < gitConfig.Count; index++)
        {
            environment[$"GIT_CONFIG_KEY_{index}"] = gitConfig[index].Key;
            environment[$"GIT_CONFIG_VALUE_{index}"] = gitConfig[index].Value;
        }

        var arguments = new List<string>
        {
            "create", "--entrypoint", "/usr/bin/env", "--name", stem,
            "--user", user,
            "--read-only",
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges",
            // A daemon restart must never revive a fenced attempt.
            "--restart", "no",
            "--cpus", limits.Cpus,
            "--memory", limits.MemoryBytes.ToString(CultureInfo.InvariantCulture),
            "--memory-swap", limits.MemoryBytes.ToString(CultureInfo.InvariantCulture),
            "--pids-limit", limits.PidsLimit.ToString(CultureInfo.InvariantCulture),
            "--network", settings.Network,
            "--tmpfs", "/tmp:rw,nosuid,nodev,size=1g",
            "--tmpfs", $"{SecretDirectory}:rw,noexec,nosuid,nodev,size=1m,mode=0700,uid={uidText},gid={WorkContainerIdentity.GroupId}",
            "--workdir", WorkDirectory,
        };
        foreach (var (name, value) in labels) arguments.AddRange(["--label", $"{name}={value}"]);
        foreach (var mount in mounts)
            arguments.AddRange(["--mount",
                $"type={mount.Type},source={mount.Source},target={mount.Target}{(mount.ReadOnly ? ",readonly" : "")}"]);
        foreach (var (name, value) in environment) arguments.AddRange(["--env", $"{name}={value}"]);
        arguments.Add(image);
        arguments.AddRange(["/bin/sh", "-c", EntryScript, "agent-work"]);
        arguments.AddRange(attempt.Command);

        // Root without network and with CHOWN and FOWNER only: hand the fresh
        // attempt volume to the attempt UID.
        var prepare = new List<string>
        {
            "run", "--rm", "--user", "0:0", "--network", "none", "--read-only", "--cap-drop", "ALL",
            "--cap-add", "CHOWN", "--cap-add", "FOWNER", "--security-opt", "no-new-privileges",
            "--name", stem + "-prepare", "--entrypoint", "/usr/bin/env",
        };
        // No grant label: the ownership step reserves no share of the host grant.
        foreach (var (name, value) in labels.Where(label => label.Key != GrantLabel))
            prepare.AddRange(["--label", $"{name}={value}"]);
        foreach (var mount in mounts.Where(mount => mount.Target == WorkDirectory))
            prepare.AddRange(["--mount", $"type=volume,source={mount.Source},target={mount.Target}"]);
        prepare.AddRange([image, "/bin/sh", "-c", PrepareScript, "agent-prepare", uidText]);

        return new WorkContainerLaunchPlan(stem, stem, image, labels, mounts, arguments, limits, attemptUid, prepare);
    }

    internal static IReadOnlyDictionary<string, string> CheckoutEnvironment(WorkContainerAttempt attempt, string source)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["AGENT_EXPECTED_SHA"] = attempt.ExactSha,
            ["AGENT_REPOSITORY_KEY"] = attempt.RepositoryKey,
            ["AGENT_REPOSITORY_SOURCE"] = source,
            ["AGENT_PREPARE_PROJECT"] = attempt.PrepareProject ? "1" : "0",
            ["AGENT_WORK_BRANCH"] = attempt.SourceLineage?.WorkBranch ?? "",
            ["AGENT_INTEGRATION_REF"] = attempt.SourceLineage?.IntegrationRef ?? "",
            ["AGENT_DELIVERY_SHA"] = attempt.SourceLineage?.DeliverySha ?? "",
            ["AGENT_INTEGRATION_SHA"] = attempt.SourceLineage?.IntegrationSha ?? "",
        };
        if (attempt.ExportResult) environment["AGENT_EXPORT_ROLE"] = attempt.Role;
        return environment;
    }

    /// <summary>Runs as root in the prepare container; its only input is the attempt UID.</summary>
    public const string PrepareScript = """
        set -eu
        chown "$1:10001" /work
        chmod 0700 /work
        """;

    /// <summary>Writes stdin into the private tmpfs as the container's own user (SM-11 attempt UID).</summary>
    public const string InjectTokenScript =
        "umask 077; cat > /run/agent-secrets/.github-token-next && mv /run/agent-secrets/.github-token-next /run/agent-secrets/github-token";

    /// <summary>Materializes the pinned source, stages private caches, and starts the attempt.</summary>
    public const string EntryScript = """
        set -eu
        umask 0077
        if [ "${AGENT_SECRET_REQUIRED:-0}" = 1 ]; then
          attempts=0
          until [ -r "$AGENT_SECRET_DIR/github-token" ]; do
            attempts=$((attempts + 1))
            if [ "$attempts" -ge 300 ]; then echo "AGENT_SECRET_UNAVAILABLE"; exit 87; fi
            sleep 0.1
          done
        fi
        if [ -z "$AGENT_REPOSITORY_SOURCE" ]; then
          echo "AGENT_PHASE first-command"
          status=0
          "$@" || status=$?
          echo "AGENT_PHASE exit $status"
          exit "$status"
        fi
        echo "AGENT_PHASE materialize"
        repo=/work/repo
        init_repo() {
          format=sha1
          if [ "${#AGENT_EXPECTED_SHA}" -eq 64 ]; then format=sha256; fi
          git init --quiet --object-format="$format" "$repo"
        }
        checkout_exact() {
          # A quiet checkout can exit zero after reporting a missing tree.
          git -C "$repo" ls-tree -r "$AGENT_EXPECTED_SHA" >/dev/null &&
            git -C "$repo" -c core.hooksPath=/dev/null checkout --quiet --detach "$AGENT_EXPECTED_SHA" &&
            [ "$(git -C "$repo" rev-parse HEAD)" = "$AGENT_EXPECTED_SHA" ]
        }
        verify_lineage() {
          for parent in "$AGENT_DELIVERY_SHA" "$AGENT_INTEGRATION_SHA"; do
            if [ -n "$parent" ] && ! git -C "$repo" merge-base --is-ancestor "$parent" HEAD; then
              return 1
            fi
          done
        }
        init_repo
        # Resolve the active pointer once. A quarantined generation keeps its
        # original path until all borrowers have gone, including across restarts.
        generation="$(readlink -e /cache/repo/current || true)"
        borrowed=0
        mirror_lineage_failed=0
        case "$generation" in
          /cache/repo/generations/*.git)
            if [ -d "$generation/objects" ]; then
              printf '%s\n' "$generation/objects" > "$repo/.git/objects/info/alternates"
              if git -C "$repo" cat-file -e "$AGENT_EXPECTED_SHA^{commit}" 2>/dev/null; then
                if checkout_exact 2>/dev/null; then
                  if verify_lineage 2>/dev/null; then
                    borrowed=1
                    echo "AGENT_CACHE repo hit"
                  else
                    mirror_lineage_failed=1
                  fi
                else
                  echo "AGENT_MIRROR_REJECTED ${generation##*/}"
                fi
              fi
              if [ "$borrowed" -eq 0 ]; then
                rm -rf -- "$repo"
                init_repo
              fi
            fi
            ;;
        esac
        if [ "$borrowed" -eq 0 ]; then
          echo "AGENT_CACHE repo miss"
          if ! git -C "$repo" fetch --quiet --no-tags -- "$AGENT_REPOSITORY_SOURCE" "$AGENT_EXPECTED_SHA" ||
             ! checkout_exact; then
            echo "AGENT_SHA_MISMATCH expected=$AGENT_EXPECTED_SHA actual=unavailable"
            exit 86
          fi
          if ! verify_lineage; then
            echo "AGENT_LINEAGE_MISMATCH"
            exit 86
          fi
          # The source proves the claim's lineage, so the failure was specific to the mirror.
          if [ "$mirror_lineage_failed" -eq 1 ]; then
            echo "AGENT_MIRROR_REJECTED ${generation##*/}"
          fi
        fi
        if [ -n "$AGENT_WORK_BRANCH" ]; then
          git check-ref-format "refs/heads/$AGENT_WORK_BRANCH"
          git -C "$repo" update-ref "refs/heads/$AGENT_WORK_BRANCH" "$AGENT_EXPECTED_SHA"
          git -C "$repo" symbolic-ref HEAD "refs/heads/$AGENT_WORK_BRANCH"
        fi
        echo "AGENT_SHA_VERIFIED $AGENT_EXPECTED_SHA"
        mkdir -p "$HOME" /work/cache
        for cache in npm nuget playwright; do
          seed="/cache/$cache/seed/content"
          private="/work/cache/$cache"
          mkdir "$private"
          if [ ! -d "$seed" ] || [ "$(cat "/cache/$cache/seed/subject-sha" 2>/dev/null || true)" != "$AGENT_EXPECTED_SHA" ] ||
             [ -z "$(ls -A -- "$seed")" ]; then
            echo "AGENT_CACHE $cache miss"
          elif [ "$cache" = nuget ]; then
            export NUGET_FALLBACK_PACKAGES="$seed"
            echo "AGENT_CACHE $cache hit"
          elif cp -R --reflink=always -- "$seed/." "$private" 2>/dev/null; then
            echo "AGENT_CACHE $cache hit"
          else
            rm -rf -- "$private"
            mkdir "$private"
            echo "AGENT_CACHE $cache cow-unavailable"
          fi
        done
        if bytes="$(du -s -B1 /work)"; then
          printf 'AGENT_ALLOCATED_BYTES checkout %s\n' "${bytes%%[[:space:]]*}"
        fi
        cd "$repo"
        if [ -n "${AGENT_EXPORT_ROLE:-}" ]; then
          export AGENT_WORKER_DIR=/work/worker JOB_RESULTS_DIR=/work/results
        fi
        if [ "$AGENT_PREPARE_PROJECT" = 1 ]; then
          if [ -z "${AGENT_EXPORT_ROLE:-}" ]; then
            exec dotnet /opt/agent-work/agent-host.dll work-container prepare-and-run "$@"
          fi
          set +e
          dotnet /opt/agent-work/agent-host.dll work-container prepare-and-run "$@"
          status=$?
        else
          echo "AGENT_PHASE first-command"
          set +e
          "$@"
          status=$?
          echo "AGENT_PHASE exit $status"
        fi
        if [ -n "${AGENT_EXPORT_ROLE:-}" ]; then
          dotnet /opt/agent-work/agent-host.dll work-container stage-result "${AGENT_EXPORT_ROLE:-}" "$AGENT_EXPECTED_SHA" || exit 89
        fi
        exit "$status"
        """;

    public static void Validate(WorkContainerAttempt attempt, string image)
    {
        if (!RoleImageManifest.IsPinned(image))
            throw new ArgumentException("Work container image must be digest pinned.");
        if (!RoleImageManifest.KnownRoles.Contains(attempt.Role, StringComparer.Ordinal))
            throw new ArgumentException($"Unknown work container role '{attempt.Role}'.");
        if (string.IsNullOrWhiteSpace(attempt.AttemptId) || string.IsNullOrWhiteSpace(attempt.LeaseId)
            || string.IsNullOrWhiteSpace(attempt.HostId))
            throw new ArgumentException("Attempt, lease and host identity are required.");
        if (attempt.Fence <= 0) throw new ArgumentException("A positive fence is required.");
        if (!Sha.IsMatch(attempt.ExactSha))
            throw new ArgumentException("An exact lowercase commit SHA is required.");
        if (!Key.IsMatch(attempt.RepositoryKey))
            throw new ArgumentException("Repository key must be a lowercase cache key.");
        if (attempt.SourceLineage is { } lineage
            && (string.IsNullOrWhiteSpace(lineage.WorkBranch) || string.IsNullOrWhiteSpace(lineage.IntegrationRef)
                || (lineage.DeliverySha is not null && !Sha.IsMatch(lineage.DeliverySha))
                || (lineage.IntegrationSha is not null && !Sha.IsMatch(lineage.IntegrationSha))))
            throw new ArgumentException("Prepared lineage requires branch names and exact commit IDs.");
        if (attempt.ExportResult && (attempt.AuthorityEpoch <= 0 || attempt.Role is not ("coding" or "review")
            || (attempt.Role == "coding" && attempt.SourceLineage is null)))
            throw new ArgumentException("Result export requires fenced coding or review authority and coding source lineage.");
        if (attempt.Command.Count == 0) throw new ArgumentException("A work command is required.");
        if (attempt.RepositorySource.Length == 0
            && (attempt.Role != "gate" || attempt.PrepareProject || attempt.ExportResult || attempt.SourceLineage is not null))
            throw new ArgumentException("An empty source is admitted only for a gate startup probe.");
        if (Path.IsPathRooted(attempt.RepositorySource)
            && !attempt.RepositorySource.TrimEnd('/').EndsWith(".git", StringComparison.Ordinal))
            throw new ArgumentException("A local repository source must be a bare repository path ending in .git.");
    }

    public static void ValidateMount(WorkContainerMount mount)
    {
        if (mount.Type == "bind")
        {
            if (!mount.ReadOnly || mount.Target != SourceMountTarget || !RoleImageManifest.CanonicalSource(mount.Source))
                throw new ArgumentException("Host binds require a canonical, read-only bare repository source at /mnt/source; the privileged launcher must approve the exact source.");
        }
        else if (mount.Type != "volume")
            throw new ArgumentException($"Unsupported mount type '{mount.Type}'.");
        else if (mount.Target == WorkDirectory ? mount.ReadOnly
                 : !mount.ReadOnly || !SeedNames.Any(name => mount.Target == $"/cache/{name}"))
            throw new ArgumentException("Only the attempt volume is writable. Seeds use fixed read-only targets.");
    }

    public static void ValidateEnvironment(string name)
    {
        if (!EnvironmentName.IsMatch(name))
            throw new ArgumentException($"Invalid environment name '{name}'.");
        var upper = name.ToUpperInvariant();
        if (WorkerEdgeCredentialBoundary.IsProtectedName(name)
            || upper == ProviderAuthEnvironment.ClaudeCodeOAuthToken
            || SecretNameFragments.Any(fragment => upper.Contains(fragment, StringComparison.Ordinal)))
            throw new ArgumentException($"Environment '{name}' looks like a secret; secrets reach a work container only as files.");
    }

    internal static string Sanitize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value.ToLowerInvariant())
            builder.Append(ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.' ? ch : '-');
        var text = builder.ToString().Trim('-', '.', '_');
        if (text.Length == 0) text = "attempt";
        if (text.Length > 64)
        {
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8].ToLowerInvariant();
            text = $"{text[..55]}-{digest}";
        }
        return text;
    }
}
