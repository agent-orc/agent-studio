using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TaskServer.Execution;

public sealed record KubernetesFixtureWork(string CallbackUrl);

/// <summary>The DEV pilot is deliberately limited to a fixed, provider-free command.</summary>
public static partial class KubernetesFixturePlan
{
    public const string Namespace = "studio-dev-jobs";
    public const string AttemptLabel = "studio.agent/attempt-id";
    public const string RuntimeClass = "kata";
    public const int SchedulingSeconds = 60;
    public const int ActiveSeconds = 180;
    public const int CreateRequestSeconds = 10;
    public const int CreateUncertaintySeconds = 30;
    public const string ResultPrefix = "studio-fixture-ok:";

    [GeneratedRegex("^[a-zA-Z0-9]([a-zA-Z0-9_.-]{0,61}[a-zA-Z0-9])?$")]
    private static partial Regex LabelValue();
    [GeneratedRegex("^[a-z0-9][a-z0-9./:_-]+@sha256:[0-9a-f]{64}$")]
    private static partial Regex DigestImage();

    public static void Validate(AttemptExecutionRequest request, KubernetesFixtureWork work)
    {
        if (!LabelValue().IsMatch(request.Key.AttemptId) || string.IsNullOrWhiteSpace(request.Key.LeaseId)
            || request.Key.Fence <= 0 || !AttemptExecutionRoles.IsKnown(request.Role))
            throw new ArgumentException("The fixture needs a valid attempt label, lease, fence and role.");
        if (request.Choice.Image is not { } image || !DigestImage().IsMatch(image))
            throw new ArgumentException("The fixture image must be pinned by SHA-256 digest.");
        if (!Uri.TryCreate(work.CallbackUrl, UriKind.Absolute, out var callback)
            || callback.Scheme is not ("http" or "https") || callback.UserInfo.Length != 0
            || callback.AbsolutePath != "/start" || callback.Query.Length != 0 || callback.Fragment.Length != 0)
            throw new ArgumentException("The fixture needs an absolute HTTP(S) start-grant callback URL.");
    }

    public static string JobName(AttemptExecutionKey key) => "studio-fixture-" + Hash(
        key.AttemptId + ":" + key.Fence.ToString(CultureInfo.InvariantCulture))[..32];

    public static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string Binding(AttemptExecutionRequest request, KubernetesFixtureWork work, string grantToken)
        => Hash(JsonSerializer.Serialize(new { request.Key, request.Choice.Image, work.CallbackUrl, RuntimeClass, grantToken }));

    public static string Render(AttemptExecutionRequest request, KubernetesFixtureWork work, string grantToken)
    {
        Validate(request, work);
        var labels = new Dictionary<string, string> { [AttemptLabel] = request.Key.AttemptId };
        var annotations = new Dictionary<string, string>
        {
            ["studio.agent/lease-id"] = request.Key.LeaseId,
            ["studio.agent/fence"] = request.Key.Fence.ToString(CultureInfo.InvariantCulture),
            ["studio.agent/binding"] = Binding(request, work, grantToken),
        };
        var resources = new Dictionary<string, string> { ["cpu"] = "250m", ["memory"] = "128Mi", ["ephemeral-storage"] = "32Mi" };
        return JsonSerializer.Serialize(new
        {
            apiVersion = "batch/v1", kind = "Job",
            metadata = new { name = JobName(request.Key), @namespace = Namespace, labels, annotations },
            spec = new
            {
                completions = 1, parallelism = 1, backoffLimit = 0, activeDeadlineSeconds = ActiveSeconds,
                template = new
                {
                    metadata = new { labels },
                    spec = new
                    {
                        runtimeClassName = RuntimeClass, restartPolicy = "Never", automountServiceAccountToken = false,
                        hostNetwork = false, hostPID = false, hostIPC = false,
                        securityContext = new { runAsNonRoot = true, runAsUser = 10001, seccompProfile = new { type = "RuntimeDefault" } },
                        containers = new[] { new
                        {
                            name = "fixture", image = request.Choice.Image,
                            command = new[] { "/bin/sh", "-ec" },
                            args = new[] { "until curl --disable --fail --silent --max-time 5 -X POST -H \"Authorization: Bearer $GRANT_TOKEN\" --data \"$POD_UID\" \"$GRANT_URL\" >/dev/null; do sleep 2; done\nprintf 'studio-fixture-ok:%s\\n' \"$POD_UID\"" },
                            env = new object[]
                            {
                                new { name = "POD_UID", valueFrom = new { fieldRef = new { fieldPath = "metadata.uid" } } },
                                new { name = "GRANT_TOKEN", value = grantToken },
                                new { name = "GRANT_URL", value = work.CallbackUrl },
                            },
                            securityContext = new { allowPrivilegeEscalation = false, readOnlyRootFilesystem = true, capabilities = new { drop = new[] { "ALL" } } },
                            resources = new { requests = resources, limits = resources },
                        } },
                    },
                },
            },
        });
    }
}
