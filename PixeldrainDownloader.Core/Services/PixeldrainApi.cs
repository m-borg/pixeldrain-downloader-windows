using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using PixeldrainDownloader.Core.Models;

namespace PixeldrainDownloader.Core.Services;

public static class PixeldrainApi
{
    private static readonly HttpClient HttpClient = CreateHttpClient();

    private static readonly Regex AnchorRegex = new(
        @"<a[^>]*class=""[^""]*\bfile\b[^""]*""[^>]*>([\s\S]*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FileIdRegex = new(
        @"/api/file/([a-zA-Z0-9_-]+)/",
        RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled);

    private static readonly Regex ContentDispStarRegex = new(
        @"filename\*\s*=\s*(?:UTF-8''|utf-8'')([^;\r\n]+)",
        RegexOptions.Compiled);

    private static readonly Regex ContentDispBasicRegex = new(
        @"filename\s*=\s*""?([^"";\r\n]+)""?",
        RegexOptions.Compiled);

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
    }

    public static async Task<ResolvedPixeldrainPackage?> ResolveAsync(PixeldrainLink link, CancellationToken cancellationToken = default)
    {
        switch (link.Kind)
        {
            case PixeldrainLinkKind.File f:
            {
                var info = await FetchFileInfoAsync(f.Id, link.OriginHost, cancellationToken).ConfigureAwait(false);
                if (info is not null)
                {
                    var cleanName = SanitizeFilename(info.Name);
                    var entry = new ResolvedPixeldrainEntry(
                        new DownloadTargetKind.File(f.Id),
                        cleanName,
                        info.Size > 0 ? info.Size : null,
                        Subfolder: null);
                    return new ResolvedPixeldrainPackage(cleanName, [entry], ZipEntry: null);
                }

                var headerMeta = await ProbeFilenameFromHeadersAsync(f.Id, cancellationToken).ConfigureAwait(false);
                if (headerMeta is not null)
                {
                    var cleanName = SanitizeFilename(headerMeta.Value.Filename);
                    var entry = new ResolvedPixeldrainEntry(
                        new DownloadTargetKind.File(f.Id),
                        cleanName,
                        headerMeta.Value.Size,
                        Subfolder: null);
                    return new ResolvedPixeldrainPackage(cleanName, [entry], ZipEntry: null);
                }

                return null;
            }

            case PixeldrainLinkKind.List l:
                return await ResolveListAsync(l.Id, link.OriginHost, cancellationToken).ConfigureAwait(false);

            case PixeldrainLinkKind.Directory d:
                return await ResolveDirectoryAsync(d.Id, link.OriginHost, cancellationToken).ConfigureAwait(false);

            default:
                return null;
        }
    }

    public static async Task<PixeldrainFileInfo?> FetchFileInfoAsync(
        string fileId,
        string preferredHost = "pixeldrain.com",
        CancellationToken cancellationToken = default)
    {
        var hosts = OrderedHosts(preferredHost, includeCdn: true);
        return await RaceHedgedAsync(hosts, async (host, ct) =>
        {
            var url = $"https://{host}/api/file/{fileId}/info";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("PixeldrainDownloader/1.0");

            using var response = await HttpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var info = JsonSerializer.Deserialize<PixeldrainFileInfo>(bytes);
            return info is not null && info.Success != false && !string.IsNullOrEmpty(info.Name)
                ? info
                : null;
        }, hedgeDelayMs: 900, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<(string Filename, long? Size)?> ProbeFilenameFromHeadersAsync(
        string fileId,
        CancellationToken cancellationToken = default)
    {
        var proxies = await BypassProxyService.Shared.LoadProxiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var probeUrls = new List<Uri>();

        foreach (var proxy in proxies.Take(3))
        {
            var built = BypassProxyService.BuildProxyUrl(proxy, new DownloadTargetKind.File(fileId));
            if (built is not null)
            {
                probeUrls.Add(built);
            }
        }

        probeUrls.Add(new Uri($"https://cdn01.pixeldrain.eu.cc/api/file/{fileId}"));

        var result = await RaceHedgedAsync(probeUrls, async (url, ct) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            request.Headers.UserAgent.ParseAdd("PixeldrainDownloader/1.0");

            using var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is < 200 or >= 400) return null;

            string? disposition = null;
            if (response.Content.Headers.TryGetValues("Content-Disposition", out var contentValues))
            {
                disposition = contentValues.FirstOrDefault();
            }
            else if (response.Headers.TryGetValues("Content-Disposition", out var headerValues))
            {
                disposition = headerValues.FirstOrDefault();
            }

            if (string.IsNullOrEmpty(disposition)) return null;

            var filename = ParseContentDispositionFilename(disposition);
            if (string.IsNullOrEmpty(filename)) return null;

            var len = response.Content.Headers.ContentLength;
            return new HeaderProbeResult(filename, len is > 0 ? len : null);
        }, hedgeDelayMs: 0, cancellationToken).ConfigureAwait(false);

        return result is null ? null : (result.Filename, result.Size);
    }

    public sealed record MirrorProbeResult(
        DownloadCandidate Candidate,
        long? ContentLength,
        bool SupportsRanges,
        double LatencyMs);

    /// <summary>
    /// Concurrently HEAD-probes a set of candidate mirrors to filter out dead/429/HTML-error endpoints
    /// and rank healthy range-capable mirrors by lowest response latency.
    /// </summary>
    public static async Task<IReadOnlyList<MirrorProbeResult>> ProbeHealthyMirrorsAsync(
        IReadOnlyList<DownloadCandidate> candidates,
        long? expectedSize,
        int maxHealthy = 6,
        int timeoutMs = 2500,
        CancellationToken cancellationToken = default)
    {
        if (candidates.Count == 0) return [];

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probeCts.CancelAfter(timeoutMs);

        var tasks = candidates.Select(async candidate =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, candidate.Url);
                request.Headers.UserAgent.ParseAdd("PixeldrainDownloader/1.0");

                using var response = await HttpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    probeCts.Token).ConfigureAwait(false);

                sw.Stop();

                if (!response.IsSuccessStatusCode) return null;

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (!string.IsNullOrEmpty(mediaType)
                    && mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var len = response.Content.Headers.ContentLength;
                if (expectedSize is > 0 && len is > 0 && len.Value != expectedSize.Value)
                {
                    return null;
                }

                var supportsRanges = response.Headers.AcceptRanges.Any(v =>
                    v.Equals("bytes", StringComparison.OrdinalIgnoreCase));

                return new MirrorProbeResult(candidate, len is > 0 ? len : null, supportsRanges, sw.Elapsed.TotalMilliseconds);
            }
            catch
            {
                return null;
            }
        }).ToList();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var valid = results.Where(r => r is not null).Select(r => r!).ToList();

        if (expectedSize is null && valid.Count > 1)
        {
            var dominantLength = valid
                .Where(v => v.ContentLength is > 0)
                .GroupBy(v => v.ContentLength!.Value)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Key)
                .FirstOrDefault()?.Key;

            if (dominantLength.HasValue)
            {
                valid = valid
                    .Where(v => v.ContentLength is null || v.ContentLength == dominantLength.Value)
                    .ToList();
            }
        }

        return valid
            .OrderByDescending(v => v.SupportsRanges)
            .ThenBy(v => v.LatencyMs)
            .Take(maxHealthy)
            .ToList();
    }

    public static async Task<ResolvedPixeldrainPackage?> ResolveListAsync(
        string listId,
        string preferredHost = "pixeldrain.com",
        CancellationToken cancellationToken = default)
    {
        var hosts = OrderedHosts(preferredHost, includeCdn: false);

        var apiPkg = await RaceHedgedAsync(hosts, async (host, ct) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/api/list/{listId}");
            request.Headers.UserAgent.ParseAdd("PixeldrainDownloader/1.0");

            using var response = await HttpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return ParseListJson(bytes, listId);
        }, hedgeDelayMs: 900, cancellationToken).ConfigureAwait(false);

        if (apiPkg is not null) return apiPkg;

        var htmlPkg = await RaceHedgedAsync(hosts, async (host, ct) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/l/{listId}");
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0");

            using var response = await HttpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseListHtml(html, listId);
        }, hedgeDelayMs: 900, cancellationToken).ConfigureAwait(false);

        if (htmlPkg is not null) return htmlPkg;

        var zipOnly = new ResolvedPixeldrainEntry(
            new DownloadTargetKind.ListZip(listId),
            $"{listId}.zip",
            Size: null,
            Subfolder: null);
        return new ResolvedPixeldrainPackage(listId, [], zipOnly);
    }

    public static async Task<ResolvedPixeldrainPackage?> ResolveDirectoryAsync(
        string dirId,
        string preferredHost = "pixeldrain.com",
        CancellationToken cancellationToken = default)
    {
        var hosts = OrderedHosts(preferredHost, includeCdn: false);
        var pkg = await RaceHedgedAsync(hosts, async (host, ct) =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/d/{dirId}");
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0");

            using var response = await HttpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseDirectoryHtml(html, dirId);
        }, hedgeDelayMs: 900, cancellationToken).ConfigureAwait(false);

        if (pkg is not null) return pkg;

        var fallbackZip = new ResolvedPixeldrainEntry(
            new DownloadTargetKind.DirectoryZip(dirId),
            $"{dirId}.zip",
            Size: null,
            Subfolder: null);
        return new ResolvedPixeldrainPackage(dirId, [], fallbackZip);
    }

    private sealed record HeaderProbeResult(string Filename, long? Size);

    /// <summary>
    /// Starts the first target immediately; if it does not return a non-null result within hedgeDelayMs,
    /// launches all remaining targets concurrently and returns the first non-null result, cancelling losers.
    /// </summary>
    public static async Task<TResult?> RaceHedgedAsync<TTarget, TResult>(
        IReadOnlyList<TTarget> targets,
        Func<TTarget, CancellationToken, Task<TResult?>> attempt,
        int hedgeDelayMs,
        CancellationToken cancellationToken) where TResult : class
    {
        if (targets.Count == 0) return null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var ct = linkedCts.Token;

        async Task<TResult?> SafeAttempt(TTarget target)
        {
            try
            {
                return await attempt(target, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        var inFlight = new List<Task<TResult?>>(targets.Count);
        var firstTask = SafeAttempt(targets[0]);
        inFlight.Add(firstTask);

        if (targets.Count > 1 && hedgeDelayMs > 0)
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = Task.Delay(hedgeDelayMs, delayCts.Token);
            var completed = await Task.WhenAny(firstTask, delayTask).ConfigureAwait(false);
            delayCts.Cancel();
            if (completed == firstTask)
            {
                var firstResult = await firstTask.ConfigureAwait(false);
                if (firstResult is not null)
                {
                    linkedCts.Cancel();
                    return firstResult;
                }
            }
        }

        for (var i = 1; i < targets.Count; i++)
        {
            inFlight.Add(SafeAttempt(targets[i]));
        }

        while (inFlight.Count > 0)
        {
            var finished = await Task.WhenAny(inFlight).ConfigureAwait(false);
            inFlight.Remove(finished);

            var result = await finished.ConfigureAwait(false);
            if (result is not null)
            {
                linkedCts.Cancel();
                return result;
            }
        }

        return null;
    }

    // Pure Parsers (unit-tested)

    private sealed class ListApiResponse
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("success")]
        public bool? Success { get; set; }

        [JsonPropertyName("files")]
        public List<ListFile>? Files { get; set; }

        public sealed class ListFile
        {
            [JsonPropertyName("id")]
            public string Id { get; set; } = string.Empty;

            [JsonPropertyName("name")]
            public string Name { get; set; } = string.Empty;

            [JsonPropertyName("size")]
            public long? Size { get; set; }
        }
    }

    public static ResolvedPixeldrainPackage? ParseListJson(string json, string listId)
        => ParseListJson(Encoding.UTF8.GetBytes(json), listId);

    public static ResolvedPixeldrainPackage? ParseListJson(ReadOnlySpan<byte> utf8Json, string listId)
    {
        try
        {
            var decoded = JsonSerializer.Deserialize<ListApiResponse>(utf8Json);
            if (decoded is null || decoded.Success == false || decoded.Files is null || decoded.Files.Count == 0)
            {
                return null;
            }

            var rawTitle = !string.IsNullOrEmpty(decoded.Title) ? decoded.Title : listId;
            var title = SanitizeFilename(rawTitle);

            var entries = decoded.Files.Select(file => new ResolvedPixeldrainEntry(
                new DownloadTargetKind.File(file.Id),
                SanitizeFilename(file.Name),
                file.Size,
                decoded.Files.Count > 1 ? title : null
            )).ToList();

            var zipEntry = new ResolvedPixeldrainEntry(
                new DownloadTargetKind.ListZip(listId),
                $"{title}.zip",
                Size: null,
                Subfolder: null);

            return new ResolvedPixeldrainPackage(title, entries, zipEntry);
        }
        catch
        {
            return null;
        }
    }

    public static ResolvedPixeldrainPackage? ParseListHtml(string html, string listId)
    {
        var matches = AnchorRegex.Matches(html);
        var entries = new List<ResolvedPixeldrainEntry>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match match in matches)
        {
            var inner = match.Groups[1].Value;
            var idMatch = FileIdRegex.Match(inner);
            if (!idMatch.Success) continue;

            var fileId = idMatch.Groups[1].Value;
            if (!seenIds.Add(fileId)) continue;

            var strippedName = WebUtility.HtmlDecode(HtmlTagRegex.Replace(inner, " ")).Trim();
            var name = string.IsNullOrEmpty(strippedName) ? fileId : SanitizeFilename(strippedName);

            entries.Add(new ResolvedPixeldrainEntry(
                new DownloadTargetKind.File(fileId),
                name,
                Size: null,
                Subfolder: listId));
        }

        if (entries.Count == 0) return null;

        var zipEntry = new ResolvedPixeldrainEntry(
            new DownloadTargetKind.ListZip(listId),
            $"{listId}.zip",
            Size: null,
            Subfolder: null);

        return new ResolvedPixeldrainPackage(listId, entries, zipEntry);
    }

    private sealed class InitialNode
    {
        [JsonPropertyName("path")]
        public List<NodeItem>? Path { get; set; }

        [JsonPropertyName("children")]
        public List<NodeItem>? Children { get; set; }

        public sealed class NodeItem
        {
            [JsonPropertyName("id")]
            public string? Id { get; set; }

            [JsonPropertyName("name")]
            public string? Name { get; set; }

            [JsonPropertyName("type")]
            public string? Type { get; set; }

            [JsonPropertyName("size")]
            public long? Size { get; set; }
        }
    }

    public static ResolvedPixeldrainPackage? ParseDirectoryHtml(string html, string fallbackDirId)
    {
        var jsonString = ExtractWindowInitialNodeJson(html);
        if (string.IsNullOrEmpty(jsonString)) return null;

        InitialNode? node;
        try
        {
            node = JsonSerializer.Deserialize<InitialNode>(jsonString);
        }
        catch
        {
            return null;
        }

        if (node is null) return null;

        var firstPath = node.Path?.FirstOrDefault();
        var lastPath = node.Path?.LastOrDefault();

        var resolvedDirId = !string.IsNullOrEmpty(firstPath?.Id) ? firstPath.Id : fallbackDirId;
        var rawTitle = lastPath?.Name ?? firstPath?.Name ?? resolvedDirId;
        var title = SanitizeFilename(rawTitle);

        var children = node.Children ?? [];

        // Single-file directory root
        if (firstPath is not null && firstPath.Type == "file" && children.Count == 0)
        {
            var fileName = SanitizeFilename(firstPath.Name ?? title);
            var single = new ResolvedPixeldrainEntry(
                new DownloadTargetKind.DirectorySingle(resolvedDirId),
                fileName,
                firstPath.Size,
                Subfolder: null);
            return new ResolvedPixeldrainPackage(fileName, [single], ZipEntry: null);
        }

        var validFiles = children
            .Where(item => item.Type == "file" && !ShouldIgnoreDirectoryFile(item.Name))
            .ToList();

        if (validFiles.Count == 1)
        {
            var only = validFiles[0];
            var fileName = SanitizeFilename(only.Name ?? title);
            var single = new ResolvedPixeldrainEntry(
                new DownloadTargetKind.DirectorySingle(resolvedDirId),
                fileName,
                only.Size,
                Subfolder: null);
            return new ResolvedPixeldrainPackage(fileName, [single], ZipEntry: null);
        }

        if (validFiles.Count == 0) return null;

        var entries = new List<ResolvedPixeldrainEntry>();
        foreach (var child in validFiles)
        {
            if (string.IsNullOrEmpty(child.Name)) continue;
            var leafSegment = child.Name.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? child.Name;
            var leafName = SanitizeFilename(leafSegment);
            entries.Add(new ResolvedPixeldrainEntry(
                new DownloadTargetKind.DirectoryFile(resolvedDirId, child.Name),
                leafName,
                child.Size,
                Subfolder: title));
        }

        var zipEntry = new ResolvedPixeldrainEntry(
            new DownloadTargetKind.DirectoryZip(resolvedDirId),
            $"{title}.zip",
            Size: null,
            Subfolder: null);

        return new ResolvedPixeldrainPackage(title, entries, zipEntry);
    }

    public static string? ExtractWindowInitialNodeJson(string html)
    {
        var markerIdx = html.IndexOf("window.initial_node", StringComparison.Ordinal);
        if (markerIdx < 0) return null;

        var braceStart = html.IndexOf('{', markerIdx + "window.initial_node".Length);
        if (braceStart < 0) return null;

        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var i = braceStart; i < html.Length; i++)
        {
            var ch = html[i];
            if (escaped)
            {
                escaped = false;
            }
            else if (ch == '\\' && inString)
            {
                escaped = true;
            }
            else if (ch == '"')
            {
                inString = !inString;
            }
            else if (!inString)
            {
                if (ch == '{')
                {
                    depth++;
                }
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return html[braceStart..(i + 1)];
                    }
                }
            }
        }

        return null;
    }

    public static bool ShouldIgnoreDirectoryFile(string? filename)
    {
        if (string.IsNullOrEmpty(filename)) return false;
        return string.Equals(filename, ".search_index.gz", StringComparison.Ordinal)
            || filename.EndsWith(".search_index.gz", StringComparison.Ordinal);
    }

    public static string? ParseContentDispositionFilename(string header)
    {
        var starMatch = ContentDispStarRegex.Match(header);
        if (starMatch.Success)
        {
            var raw = starMatch.Groups[1].Value.Trim('"', '\'', ' ');
            try
            {
                return Uri.UnescapeDataString(raw);
            }
            catch
            {
                return raw;
            }
        }

        var basicMatch = ContentDispBasicRegex.Match(header);
        if (basicMatch.Success)
        {
            return basicMatch.Groups[1].Value.Trim();
        }

        return null;
    }

    public static string SanitizeFilename(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "pixeldrain_download";
        }

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch == '/' || ch == '\\' || ch == '*' || ch == '?' || ch == '"' || ch == '<' || ch == '>' || ch == '|')
            {
                sb.Append('_');
            }
            else if (ch == ':')
            {
                sb.Append('-');
            }
            else if (!char.IsControl(ch))
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim();
        cleaned = cleaned.TrimStart('.');
        cleaned = cleaned.TrimEnd('.', ' ');

        if (string.IsNullOrEmpty(cleaned))
        {
            return "pixeldrain_download";
        }

        var stem = Path.GetFileNameWithoutExtension(cleaned);
        if (WindowsReservedNames.Contains(stem))
        {
            cleaned = "_" + cleaned;
        }

        return cleaned;
    }

    private static IReadOnlyList<string> OrderedHosts(string preferred, bool includeCdn)
    {
        var list = new List<string> { preferred };
        list.AddRange(PixeldrainLink.SupportedHosts);
        if (includeCdn)
        {
            list.Add("cdn01.pixeldrain.eu.cc");
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return list.Where(h => !string.IsNullOrWhiteSpace(h) && seen.Add(h)).ToList();
    }
}
