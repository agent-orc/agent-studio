using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner.DeployAdapters;

internal sealed class EksDeployIdentity(DeployTargetTransport transport, TimeProvider clock)
{
    private sealed record Session(string AccessKey, string SecretKey, string Token);

    internal async Task<string> ExchangeAsync(FederatedDeployTarget target, string assertion, CancellationToken ct)
    {
        var host = $"sts.{target.Region}.amazonaws.com";
        using var request = WorkloadFederationRequests.Aws(host, target.RoleArn!, "studio-deploy", "3600", assertion);
        using var response = await transport.SendAsync(request, ct, exchange: true);
        try
        {
            using var reader = XmlReader.Create(await response.Content.ReadAsStreamAsync(ct),
                new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit });
            var body = await XDocument.LoadAsync(reader, LoadOptions.None, ct);
            var result = body.Root?.Elements().FirstOrDefault(element => element.Name.LocalName == "AssumeRoleWithWebIdentityResult");
            var credentials = result?.Elements().FirstOrDefault(element => element.Name.LocalName == "Credentials");
            string? Read(string key) => credentials?.Elements().FirstOrDefault(element => element.Name.LocalName == key)?.Value;
            string Require(string key) => Read(key) is { Length: > 0 } value ? value
                : throw new FederationFailure("federation-response-invalid");

            DeployTargetTransport.RequireExpiration(Read("Expiration"), clock);
            var session = new Session(Require("AccessKeyId"), Require("SecretAccessKey"), Require("SessionToken"));
            return CreateClusterToken(target, host, session, clock.GetUtcNow());
        }
        catch (XmlException)
        {
            throw new FederationFailure("federation-response-invalid");
        }
    }

    // EKS authenticates an IAM role with a SigV4 presigned GetCallerIdentity
    // request. The signed cluster header binds the token to this cluster.
    private static string CreateClusterToken(FederatedDeployTarget target, string host, Session session, DateTimeOffset now)
    {
        var date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var timestamp = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var scope = $"{date}/{target.Region}/sts/aws4_request";
        const string algorithm = "AWS4-HMAC-SHA256";
        const string headers = "host;x-k8s-aws-id";
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["Action"] = "GetCallerIdentity",
            ["Version"] = "2011-06-15",
            ["X-Amz-Algorithm"] = algorithm,
            ["X-Amz-Credential"] = session.AccessKey + "/" + scope,
            ["X-Amz-Date"] = timestamp,
            ["X-Amz-Expires"] = "60",
            ["X-Amz-Security-Token"] = session.Token,
            ["X-Amz-SignedHeaders"] = headers
        };
        var query = string.Join('&', fields.Select(field =>
            Uri.EscapeDataString(field.Key) + "=" + Uri.EscapeDataString(field.Value)));
        var canonical = $"GET\n/\n{query}\nhost:{host}\nx-k8s-aws-id:{target.ClusterName}\n\n{headers}\n{Hash("")}";
        var toSign = $"{algorithm}\n{timestamp}\n{scope}\n{Hash(canonical)}";
        var signingKey = Sign(Sign(Sign(Sign(Encoding.UTF8.GetBytes("AWS4" + session.SecretKey), date),
            target.Region!), "sts"), "aws4_request");
        var signature = Convert.ToHexStringLower(Sign(signingKey, toSign));
        var presigned = $"https://{host}/?{query}&X-Amz-Signature={signature}";
        return "k8s-aws-v1." + Convert.ToBase64String(Encoding.UTF8.GetBytes(presigned))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static byte[] Sign(byte[] key, string value) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
