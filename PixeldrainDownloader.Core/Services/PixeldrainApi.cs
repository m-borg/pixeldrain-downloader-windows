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
        foreach (var host in OrderedHosts(preferredHost, includeCdn: true))
        {
            var url = $"https://{host}/api/file/{fileId}/info";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("PixeldrainDownloader/1.0");

                using var response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;

                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                var info = JsonSerializer.Deserialize<PixeldrainFileInfo>(bytes);
                if (info is not null && info.Success != false && !string.IsNullOrEmpty(info.Name))
                {
                    return info;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                continue;
            }
        }

        return null;
    }

    public static async Task<(string Filename, long? Size)?> ProbeFilenameFromHeadersAsync(
        string fileId,
        CancellationToken cancellationToken = default)
    {
        var proxies = await BypassProxyService.Shared.LoadProxiesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var probeUrls = new List<Uri>();

        foreach (var proxy in proxies.Take(2))
        {
            var built = BypassProxyService.BuildProxyUrl(proxy, new DownloadTargetKind.File(fileId));
            if (built is not null)
            {
                probeUrls.Add(built);
            }
        }

        probeUrls.Add(new Uri($"https://cdn01.pixeldrain.eu.cc/api/file/{fileId}"));

        foreach (var url in probeUrls)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, url);
                request.Headers.UserAgent.ParseAdd("PixeldrainDownloader/1.0");

                using var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status is < 200 or >= 400) continue;

                string? disposition = null;
                if (response.Content.Headers.TryGetValues("Content-Disposition", out var contentValues))
                {
                    disposition = contentValues.FirstOrDefault();
                }
                else if (response.Headers.TryGetValues("Content-Disposition", out var headerValues))
                {
                    disposition = headerValues.FirstOrDefault();
                }

                if (!string.IsNullOrEmpty(disposition))
                {
                    var filename = ParseContentDispositionFilename(disposition);
                    if (!string.IsNullOrEmpty(filename))
                    {
                        var len = response.Content.Headers.ContentLength;
                        return (filename, len is > 0 ? len : null);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                continue;
            }
        }

        return null;
    }

    public static async Task<ResolvedPixeldrainPackage?> ResolveListAsync(
        string listId,
        string preferredHost = "pixeldrain.com",
        CancellationToken cancellationToken = default)
    {
        var hosts = OrderedHosts(preferredHost, includeCdn: false);

        // 1. Try Pixeldrain JSON API (/api/list/{id})
        foreach (var host in hosts)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/api/list/{listId}");
                request.Headers.UserAgent.ParseAdd("PixeldrainDownloader/1.0");

                using var response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;

                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                var pkg = ParseListJson(bytes, listId);
                if (pkg is not null) return pkg;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                continue;
            }
        }

        // 2. Fallback: scrape /l/{id} HTML
        foreach (var host in hosts)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/l/{listId}");
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0");

                using var response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;

                var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var pkg = ParseListHtml(html, listId);
                if (pkg is not null) return pkg;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                continue;
            }
        }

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
        foreach (var host in hosts)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/d/{dirId}");
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0");

                using var response = await HttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;

                var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var pkg = ParseDirectoryHtml(html, dirId);
                if (pkg is not null) return pkg;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                continue;
            }
        }

        var fallbackZip = new ResolvedPixeldrainEntry(
            new DownloadTargetKind.DirectoryZip(dirId),
            $"{dirId}.zip",
            Size: null,
            Subfolder: null);
        return new ResolvedPixeldrainPackage(dirId, [], fallbackZip);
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
