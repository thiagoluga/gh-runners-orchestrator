using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RunnerOrchestrator.Configuration;

namespace RunnerOrchestrator.Coordination;

/// <summary>
/// The coordinator's agent API (ADR 0009): <c>POST /agent/v1/sync</c> with a bearer token of the
/// agent's own. Plain HTTP inside the coordinator's Docker network; TLS and Cloudflare Access
/// sit in front of it in the tunnel, and no port is published. Bodies are never logged: a
/// response may hold a JIT configuration.
/// </summary>
internal sealed partial class AgentEndpoint(
    AgentRegistry registry,
    IOptions<OrchestratorOptions> options,
    ILogger<AgentEndpoint> logger) : BackgroundService
{
    public const string SyncPath = "/agent/v1/sync";
    public const int MaxBodyBytes = 256 * 1024;
    private const string Json = "application/json; charset=utf-8";
    private const string PlainText = "text/plain; charset=utf-8";

    private readonly TaskCompletionSource<bool> _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IReadOnlyList<(string Host, byte[] Hash)> _tokens = [.. options.Value.Agents
        .Select(agent => (agent.Name, Convert.FromHexString(agent.TokenSha256)))];

    /// <summary>Completes with true once the API listens, false when it could not.</summary>
    public Task<bool> Listening => _listening.Task;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        using var listener = new HttpListener();
        try
        {
            // Plain HTTP on purpose: only cloudflared, on the same private network, reaches it.
            listener.Prefixes.Add(string.Create(CultureInfo.InvariantCulture, $"http://{settings.AgentHost}:{settings.AgentPort}/")); // NOSONAR S5332
            listener.Start();
        }
        catch (Exception exception) when (exception is HttpListenerException or ArgumentException)
        {
            // Without the API no agent can sync, so the coordinator must not look healthy.
            LogListenFailed(logger, settings.AgentPort, exception.Message);
            _listening.TrySetResult(false);
            throw;
        }

        LogListening(logger, settings.AgentPort);
        _listening.TrySetResult(true);
        using var registration = stoppingToken.Register(listener.Stop);
        while (!stoppingToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    break;
                }

                // Stop the process: the container restarts it, and a coordinator no agent
                // can reach must not look alive.
                LogAcceptFailed(logger, exception.Message);
                throw;
            }

            // One slow client must not hold up the others.
            _ = Task.Run(() => ServeAsync(context, stoppingToken), CancellationToken.None);
        }
    }

    /// <summary>Answers one request; separated from the listener for tests.</summary>
    public async Task<(int Code, string ContentType, byte[] Body)> HandleAsync(
        string method, string path, string? authorization, long? contentLength, Stream body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (!string.Equals(path, SyncPath, StringComparison.Ordinal))
        {
            return Text(404, "not found");
        }

        if (!string.Equals(method, "POST", StringComparison.Ordinal))
        {
            return Text(405, "method not allowed");
        }

        if (Authenticate(authorization) is not { } host)
        {
            LogUnauthorized(logger);
            return Text(401, "unauthorized");
        }

        if (contentLength is > MaxBodyBytes)
        {
            return Text(413, "too large");
        }

        var bytes = await ReadAsync(body, cancellationToken).ConfigureAwait(false);
        if (bytes is null)
        {
            return Text(413, "too large");
        }

        AgentSyncRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(bytes, AgentJsonContext.Default.AgentSyncRequest);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is null)
        {
            return Text(400, "invalid JSON");
        }

        try
        {
            var response = registry.Sync(host, request);
            return (200, Json, JsonSerializer.SerializeToUtf8Bytes(response, AgentJsonContext.Default.AgentSyncResponse));
        }
        catch (AgentReportException exception)
        {
            LogReportRefused(logger, host, exception.Message);
            return Text(422, exception.Message);
        }
    }

    /// <summary>The host whose token this is, comparing every hash in constant time.</summary>
    internal string? Authenticate(string? authorization)
    {
        const string scheme = "Bearer ";
        if (authorization is null || !authorization.StartsWith(scheme, StringComparison.Ordinal) || authorization.Length > 512)
        {
            return null;
        }

        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(authorization[scheme.Length..].Trim()));
        string? match = null;
        foreach (var (host, hash) in _tokens)
        {
            if (CryptographicOperations.FixedTimeEquals(presented, hash))
            {
                match = host;
            }
        }

        return match;
    }

    private static async Task<byte[]?> ReadAsync(Stream body, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return buffer.ToArray();
    }

    private static (int, string, byte[]) Text(int code, string text) => (code, PlainText, Encoding.UTF8.GetBytes(text + "\n"));

    private async Task ServeAsync(HttpListenerContext context, CancellationToken stoppingToken)
    {
        var response = context.Response;
        try
        {
            var request = context.Request;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var (code, contentType, body) = await HandleAsync(request.HttpMethod, request.Url?.AbsolutePath ?? string.Empty,
                request.Headers["Authorization"], request.HasEntityBody ? request.ContentLength64 : 0, request.InputStream, timeout.Token).ConfigureAwait(false);
            response.StatusCode = code;
            response.ContentType = contentType;
            response.Headers["Cache-Control"] = "no-store";
            response.ContentLength64 = body.Length;
            await response.OutputStream.WriteAsync(body, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The client went away or the request took too long; nothing to answer.
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception exception) when (exception is HttpListenerException or IOException or ObjectDisposedException)
            {
                // Already closed by the client.
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Agent API listening on port {Port}")]
    private static partial void LogListening(ILogger logger, int port);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Agent API could not listen on port {Port}: {Reason}")]
    private static partial void LogListenFailed(ILogger logger, int port, string reason);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Agent API stopped accepting requests: {Reason}")]
    private static partial void LogAcceptFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Agent API refused a request without a valid agent token")]
    private static partial void LogUnauthorized(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Report of agent {Host} refused: {Reason}")]
    private static partial void LogReportRefused(ILogger logger, string host, string reason);
}
