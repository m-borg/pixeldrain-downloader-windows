using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PixeldrainDownloader.Core.Models;

public enum PixeldrainLinkError
{
    None,
    Empty,
    InvalidUrl
}

public static class PixeldrainLinkErrorExtensions
{
    public static string GetDescription(this PixeldrainLinkError error) => error switch
    {
        PixeldrainLinkError.Empty => "Paste a Pixeldrain link to begin.",
        PixeldrainLinkError.InvalidUrl => "Couldn't find a Pixeldrain link. Supported: /u/ID, /api/file/ID, /l/ID, or /d/ID.",
        _ => string.Empty
    };
}

public abstract record PixeldrainLinkKind(string Id)
{
    public abstract string TypeLabel { get; }

    public sealed record File(string Id) : PixeldrainLinkKind(Id)
    {
        public override string TypeLabel => "File";
    }

    public sealed record List(string Id) : PixeldrainLinkKind(Id)
    {
        public override string TypeLabel => "Album / List";
    }

    public sealed record Directory(string Id) : PixeldrainLinkKind(Id)
    {
        public override string TypeLabel => "Directory";
    }
}

public sealed record PixeldrainLink(
    PixeldrainLinkKind Kind,
    string OriginHost,
    string OriginalUrl)
{
    public string FileId => Kind.Id;

    public static readonly IReadOnlyList<string> SupportedHosts =
    [
        "pixeldrain.com",
        "pixeldrain.net",
        "pixeldrain.dev",
        "pixeldra.in"
    ];

    private static readonly Regex FileRegex = new(@"/(?:api/file|u)/([a-zA-Z0-9_-]+)", RegexOptions.Compiled);
    private static readonly Regex ListRegex = new(@"/l/([a-zA-Z0-9_-]+)", RegexOptions.Compiled);
    private static readonly Regex DirectoryRegex = new(@"/d/([a-zA-Z0-9_-]+)", RegexOptions.Compiled);

    /// <summary>
    /// Parses normal Pixeldrain links across pixeldrain.com/.net/.dev/pixeldra.in and CDN mirrors:
    /// /u/&lt;id&gt;, /api/file/&lt;id&gt;, /l/&lt;id&gt;, /d/&lt;id&gt;.
    /// </summary>
    public static (PixeldrainLink? Link, PixeldrainLinkError Error) Parse(string? input)
    {
        var trimmed = input?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return (null, PixeldrainLinkError.Empty);
        }

        var normalized = trimmed.Contains("://", StringComparison.Ordinal)
            ? trimmed
            : $"https://{trimmed}";

        var host = "pixeldrain.com";
        if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            host = uri.Host.ToLowerInvariant();
        }

        var originHost = SupportedHosts.Contains(host, StringComparer.OrdinalIgnoreCase)
            ? host
            : "pixeldrain.com";

        var fileMatch = FileRegex.Match(trimmed);
        if (fileMatch.Success)
        {
            return (new PixeldrainLink(new PixeldrainLinkKind.File(fileMatch.Groups[1].Value), originHost, trimmed), PixeldrainLinkError.None);
        }

        var listMatch = ListRegex.Match(trimmed);
        if (listMatch.Success)
        {
            return (new PixeldrainLink(new PixeldrainLinkKind.List(listMatch.Groups[1].Value), originHost, trimmed), PixeldrainLinkError.None);
        }

        var dirMatch = DirectoryRegex.Match(trimmed);
        if (dirMatch.Success)
        {
            return (new PixeldrainLink(new PixeldrainLinkKind.Directory(dirMatch.Groups[1].Value), originHost, trimmed), PixeldrainLinkError.None);
        }

        return (null, PixeldrainLinkError.InvalidUrl);
    }

    /// <summary>
    /// Strict check used for automatic clipboard detection so non-Pixeldrain URLs (e.g. reddit.com/u/...) are ignored.
    /// </summary>
    public static PixeldrainLink? ParseClipboardCandidate(string? input)
    {
        var trimmed = input?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || trimmed.Contains('\n') || trimmed.Contains('\r'))
        {
            return null;
        }

        var normalized = trimmed.Contains("://", StringComparison.Ordinal)
            ? trimmed
            : $"https://{trimmed}";

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        var isPixeldrainHost = SupportedHosts.Contains(host, StringComparer.OrdinalIgnoreCase)
            || host.EndsWith(".pixeldrain.eu.cc", StringComparison.OrdinalIgnoreCase)
            || host.Contains("pixeldrain.", StringComparison.OrdinalIgnoreCase);

        if (!isPixeldrainHost)
        {
            return null;
        }

        var (link, error) = Parse(trimmed);
        return error == PixeldrainLinkError.None ? link : null;
    }

    public Uri GetCdnMirrorUrl(int mirrorIndex, string fileId)
    {
        var clamped = Math.Clamp(mirrorIndex, 1, 48);
        return new Uri($"https://cdn{clamped:D2}.pixeldrain.eu.cc/api/file/{fileId}");
    }
}

public abstract record DownloadTargetKind
{
    public sealed record File(string Id) : DownloadTargetKind;
    public sealed record DirectorySingle(string DirId) : DownloadTargetKind;
    public sealed record DirectoryFile(string DirId, string RelativePath) : DownloadTargetKind;
    public sealed record ListZip(string ListId) : DownloadTargetKind;
    public sealed record DirectoryZip(string DirId) : DownloadTargetKind;
}

public sealed record DownloadCandidate(
    Uri Url,
    string Label,
    bool IsBypassProxy);

public sealed record PixeldrainFileInfo
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; init; }

    [JsonPropertyName("mime_type")]
    public string? MimeType { get; init; }

    [JsonPropertyName("success")]
    public bool? Success { get; init; }
}

public sealed record ResolvedPixeldrainEntry(
    DownloadTargetKind Target,
    string Filename,
    long? Size,
    string? Subfolder)
{
    public Guid Id { get; init; } = Guid.NewGuid();
}

public sealed record ResolvedPixeldrainPackage(
    string Title,
    IReadOnlyList<ResolvedPixeldrainEntry> Entries,
    ResolvedPixeldrainEntry? ZipEntry);
