using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PixeldrainDownloader.Core.Models;

namespace PixeldrainDownloader.Core.Services;

public sealed class BypassProxyService
{
    public static BypassProxyService Shared { get; } = new();

    public static readonly Uri ProxyJsonUrl = new("https://pixeldrain-bypass.cybar.to/api/proxy.json");
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
    private static readonly Regex SchemeRegex = new(@"^https?://", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _httpClient;
    private readonly string _cacheFilePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public BypassProxyService(HttpClient? httpClient = null, string? cacheFilePath = null)
    {
        _httpClient = httpClient ?? CreateDefaultHttpClient();
        _cacheFilePath = cacheFilePath ?? Path.Combine(AppSettings.AppDataDirectory, "proxy_cache.json");
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PixeldrainDownloader/1.0");
        return client;
    }

    public IReadOnlyList<Uri> GetCachedProxies()
    {
        var cache = ReadCache();
        return cache.Proxies;
    }

    public async Task<IReadOnlyList<Uri>> LoadProxiesAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var cache = ReadCache();

            if (!forceRefresh && cache.Proxies.Count > 0 && (now - cache.Timestamp) < CacheTtl)
            {
                return cache.Proxies;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, ProxyJsonUrl);
                request.Headers.UserAgent.ParseAdd("PixeldrainDownloader/1.0");

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return cache.Proxies;
                }

                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                var parsed = ParseProxyJson(bytes);
                if (parsed.Count > 0)
                {
                    WriteCache(parsed, now);
                    return parsed;
                }

                return cache.Proxies;
            }
            catch
            {
                return cache.Proxies;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public static IReadOnlyList<Uri> ParseProxyJson(string json)
        => ParseProxyJson(Encoding.UTF8.GetBytes(json));

    public static IReadOnlyList<Uri> ParseProxyJson(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray());
            var root = doc.RootElement;
            var rawEntries = new List<string>();

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("proxies", out var proxiesProp) && proxiesProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in proxiesProp.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String && el.GetString() is { } s)
                        {
                            rawEntries.Add(s);
                        }
                    }
                }
                else if (root.TryGetProperty("proxy", out var singleProp) && singleProp.ValueKind == JsonValueKind.String && singleProp.GetString() is { } single)
                {
                    rawEntries.Add(single);
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in root.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String && el.GetString() is { } s)
                    {
                        rawEntries.Add(s);
                    }
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<Uri>();
            foreach (var entry in rawEntries)
            {
                var normalized = NormalizeProxyEntry(entry);
                if (normalized is not null && seen.Add(normalized.AbsoluteUri))
                {
                    result.Add(normalized);
                }
            }

            return result;
        }
        catch
        {
            return [];
        }
    }

    public static Uri? NormalizeProxyEntry(string? entry)
    {
        var trimmed = entry?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed)) return null;

        var withScheme = SchemeRegex.IsMatch(trimmed) ? trimmed : $"https://{trimmed}";
        var withSlash = withScheme.EndsWith('/') ? withScheme : $"{withScheme}/";

        return Uri.TryCreate(withSlash, UriKind.Absolute, out var uri) ? uri : null;
    }

    public static Uri? BuildProxyUrl(Uri proxyBase, DownloadTargetKind target)
    {
        var baseString = proxyBase.AbsoluteUri.EndsWith('/')
            ? proxyBase.AbsoluteUri
            : proxyBase.AbsoluteUri + "/";

        var urlString = target switch
        {
            DownloadTargetKind.File f => $"{baseString}{f.Id}",
            DownloadTargetKind.DirectorySingle ds => $"{baseString}ds/{ds.DirId}",
            DownloadTargetKind.DirectoryFile df => $"{baseString}d/{df.DirId}/{EncodePathPreservingSlashes(df.RelativePath)}",
            DownloadTargetKind.ListZip lz => $"{baseString}zip/{lz.ListId}",
            DownloadTargetKind.DirectoryZip dz => $"{baseString}dzip/{dz.DirId}",
            _ => null
        };

        return urlString is not null && Uri.TryCreate(urlString, UriKind.Absolute, out var result) ? result : null;
    }

    /// <summary>
    /// Encodes each path segment like JS encodeURIComponent(name).replace(/%2F/g, '/').
    /// </summary>
    public static string EncodePathPreservingSlashes(string path)
    {
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            segments[i] = EncodeUriComponent(segments[i]);
        }
        return string.Join("/", segments);
    }

    private static string EncodeUriComponent(string value)
    {
        var sb = new StringBuilder(value.Length);
        var utf8 = Encoding.UTF8.GetBytes(value);
        foreach (var b in utf8)
        {
            if (IsUriComponentUnreserved(b))
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%');
                sb.Append(b.ToString("X2"));
            }
        }
        return sb.ToString();
    }

    private static bool IsUriComponentUnreserved(byte b) =>
        (b >= 'A' && b <= 'Z')
        || (b >= 'a' && b <= 'z')
        || (b >= '0' && b <= '9')
        || b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'!' or (byte)'~' or (byte)'*' or (byte)'\'' or (byte)'(' or (byte)')';

    public static IReadOnlyList<DownloadCandidate> GetCandidateUrls(
        DownloadTargetKind target,
        IReadOnlyList<Uri> proxies,
        bool includeBypassProxies,
        int maxCdnMirrors,
        Random? random = null,
        bool randomizeCdnOrder = false)
    {
        var candidates = new List<DownloadCandidate>();
        var rng = random ?? Random.Shared;

        if (includeBypassProxies && proxies.Count > 0)
        {
            var shuffled = proxies.ToArray();
            rng.Shuffle(shuffled);

            foreach (var proxy in shuffled)
            {
                var url = BuildProxyUrl(proxy, target);
                if (url is not null)
                {
                    var host = string.IsNullOrEmpty(proxy.Host) ? "bypass" : proxy.Host;
                    candidates.Add(new DownloadCandidate(url, host, IsBypassProxy: true));
                }
            }
        }

        if (target is DownloadTargetKind.File fileTarget)
        {
            var count = Math.Max(1, maxCdnMirrors);
            var indices = Enumerable.Range(1, count).ToArray();
            if (randomizeCdnOrder)
            {
                rng.Shuffle(indices);
            }

            foreach (var index in indices)
            {
                var url = new Uri($"https://cdn{index:D2}.pixeldrain.eu.cc/api/file/{fileTarget.Id}");
                candidates.Add(new DownloadCandidate(url, $"cdn{index:D2}", IsBypassProxy: false));
            }
        }

        return candidates;
    }

    public static string GetAdaptiveMinSplitSize(long? totalBytes) => totalBytes switch
    {
        >= 500L * 1024 * 1024 => "8M",
        >= 50L * 1024 * 1024 => "4M",
        _ => "1M"
    };

    private (List<Uri> Proxies, DateTimeOffset Timestamp) ReadCache()
    {
        try
        {
            if (!File.Exists(_cacheFilePath))
            {
                return ([], DateTimeOffset.MinValue);
            }

            var json = File.ReadAllText(_cacheFilePath);
            var dto = JsonSerializer.Deserialize<ProxyCacheDto>(json);
            if (dto is null)
            {
                return ([], DateTimeOffset.MinValue);
            }

            var uris = new List<Uri>();
            if (dto.Proxies is not null)
            {
                foreach (var p in dto.Proxies)
                {
                    if (Uri.TryCreate(p, UriKind.Absolute, out var uri))
                    {
                        uris.Add(uri);
                    }
                }
            }

            return (uris, DateTimeOffset.FromUnixTimeSeconds(dto.TimestampUnix));
        }
        catch
        {
            return ([], DateTimeOffset.MinValue);
        }
    }

    private void WriteCache(IReadOnlyList<Uri> proxies, DateTimeOffset timestamp)
    {
        try
        {
            var dir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var dto = new ProxyCacheDto
            {
                Proxies = proxies.Select(p => p.AbsoluteUri).ToList(),
                TimestampUnix = timestamp.ToUnixTimeSeconds()
            };

            var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_cacheFilePath, json);
        }
        catch
        {
            // Ignore cache write errors.
        }
    }

    private sealed class ProxyCacheDto
    {
        public List<string>? Proxies { get; set; }
        public long TimestampUnix { get; set; }
    }
}
