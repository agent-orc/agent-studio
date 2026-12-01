using System.Net.Http.Headers;
using AgentStudio.Bff;
using AgentStudio.TaskServer.Contracts;

if (args is ["--version"] or ["-V"])
{
    Console.WriteLine(StudioBffVersion.Display);
    return;
}

var bundledStudio = Path.Combine(AppContext.BaseDirectory, "wwwroot");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = Directory.Exists(bundledStudio) ? bundledStudio : null,
});
var browserRoot = builder.Configuration["Studio:BrowserRoot"];
if (!string.IsNullOrWhiteSpace(browserRoot))
{
    var fullRoot = Path.GetFullPath(browserRoot);
    if (!File.Exists(Path.Combine(fullRoot, "index.html")))
        throw new InvalidOperationException($"Studio browser bundle is missing index.html: {fullRoot}");
    var backendBaseUrl = builder.Configuration["Studio:BackendBaseUrl"]
        ?? throw new InvalidOperationException("Studio:BackendBaseUrl is required when Studio:BrowserRoot is set.");
    if (!Uri.TryCreate(backendBaseUrl, UriKind.Absolute, out var backendUri)
        || backendUri.Scheme != Uri.UriSchemeHttp || !backendUri.IsLoopback)
        throw new InvalidOperationException("Studio:BackendBaseUrl must be a loopback HTTP URL.");
    builder.WebHost.UseWebRoot(fullRoot);
    builder.Services.AddHttpClient("studio-api", client =>
    {
        client.BaseAddress = backendUri;
        client.Timeout = TimeSpan.FromSeconds(100);
    });
}
var taskServerUrl = builder.Configuration["TaskServer:BaseUrl"]
    ?? throw new InvalidOperationException("TaskServer:BaseUrl is required.");
var allowedOrigins = (builder.Configuration["Studio:AllowedOrigins"] ?? "http://127.0.0.1:4011,http://localhost:4011,http://127.0.0.1:5031,http://localhost:5031")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (allowedOrigins.Length == 0 || allowedOrigins.Any(origin =>
        !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        || !string.Equals(uri.GetLeftPart(UriPartial.Authority), origin, StringComparison.Ordinal)
        || (uri.Scheme != Uri.UriSchemeHttps &&
            !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))))
    throw new InvalidOperationException("Studio:AllowedOrigins must contain exact HTTPS origins or local HTTP origins.");
builder.Services.AddHttpClient("task-server", client =>
{
    client.BaseAddress = new Uri(taskServerUrl);
    client.Timeout = TimeSpan.FromSeconds(Math.Clamp(
        builder.Configuration.GetValue<int?>("TaskServer:RequestTimeoutSeconds") ?? 100, 1, 600));
    var bearerToken = ReadTaskServerToken(builder.Configuration);
    if (!string.IsNullOrWhiteSpace(bearerToken))
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
    // The Task Server must require the caller's session on interactive ledger routes.
    client.DefaultRequestHeaders.Add(TaskServerProtocol.BrowserRequestHeader, "1");
    client.DefaultRequestHeaders.Add(TaskServerProtocol.HeaderName, TaskServerProtocol.Current.ToString());
    client.DefaultRequestHeaders.Add(TaskServerProtocol.ClientVersionHeaderName,
        typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "unknown");
})
.ConfigurePrimaryHttpMessageHandler(() =>
{
    // UseCookies = false: the pooled handler is shared by every Studio caller,
    // so a cookie jar would capture one user's Task Server session cookie
    // (ts-studio-session) and replay it for everyone else.
    var expectedFingerprint = builder.Configuration["TaskServer:TlsServerCertificateSha256"]?.Trim();
    if (string.IsNullOrWhiteSpace(expectedFingerprint))
        return new HttpClientHandler { UseCookies = false };
    return new HttpClientHandler
    {
        UseCookies = false,
        ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            certificate is not null
            && (errors & ~System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors) == 0
            && certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow
            && certificate.NotAfter.ToUniversalTime() >= DateTime.UtcNow
            && string.Equals(
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(certificate.RawData)),
                expectedFingerprint,
                StringComparison.OrdinalIgnoreCase),
    };
});

var app = builder.Build();
if (File.Exists(Path.Combine(app.Environment.WebRootPath ?? string.Empty, "index.html")))
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
    app.MapFallbackToFile("index.html");
}
app.MapGet("/healthz", () => Results.Ok(new { status = "live", role = "studio-bff" }));
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/v1")
        || context.Request.Path.StartsWithSegments("/hubs"))
    {
        var origin = context.Request.Headers.Origin.ToString();
        if ((!string.IsNullOrEmpty(origin) && !allowedOrigins.Contains(origin, StringComparer.Ordinal))
            || (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method)
                || HttpMethods.IsPatch(context.Request.Method) || HttpMethods.IsDelete(context.Request.Method))
                && string.IsNullOrEmpty(origin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { code = "studio-origin-rejected" });
            return;
        }
    }
    await next(context);
});
const string StudioSessionCookie = "ts-studio-session";
RequestDelegate proxyToTaskServer = async context =>
{
    context.Response.Headers["X-Studio-Backend"] = "studio-bff";
    var client = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("task-server");
    var target = context.Request.Path + context.Request.QueryString;
    using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
    if (context.Request.ContentLength > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
    {
        request.Content = new StreamContent(context.Request.Body);
        if (MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var mediaType))
            request.Content.Headers.ContentType = mediaType;
    }
    foreach (var header in new[] { "X-Actor-Id", "X-Client-Id", "Idempotency-Key", "If-Match" })
        if (context.Request.Headers.TryGetValue(header, out var value))
            request.Headers.TryAddWithoutValidation(header, value.ToArray());
    // The middleware above validates this browser origin before WebAuthn sees it.
    if (context.Request.Headers.Origin is { Count: 1 } origin)
        request.Headers.TryAddWithoutValidation("X-Studio-Public-Origin", origin[0]);
    // I05: the human session rides in the edge's own HttpOnly cookie and is
    // relayed as a header. The edge's service bearer never leaves this process.
    if (context.Request.Cookies.TryGetValue(StudioSessionCookie, out var sessionToken)
        && !string.IsNullOrWhiteSpace(sessionToken))
        request.Headers.TryAddWithoutValidation("X-Studio-Session-Token", sessionToken);

    HttpResponseMessage response;
    try
    {
        response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
    }
    catch (Exception ex) when (ex is HttpRequestException
        || ex is TaskCanceledException && !context.RequestAborted.IsCancellationRequested)
    {
        // No local fallback: the edge holds no task store and never writes tasks itself.
        context.Response.StatusCode = StatusCodes.Status502BadGateway;
        await context.Response.WriteAsJsonAsync(new ApiError(
            "task-server-unavailable", "The Task Server is unavailable; nothing was written."));
        return;
    }
    using var _ = response;
    context.Response.StatusCode = (int)response.StatusCode;
    if (response.Headers.CacheControl is { } cacheControl)
        context.Response.Headers.CacheControl = cacheControl.ToString();
    if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        foreach (var cookie in cookies.Where(cookie => cookie.StartsWith("ts-studio-", StringComparison.Ordinal)))
            context.Response.Headers.Append("Set-Cookie", cookie);
    if (response.Content.Headers.ContentType is not null)
        context.Response.ContentType = response.Content.Headers.ContentType.ToString();
    await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
};
app.Map("/api/v1/{**path}", proxyToTaskServer);
app.Map("/hubs/{**path}", proxyToTaskServer);
if (!string.IsNullOrWhiteSpace(browserRoot))
{
    app.Map("/api/{**path}", async context =>
    {
        var client = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("studio-api");
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method),
            context.Request.Path + context.Request.QueryString);
        if (context.Request.ContentLength > 0 || context.Request.Headers.ContainsKey("Transfer-Encoding"))
        {
            request.Content = new StreamContent(context.Request.Body);
            if (MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var mediaType))
                request.Content.Headers.ContentType = mediaType;
        }
        foreach (var header in new[] { "Cookie", "Origin", "Authorization", "X-Actor-Id", "X-Client-Id", "Idempotency-Key", "If-Match" })
            if (context.Request.Headers.TryGetValue(header, out var value))
                request.Headers.TryAddWithoutValidation(header, value.ToArray());
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        context.Response.StatusCode = (int)response.StatusCode;
        if (response.Content.Headers.ContentType is not null)
            context.Response.ContentType = response.Content.Headers.ContentType.ToString();
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
            foreach (var cookie in cookies)
                context.Response.Headers.Append("Set-Cookie", cookie);
        await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    });
    app.UseDefaultFiles();
    app.UseStaticFiles();
    app.MapFallbackToFile("index.html");
}

await app.RunAsync();

static string? ReadTaskServerToken(IConfiguration configuration)
{
    var legacy = configuration["TaskServer:BearerToken"]?.Trim();
    var direct = configuration["TaskServer:AuthToken"]?.Trim();
    var file = configuration["TaskServer:AuthTokenFile"]?.Trim();
    if (!string.IsNullOrWhiteSpace(direct) && !string.IsNullOrWhiteSpace(file))
        throw new InvalidOperationException(
            "Configure only one of TaskServer:AuthToken or TaskServer:AuthTokenFile.");
    if (!string.IsNullOrWhiteSpace(file))
    {
        var resolved = Path.GetFullPath(file);
        if (!File.Exists(resolved))
            throw new InvalidOperationException(
                $"TaskServer:AuthTokenFile does not exist: {resolved}");
        direct = File.ReadAllText(resolved).Trim();
    }
    if (!string.IsNullOrWhiteSpace(direct)
        && !string.IsNullOrWhiteSpace(legacy))
    {
        throw new InvalidOperationException(
            "Configure TaskServer:AuthToken or the legacy TaskServer:BearerToken, not both.");
    }
    return string.IsNullOrWhiteSpace(direct) ? legacy : direct;
}

public partial class Program;
