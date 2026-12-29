using PixeldrainDownloader.Core.Models;
using PixeldrainDownloader.Core.Services;
using Xunit;

namespace PixeldrainDownloader.Tests;

public sealed class ParserTests
{
    [Fact]
    public void ParsesStandardViewAndMirrorLinks()
    {
        var (link, err) = PixeldrainLink.Parse("https://pixeldrain.com/u/AbC123_xy");
        Assert.Equal(PixeldrainLinkError.None, err);
        Assert.NotNull(link);
        Assert.Equal(new PixeldrainLinkKind.File("AbC123_xy"), link.Kind);
        Assert.Equal("pixeldrain.com", link.OriginHost);
        Assert.Equal(
            "https://cdn07.pixeldrain.eu.cc/api/file/AbC123_xy",
            link.GetCdnMirrorUrl(7, "AbC123_xy").AbsoluteUri);

        var (netLink, netErr) = PixeldrainLink.Parse("https://pixeldra.in/u/short99");
        Assert.Equal(PixeldrainLinkError.None, netErr);
        Assert.NotNull(netLink);
        Assert.Equal(new PixeldrainLinkKind.File("short99"), netLink.Kind);
        Assert.Equal("pixeldra.in", netLink.OriginHost);
    }

    [Fact]
    public void ParsesListAndDirectoryLinks()
    {
        var (listLink, listErr) = PixeldrainLink.Parse("https://pixeldrain.net/l/album123");
        Assert.Equal(PixeldrainLinkError.None, listErr);
        Assert.NotNull(listLink);
        Assert.Equal(new PixeldrainLinkKind.List("album123"), listLink.Kind);
        Assert.Equal("pixeldrain.net", listLink.OriginHost);

        var (dirLink, dirErr) = PixeldrainLink.Parse("https://pixeldrain.dev/d/Dir_987");
        Assert.Equal(PixeldrainLinkError.None, dirErr);
        Assert.NotNull(dirLink);
        Assert.Equal(new PixeldrainLinkKind.Directory("Dir_987"), dirLink.Kind);
        Assert.Equal("pixeldrain.dev", dirLink.OriginHost);
    }

    [Fact]
    public void ParsesApiFileLinkWithQuery()
    {
        var (link, err) = PixeldrainLink.Parse("  https://cdn12.pixeldrain.eu.cc/api/file/xyz-789?download  ");
        Assert.Equal(PixeldrainLinkError.None, err);
        Assert.NotNull(link);
        Assert.Equal(new PixeldrainLinkKind.File("xyz-789"), link.Kind);
        Assert.Equal(
            "https://cdn48.pixeldrain.eu.cc/api/file/xyz-789",
            link.GetCdnMirrorUrl(48, "xyz-789").AbsoluteUri);
    }

    [Fact]
    public void RejectsInvalidAndEmptyLinks()
    {
        var (invalidLink, invalidErr) = PixeldrainLink.Parse("https://example.com/file.zip");
        Assert.Null(invalidLink);
        Assert.Equal(PixeldrainLinkError.InvalidUrl, invalidErr);

        var (emptyLink, emptyErr) = PixeldrainLink.Parse("   ");
        Assert.Null(emptyLink);
        Assert.Equal(PixeldrainLinkError.Empty, emptyErr);
    }

    [Fact]
    public void ClipboardCandidateDetection()
    {
        Assert.Equal("FGGjAT2C", PixeldrainLink.ParseClipboardCandidate("  https://pixeldrain.com/u/FGGjAT2C  ")?.FileId);
        Assert.Equal("short99", PixeldrainLink.ParseClipboardCandidate("https://pixeldra.in/u/short99")?.FileId);
        Assert.Equal("abc123", PixeldrainLink.ParseClipboardCandidate("https://cdn03.pixeldrain.eu.cc/api/file/abc123")?.FileId);

        Assert.Null(PixeldrainLink.ParseClipboardCandidate("https://reddit.com/u/someone"));
        Assert.Null(PixeldrainLink.ParseClipboardCandidate("https://github.com/org/repo"));
        Assert.Null(PixeldrainLink.ParseClipboardCandidate("just some text"));
    }

    [Fact]
    public void ParsesProxyJsonFormats()
    {
        var objList = BypassProxyService.ParseProxyJson("""{"proxies":["pd.cybar.to","https://mirror2.example.org/"]}""");
        Assert.Equal(
            ["https://pd.cybar.to/", "https://mirror2.example.org/"],
            objList.Select(u => u.AbsoluteUri));

        var singleList = BypassProxyService.ParseProxyJson("""{"proxy":"http://proxy.local:8080"}""");
        Assert.Equal(["http://proxy.local:8080/"], singleList.Select(u => u.AbsoluteUri));

        var arrList = BypassProxyService.ParseProxyJson("""["p1.example.com","p2.example.com/"]""");
        Assert.Equal(
            ["https://p1.example.com/", "https://p2.example.com/"],
            arrList.Select(u => u.AbsoluteUri));
    }

    [Fact]
    public void BuildsBypassUrlsAndCdnFallbacks()
    {
        var proxy = new Uri("https://pd.cybar.to/");

        Assert.Equal(
            "https://pd.cybar.to/abc123",
            BypassProxyService.BuildProxyUrl(proxy, new DownloadTargetKind.File("abc123"))?.AbsoluteUri);
        Assert.Equal(
            "https://pd.cybar.to/ds/d1",
            BypassProxyService.BuildProxyUrl(proxy, new DownloadTargetKind.DirectorySingle("d1"))?.AbsoluteUri);
        Assert.Equal(
            "https://pd.cybar.to/d/d1/Season%201/Episode%2001.mkv",
            BypassProxyService.BuildProxyUrl(proxy, new DownloadTargetKind.DirectoryFile("d1", "Season 1/Episode 01.mkv"))?.AbsoluteUri);
        Assert.Equal(
            "https://pd.cybar.to/zip/l1",
            BypassProxyService.BuildProxyUrl(proxy, new DownloadTargetKind.ListZip("l1"))?.AbsoluteUri);
        Assert.Equal(
            "https://pd.cybar.to/dzip/d1",
            BypassProxyService.BuildProxyUrl(proxy, new DownloadTargetKind.DirectoryZip("d1"))?.AbsoluteUri);

        var candidates = BypassProxyService.GetCandidateUrls(
            new DownloadTargetKind.File("abc123"),
            [proxy],
            includeBypassProxies: true,
            maxCdnMirrors: 3);

        Assert.Equal(4, candidates.Count);
        Assert.True(candidates[0].IsBypassProxy);
        Assert.Equal("https://pd.cybar.to/abc123", candidates[0].Url.AbsoluteUri);
        Assert.False(candidates[1].IsBypassProxy);
        Assert.Equal("cdn01", candidates[1].Label);
        Assert.Equal("cdn03", candidates[3].Label);
    }

    [Fact]
    public void ParsesDirectoryHtmlSingleFileIgnoringSearchIndex()
    {
        const string html = """
            <html><body><script>
            window.initial_node = {"path":[{"id":"dirXYZ","name":"Game Pack","type":"dir"}],"children":[{"id":"f1","name":".search_index.gz","type":"file","size":123},{"id":"f2","name":"Awesome.Game.v1.0.zip","type":"file","size":4096}]};
            </script></body></html>
            """;

        var pkg = PixeldrainApi.ParseDirectoryHtml(html, "dirXYZ");
        Assert.NotNull(pkg);
        Assert.Single(pkg.Entries);
        Assert.Equal("Awesome.Game.v1.0.zip", pkg.Entries[0].Filename);
        Assert.Equal(4096, pkg.Entries[0].Size);
        Assert.Equal(new DownloadTargetKind.DirectorySingle("dirXYZ"), pkg.Entries[0].Target);
    }

    [Fact]
    public void ParsesDirectoryHtmlMultiFile()
    {
        const string html = """
            <html><body><script>
            window.initial_node = {"path":[{"id":"dirMulti","name":"Movies","type":"dir"}],"children":[{"id":"f1","name":"Part 1.mkv","type":"file","size":1000},{"id":"f2","name":"Part 2.mkv","type":"file","size":2000}]};
            </script></body></html>
            """;

        var pkg = PixeldrainApi.ParseDirectoryHtml(html, "dirMulti");
        Assert.NotNull(pkg);
        Assert.Equal(2, pkg.Entries.Count);
        Assert.Equal(new DownloadTargetKind.DirectoryFile("dirMulti", "Part 1.mkv"), pkg.Entries[0].Target);
        Assert.Equal("Part 1.mkv", pkg.Entries[0].Filename);
        Assert.Equal("Movies", pkg.Entries[0].Subfolder);
        Assert.Equal(new DownloadTargetKind.DirectoryZip("dirMulti"), pkg.ZipEntry?.Target);
        Assert.Equal("Movies.zip", pkg.ZipEntry?.Filename);
    }

    [Fact]
    public void ParsesListJsonAndContentDisposition()
    {
        const string listJson = """
            {"id":"lst1","title":"My Album","success":true,"files":[{"id":"idA","name":"track 1.flac","size":500},{"id":"idB","name":"track 2.flac","size":600}]}
            """;

        var pkg = PixeldrainApi.ParseListJson(listJson, "lst1");
        Assert.NotNull(pkg);
        Assert.Equal("My Album", pkg.Title);
        Assert.Equal(2, pkg.Entries.Count);
        Assert.Equal("track 1.flac", pkg.Entries[0].Filename);
        Assert.Equal(new DownloadTargetKind.File("idA"), pkg.Entries[0].Target);
        Assert.Equal("My Album.zip", pkg.ZipEntry?.Filename);

        Assert.Equal(
            "My Movie (2026).mkv",
            PixeldrainApi.ParseContentDispositionFilename("""attachment; filename*=UTF-8''My%20Movie%20(2026).mkv"""));
        Assert.Equal(
            "archive.tar.gz",
            PixeldrainApi.ParseContentDispositionFilename("""attachment; filename="archive.tar.gz" """));
    }

    [Fact]
    public void Aria2SummaryParserMegabytes()
    {
        const string line = "[#1a2b3c 12.5MiB/100MiB(12%) CN:8 DL:4.5MiB ETA:19s]";
        var sample = Aria2OutputParser.ParseLine(line);
        Assert.NotNull(sample);
        Assert.Equal(4.5, sample.SpeedMBps ?? 0, precision: 2);
        Assert.Equal(8, sample.Connections);
        Assert.Equal("19s", sample.Eta);
        Assert.Equal(12.0, sample.Percent ?? 0, precision: 2);
        Assert.Equal(100L * 1_048_576, sample.TotalBytes);
    }

    [Fact]
    public void Aria2SummaryParserKilobytesAndGigabytes()
    {
        const string line = "[#deadbe 1.5GiB/2.0GiB(75%) CN:4 DL:512KiB ETA:12m]";
        var sample = Aria2OutputParser.ParseLine(line);
        Assert.NotNull(sample);
        Assert.Equal(0.5, sample.SpeedMBps ?? 0, precision: 2);
        Assert.Equal(4, sample.Connections);
        Assert.Equal("12m", sample.Eta);
        Assert.Equal(75.0, sample.Percent ?? 0, precision: 2);
    }

    [Fact]
    public void FilenameSanitizationHandlesMacAndWindowsRules()
    {
        Assert.Equal("hidden_movie-1.mkv", PixeldrainApi.SanitizeFilename("..hidden/movie:1.mkv "));
        Assert.Equal("pixeldrain_download", PixeldrainApi.SanitizeFilename("   "));
        Assert.Equal("bad_chars_here_.zip", PixeldrainApi.SanitizeFilename("""bad*chars<here>.zip"""));
        Assert.Equal("_CON.txt", PixeldrainApi.SanitizeFilename("CON.txt"));
    }

    [Fact]
    public void UniqueFilenameResolutionPreservesResumableAria2ControlFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pd-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var existing = Path.Combine(tempDir, "movie.mkv");
            File.WriteAllText(existing, "partial");

            // Without .aria2 control file -> increments counter
            Assert.Equal("movie (1).mkv", DownloadManager.ResolveUniqueFilenameIfNeeded("movie.mkv", tempDir));

            // With .aria2 control file -> keeps exact name for resume
            File.WriteAllText(existing + ".aria2", "ctrl");
            Assert.Equal("movie.mkv", DownloadManager.ResolveUniqueFilenameIfNeeded("movie.mkv", tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SettingsPersistAndResetDefaults()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"pd-settings-{Guid.NewGuid():N}.json");
        try
        {
            var settings = new AppSettings(tempFile)
            {
                MinimumSpeedMBps = 5.5,
                WarmupSeconds = 30,
                CheckIntervalSeconds = 10,
                ConnectionsPerMirror = 12,
                TotalConnections = 28,
                MaxConcurrentDownloads = 5,
                DiskCacheMB = 128,
                MultiMirrorEnabled = false,
                DisableIPv6 = false,
                PlayCompletionSound = false,
                UseBypassProxies = false
            };

            var reloaded = new AppSettings(tempFile);
            Assert.Equal(5.5, reloaded.MinimumSpeedMBps);
            Assert.Equal(30, reloaded.WarmupSeconds);
            Assert.Equal(10, reloaded.CheckIntervalSeconds);
            Assert.Equal(12, reloaded.ConnectionsPerMirror);
            Assert.Equal(28, reloaded.TotalConnections);
            Assert.Equal(5, reloaded.MaxConcurrentDownloads);
            Assert.Equal(128, reloaded.DiskCacheMB);
            Assert.False(reloaded.MultiMirrorEnabled);
            Assert.False(reloaded.DisableIPv6);
            Assert.False(reloaded.PlayCompletionSound);
            Assert.False(reloaded.UseBypassProxies);

            reloaded.ResetDefaults();
            Assert.Equal(3.0, reloaded.MinimumSpeedMBps);
            Assert.Equal(20, reloaded.WarmupSeconds);
            Assert.Equal(6, reloaded.CheckIntervalSeconds);
            Assert.Equal(16, reloaded.ConnectionsPerMirror);
            Assert.Equal(24, reloaded.TotalConnections);
            Assert.Equal(3, reloaded.MaxConcurrentDownloads);
            Assert.Equal(64, reloaded.DiskCacheMB);
            Assert.True(reloaded.MultiMirrorEnabled);
            Assert.True(reloaded.DisableIPv6);
            Assert.True(reloaded.PlayCompletionSound);
            Assert.True(reloaded.UseBypassProxies);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void AdaptiveMinSplitSizeScalesWithFileSize()
    {
        Assert.Equal("1M", BypassProxyService.GetAdaptiveMinSplitSize(null));
        Assert.Equal("1M", BypassProxyService.GetAdaptiveMinSplitSize(10L * 1024 * 1024));
        Assert.Equal("4M", BypassProxyService.GetAdaptiveMinSplitSize(150L * 1024 * 1024));
        Assert.Equal("8M", BypassProxyService.GetAdaptiveMinSplitSize(2L * 1024 * 1024 * 1024));
    }

    [Fact]
    public void RandomizedCdnCandidatesIncludeAllMirrorsUniquely()
    {
        var candidates = BypassProxyService.GetCandidateUrls(
            new DownloadTargetKind.File("abc123"),
            [],
            includeBypassProxies: false,
            maxCdnMirrors: 48,
            random: new Random(42),
            randomizeCdnOrder: true);

        Assert.Equal(48, candidates.Count);
        Assert.Equal(48, candidates.Select(c => c.Label).Distinct().Count());
        Assert.NotEqual("cdn01", candidates[0].Label);
    }

    [Fact]
    public async Task RaceHedgedReturnsFastFallbackWhenPrimaryIsSlow()
    {
        string[] hosts = ["slow-primary", "fast-secondary", "also-slow"];
        var result = await PixeldrainApi.RaceHedgedAsync(hosts, async (host, ct) =>
        {
            if (host == "fast-secondary")
            {
                await Task.Delay(20, ct);
                return "ok-from-secondary";
            }
            await Task.Delay(5000, ct);
            return "too-late";
        }, hedgeDelayMs: 50, CancellationToken.None);

        Assert.Equal("ok-from-secondary", result);
    }

    [Fact]
    public void FormatEtaFormatsSecondsMinutesAndHours()
    {
        Assert.Equal(string.Empty, DownloadManager.FormatEta(1000, 0));
        Assert.Equal("45s", DownloadManager.FormatEta(45_000, 1_000));
        Assert.Equal("3m59s", DownloadManager.FormatEta(239_000, 1_000));
        Assert.Equal("1h05m", DownloadManager.FormatEta(3_900_000, 1_000));
    }

    [Fact]
    public async Task Aria2RpcMultiMirrorDownloadAndGracefulShutdownWorks()
    {
        var aria2 = Aria2Locator.Locate();
        if (aria2 is null) return;

        // Serve a 2 MiB file over two local loopback HTTP range servers
        var payload = new byte[2 * 1024 * 1024];
        new Random(123).NextBytes(payload);

        var port1 = Aria2RpcClient.AllocateFreeLoopbackPort();
        var port2 = Aria2RpcClient.AllocateFreeLoopbackPort();
        var tempDir = Path.Combine(Path.GetTempPath(), "pd-rpc-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port1}/");
        listener.Prefixes.Add($"http://127.0.0.1:{port2}/");
        listener.Start();

        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                System.Net.HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        ctx.Response.AddHeader("Accept-Ranges", "bytes");
                        ctx.Response.ContentType = "application/octet-stream";

                        var rangeHeader = ctx.Request.Headers["Range"];
                        if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                        {
                            var parts = rangeHeader["bytes=".Length..].Split('-');
                            var start = int.Parse(parts[0]);
                            var end = parts.Length > 1 && !string.IsNullOrEmpty(parts[1]) ? int.Parse(parts[1]) : payload.Length - 1;
                            var count = end - start + 1;
                            ctx.Response.StatusCode = 206;
                            ctx.Response.AddHeader("Content-Range", $"bytes {start}-{end}/{payload.Length}");
                            ctx.Response.ContentLength64 = count;
                            if (!ctx.Request.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                            {
                                await ctx.Response.OutputStream.WriteAsync(payload.AsMemory(start, count)).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentLength64 = payload.Length;
                            if (!ctx.Request.HttpMethod.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                            {
                                await ctx.Response.OutputStream.WriteAsync(payload).ConfigureAwait(false);
                            }
                        }
                        ctx.Response.Close();
                    }
                    catch { }
                });
            }
        });

        try
        {
            var settingsPath = Path.Combine(tempDir, "settings.json");
            var settings = new AppSettings(settingsPath);
            var logs = new List<string>();

            using var controller = new Aria2ProcessController(aria2.Path, settings, line => logs.Add(line), jobObject: null);
            controller.Start();

            Assert.True(await controller.Rpc.WaitUntilReadyAsync(TimeSpan.FromSeconds(5), CancellationToken.None));

            var gid = await controller.Rpc.AddUriAsync(
                [$"http://127.0.0.1:{port1}/file.bin", $"http://127.0.0.1:{port2}/file.bin"],
                new Dictionary<string, string>
                {
                    ["dir"] = tempDir,
                    ["out"] = "downloaded.bin",
                    ["max-connection-per-server"] = "4",
                    ["split"] = "8",
                    ["min-split-size"] = "1M",
                    ["stream-piece-selector"] = "inorder"
                },
                CancellationToken.None);

            Assert.False(string.IsNullOrEmpty(gid));
            controller.SetGid(gid!);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            Aria2RpcStatus? finalStatus = null;
            while (DateTimeOffset.UtcNow < deadline)
            {
                finalStatus = await controller.Rpc.TellStatusAsync(gid!, CancellationToken.None);
                if (finalStatus is not null && finalStatus.Status is "complete" or "error")
                {
                    break;
                }
                await Task.Delay(100);
            }

            await controller.GracefulShutdownAndWaitAsync(TimeSpan.FromSeconds(3));

            Assert.NotNull(finalStatus);
            Assert.Equal("complete", finalStatus!.Status);
            Assert.True(controller.HasExited);

            var downloadedPath = Path.Combine(tempDir, "downloaded.bin");
            Assert.True(File.Exists(downloadedPath));
            Assert.False(File.Exists(downloadedPath + ".aria2"));
            Assert.Equal(payload, await File.ReadAllBytesAsync(downloadedPath));
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IsDownloadCompleteRequiresExactSizeWhenTotalBytesKnown()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "pd-complete-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var filePath = Path.Combine(tempDir, "video.mkv");
            File.WriteAllBytes(filePath, new byte[910]);

            var item = new DownloadItem(
                new DownloadTargetKind.File("abc"),
                "https://pixeldrain.com/u/abc",
                "video.mkv",
                tempDir,
                totalBytes: 1000);

            // Truncated file without .aria2 must NOT be treated as complete when TotalBytes is known
            Assert.False(DownloadManager.IsDownloadComplete(item));

            // Exact match without .aria2 IS complete
            File.WriteAllBytes(filePath, new byte[1000]);
            Assert.True(DownloadManager.IsDownloadComplete(item));

            // Even with exact size, if .aria2 still exists, NOT complete
            File.WriteAllText(filePath + ".aria2", "pending");
            Assert.False(DownloadManager.IsDownloadComplete(item));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SizeSummaryFloorsPercentBelowOneHundredUntilCompleted()
    {
        var item = new DownloadItem(
            new DownloadTargetKind.File("abc"),
            "https://pixeldrain.com/u/abc",
            "video.mkv",
            Path.GetTempPath(),
            totalBytes: 1000)
        {
            Status = DownloadStatusKind.Downloading,
            DownloadedBytes = 999
        };

        Assert.EndsWith("(99%)", item.SizeSummary);

        item.Status = DownloadStatusKind.Completed;
        Assert.DoesNotContain("(99%)", item.SizeSummary);
    }

    [Fact]
    public async Task PauseThenGracefulShutdownStopsAria2ProcessReliably()
    {
        var aria2 = Aria2Locator.Locate();
        if (aria2 is null) return;

        var tempDir = Path.Combine(Path.GetTempPath(), "pd-pause-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings(Path.Combine(tempDir, "settings.json"));
            using var controller = new Aria2ProcessController(aria2.Path, settings, _ => { }, jobObject: null);
            controller.Start();
            Assert.True(await controller.Rpc.WaitUntilReadyAsync(TimeSpan.FromSeconds(5), CancellationToken.None));

            await controller.GracefulShutdownAndWaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(controller.HasExited);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
