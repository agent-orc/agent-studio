using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts.GitHubApp;

/// <summary>Studio-issued repository credentials. The signing key and revocation directory are authority-owned.</summary>
public sealed class HostedRepositoryCredentials(string? baseUrl, string? keyFile, TimeProvider clock, bool createKey = false)
{
    public const string Coding = "coding";
    public const string Integration = "integration";
    public const string Review = "review";
    public const string Setup = "setup";
    public const string DirectoryName = ".security/hosted-repositories";
    private const string Prefix = "studio-git.";

    public bool Configured => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
        && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) && uri.AbsolutePath == "/" && uri.UserInfo.Length == 0
        && uri.Query.Length == 0 && uri.Fragment.Length == 0 && !string.IsNullOrWhiteSpace(keyFile);

    public static bool IsRepositoryUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
        var segments = uri.AbsolutePath.Split('/');
        if (segments.Length != 4 || segments[1] != "git"
            || !Regex.IsMatch(segments[3], @"^PROJ-[0-9]{3,}\.git$")) return false;
        var workspace = Uri.UnescapeDataString(segments[2]);
        return workspace.Length > 0 && workspace.All(value => char.IsLetterOrDigit(value) || value is '-' or '_');
    }

    public string Url(string workspace, string project)
    {
        if (!Configured) throw new InvalidOperationException("Hosted Git is not configured.");
        var url = baseUrl!.TrimEnd('/') + "/git/" + Uri.EscapeDataString(workspace) + "/" + project + ".git";
        if (!IsRepositoryUrl(url)) throw new ArgumentException("Invalid hosted repository URL.");
        return url;
    }

    public bool Owns(string? url) => Configured && IsRepositoryUrl(url)
        && url!.StartsWith(baseUrl!.TrimEnd('/') + "/git/", StringComparison.Ordinal);

    public RepositoryCredential Issue(string url, string role)
    {
        if (!Owns(url) || role is not (Coding or Integration or Review or Setup))
            throw new ArgumentException("Invalid hosted repository credential scope.");
        var expires = clock.GetUtcNow().AddHours(1).UtcDateTime;
        var grant = new HostedGitGrant(url, role, expires, Guid.NewGuid().ToString("N"));
        var payload = Convert.ToHexString(JsonSerializer.SerializeToUtf8Bytes(grant));
        var signature = Convert.ToHexString(Sign(payload));
        return new(url, GitHubAppBroker.CredentialUsername, Prefix + payload + "." + signature,
            expires, role == Review ? RepositoryAccess.Read : RepositoryAccess.Write);
    }

    public HostedGitGrant? Validate(string? token, string url)
    {
        var grant = Decode(token);
        return grant is not null && grant.RepositoryUrl == url && grant.ExpiresAtUtc > clock.GetUtcNow().UtcDateTime
            && !File.Exists(RevocationPath(grant)) ? grant : null;
    }

    public static bool IsHostedToken(string token) => token.StartsWith(Prefix, StringComparison.Ordinal);

    public bool Revoke(string token)
    {
        var grant = Decode(token);
        if (grant is null) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(RevocationPath(grant))!);
        using var marker = File.Open(RevocationPath(grant), FileMode.OpenOrCreate, FileAccess.Write);
        return true;
    }

    private HostedGitGrant? Decode(string? token)
    {
        if (!Configured || token is null || !IsHostedToken(token) || token.Length > 8192) return null;
        var parts = token[Prefix.Length..].Split('.');
        if (parts.Length != 2) return null;
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(Sign(parts[0]), Convert.FromHexString(parts[1]))) return null;
            return JsonSerializer.Deserialize<HostedGitGrant>(Convert.FromHexString(parts[0]));
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }

    private byte[] Sign(string payload)
    {
        if (createKey && !File.Exists(keyFile)) CreateKey();
        var key = File.ReadAllBytes(keyFile!);
        try
        {
            if (key.Length < 32) throw new InvalidDataException("Hosted Git signing key must contain at least 32 bytes.");
            return HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(payload));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private void CreateKey()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keyFile!))!);
        var temporary = keyFile + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(RandomNumberGenerator.GetBytes(32));
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporary, keyFile!); }
            catch (IOException) when (File.Exists(keyFile)) { }
        }
        finally { File.Delete(temporary); }
    }

    private string RevocationPath(HostedGitGrant grant) => Path.Combine(keyFile! + ".revoked", grant.Id);
}

public sealed record HostedGitGrant(string RepositoryUrl, string Role, DateTime ExpiresAtUtc, string Id);
