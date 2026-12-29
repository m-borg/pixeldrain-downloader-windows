using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace PixeldrainDownloader.Core.Services;

public sealed record Aria2RpcStatus(
    string Status,
    long CompletedLength,
    long TotalLength,
    long DownloadSpeedBytes,
    int Connections,
    string? ErrorCode,
    string? ErrorMessage,
    IReadOnlyList<string> ActiveUris)
{
    public double SpeedMBps => DownloadSpeedBytes / 1_048_576.0;
}

internal sealed class Aria2RpcClient
{
    private static readonly HttpClient LoopbackClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    private readonly Uri _endpoint;
    private readonly string _secretToken;
    private int _requestId;

    public Aria2RpcClient(int port, string secret)
    {
        _endpoint = new Uri($"http://127.0.0.1:{port}/jsonrpc");
        _secretToken = $"token:{secret}";
    }

    public static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async Task<bool> WaitUntilReadyAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var doc = await CallAsync("aria2.getVersion", [_secretToken], ct).ConfigureAwait(false);
                if (doc is not null) return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
            catch
            {
                // Server not listening yet.
            }

            try
            {
                await Task.Delay(60, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return false;
    }

    public async Task<string?> AddUriAsync(
        IReadOnlyList<string> uris,
        IReadOnlyDictionary<string, string> options,
        CancellationToken ct)
    {
        using var doc = await CallAsync("aria2.addUri", [_secretToken, uris, options], ct).ConfigureAwait(false);
        if (doc is not null && doc.RootElement.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.String)
        {
            return resultEl.GetString();
        }
        return null;
    }

    public async Task<Aria2RpcStatus?> TellStatusAsync(string gid, CancellationToken ct)
    {
        string[] keys =
        [
            "status",
            "completedLength",
            "totalLength",
            "downloadSpeed",
            "connections",
            "errorCode",
            "errorMessage",
            "files"
        ];

        using var doc = await CallAsync("aria2.tellStatus", [_secretToken, gid, keys], ct).ConfigureAwait(false);
        if (doc is null || !doc.RootElement.TryGetProperty("result", out var res) || res.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var status = GetString(res, "status") ?? string.Empty;
        var completed = GetLong(res, "completedLength");
        var total = GetLong(res, "totalLength");
        var speed = GetLong(res, "downloadSpeed");
        var connections = (int)GetLong(res, "connections");
        var errorCode = GetString(res, "errorCode");
        var errorMessage = GetString(res, "errorMessage");

        var activeUris = new List<string>();
        if (res.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var fileEl in filesEl.EnumerateArray())
            {
                if (fileEl.TryGetProperty("uris", out var urisEl) && urisEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var uriEl in urisEl.EnumerateArray())
                    {
                        var uriStatus = GetString(uriEl, "status");
                        var uriStr = GetString(uriEl, "uri");
                        if (string.Equals(uriStatus, "used", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(uriStr))
                        {
                            activeUris.Add(uriStr);
                        }
                    }
                }
            }
        }

        return new Aria2RpcStatus(status, completed, total, speed, connections, errorCode, errorMessage, activeUris);
    }

    public async Task GracefulShutdownAsync(string? gid)
    {
        // Each RPC call gets its own independent timeout so a slow forcePause flushing NTFS
        // never cancels the subsequent shutdown / forceShutdown call.
        if (!string.IsNullOrEmpty(gid))
        {
            await TryCallWithTimeoutAsync("aria2.forcePause", [_secretToken, gid], TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
        }

        var shutdownOk = await TryCallWithTimeoutAsync("aria2.shutdown", [_secretToken], TimeSpan.FromMilliseconds(2000)).ConfigureAwait(false);
        if (!shutdownOk)
        {
            await TryCallWithTimeoutAsync("aria2.forceShutdown", [_secretToken], TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false);
        }
    }

    private async Task<bool> TryCallWithTimeoutAsync(string method, object[] parameters, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            using var doc = await CallAsync(method, parameters, cts.Token).ConfigureAwait(false);
            return doc is not null && !doc.RootElement.TryGetProperty("error", out _);
        }
        catch
        {
            return false;
        }
    }

    private async Task<JsonDocument?> CallAsync(string method, object[] parameters, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _requestId).ToString(CultureInfo.InvariantCulture);
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method,
            @params = parameters
        });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await LoopbackClient.PostAsync(_endpoint, content, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private static string? GetString(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long GetLong(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return 0;
        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var num))
        {
            return num;
        }
        return 0;
    }
}
