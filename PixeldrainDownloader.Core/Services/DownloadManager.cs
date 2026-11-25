using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using PixeldrainDownloader.Core.Models;

namespace PixeldrainDownloader.Core.Services;

internal sealed class Aria2ProcessController : IDisposable
{
    private readonly object _lock = new();
    private readonly Process _process;
    private readonly Action<string> _onLine;
    private readonly Action<Aria2ProgressSample> _onSample;
    private readonly WindowsJobObject? _jobObject;

    private bool _hasExited;
    private int _exitCode = -1;
    private double? _latestSpeedMBps;
    private DateTimeOffset? _latestSpeedDate;
    private bool _notFoundError;
    private bool _disposed;

    public Aria2ProcessController(
        string executablePath,
        IReadOnlyList<string> arguments,
        Action<string> onLine,
        Action<Aria2ProgressSample> onSample,
        WindowsJobObject? jobObject)
    {
        _onLine = onLine;
        _onSample = onSample;
        _jobObject = jobObject;

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        _process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
    }

    public bool HasExited
    {
        get { lock (_lock) return _hasExited; }
    }

    public int ExitCode
    {
        get { lock (_lock) return _exitCode; }
    }

    public (double Mbps, DateTimeOffset Date)? LatestSpeed
    {
        get
        {
            lock (_lock)
            {
                return _latestSpeedMBps.HasValue && _latestSpeedDate.HasValue
                    ? (_latestSpeedMBps.Value, _latestSpeedDate.Value)
                    : null;
            }
        }
    }

    public bool DetectedNotFoundError
    {
        get { lock (_lock) return _notFoundError; }
    }

    public void Start()
    {
        _process.Exited += (_, _) =>
        {
            var code = -1;
            try { code = _process.ExitCode; } catch { }
            lock (_lock)
            {
                _hasExited = true;
                _exitCode = code;
            }
        };

        if (!_process.Start())
        {
            throw new InvalidOperationException("Failed to start aria2c process.");
        }

        _jobObject?.AddProcess(_process);

        _ = Task.Run(() => PumpStreamAsync(_process.StandardOutput));
        _ = Task.Run(() => PumpStreamAsync(_process.StandardError));
    }

    public void Terminate()
    {
        lock (_lock)
        {
            if (_hasExited || _disposed) return;
        }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process may have exited concurrently.
        }
    }

    public async Task TerminateAndWaitAsync(TimeSpan timeout)
    {
        Terminate();
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!HasExited && DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                if (_process.HasExited)
                {
                    lock (_lock)
                    {
                        _hasExited = true;
                        _exitCode = _process.ExitCode;
                    }
                    break;
                }
            }
            catch
            {
                break;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    private async Task PumpStreamAsync(StreamReader reader)
    {
        var buffer = new char[2048];
        var pending = new StringBuilder();

        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (read <= 0) break;

                for (var i = 0; i < read; i++)
                {
                    var ch = buffer[i];
                    if (ch is '\n' or '\r')
                    {
                        if (pending.Length > 0)
                        {
                            ProcessExtractedLine(pending.ToString());
                            pending.Clear();
                        }
                    }
                    else
                    {
                        pending.Append(ch);
                    }
                }
            }

            if (pending.Length > 0)
            {
                ProcessExtractedLine(pending.ToString());
                pending.Clear();
            }
        }
        catch
        {
            // Stream closed on process exit.
        }
    }

    private void ProcessExtractedLine(string rawLine)
    {
        var trimmed = rawLine.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;

        if (trimmed.Contains("404 Not Found", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("errorCode=22", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("status=404", StringComparison.OrdinalIgnoreCase))
        {
            lock (_lock)
            {
                _notFoundError = true;
            }
        }

        var sample = Aria2OutputParser.ParseLine(trimmed);
        if (sample is not null)
        {
            if (sample.SpeedMBps.HasValue)
            {
                lock (_lock)
                {
                    _latestSpeedMBps = sample.SpeedMBps.Value;
                    _latestSpeedDate = DateTimeOffset.UtcNow;
                }
            }
            _onSample(sample);
        }

        _onLine(trimmed);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _process.Dispose(); } catch { }
    }
}

public sealed class DownloadManager : IDisposable
{
    private readonly Action<Action> _dispatchToUi;
    private readonly Action? _playCompletionSound;
    private readonly WindowsJobObject _jobObject = new();

    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeTokens = new();
    private readonly ConcurrentDictionary<Guid, Aria2ProcessController> _activeControllers = new();

    public ObservableCollection<DownloadItem> Items { get; } = [];

    public DownloadManager(Action<Action>? dispatchToUi = null, Action? playCompletionSound = null)
    {
        _dispatchToUi = dispatchToUi ?? (action => action());
        _playCompletionSound = playCompletionSound;
    }

    public void StartDownload(
        DownloadTargetKind target,
        string sourceUrl,
        string filename,
        string directory,
        long? knownSize,
        AppSettings settings)
    {
        var safeName = ResolveUniqueFilenameIfNeeded(
            PixeldrainApi.SanitizeFilename(filename),
            directory);

        var item = new DownloadItem(
            target,
            sourceUrl,
            safeName,
            directory,
            knownSize);

        Items.Insert(0, item);
        LaunchTask(item, settings);
    }

    public void StartDownloads(
        IReadOnlyList<ResolvedPixeldrainEntry> entries,
        string sourceUrl,
        string baseDirectory,
        AppSettings settings)
    {
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            var targetDir = !string.IsNullOrWhiteSpace(entry.Subfolder)
                ? Path.Combine(baseDirectory, PixeldrainApi.SanitizeFilename(entry.Subfolder))
                : baseDirectory;

            StartDownload(
                entry.Target,
                sourceUrl,
                entry.Filename,
                targetDir,
                entry.Size,
                settings);
        }
    }

    public void Pause(DownloadItem item)
    {
        if (!item.IsActive) return;

        if (_activeTokens.TryRemove(item.Id, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
        if (_activeControllers.TryRemove(item.Id, out var controller))
        {
            controller.Terminate();
        }

        item.Status = DownloadStatusKind.Paused;
        item.SpeedMBps = 0;
        item.ActiveConnections = 0;
        item.EtaText = string.Empty;
        item.StatusMessage = "Paused";
        item.AppendLog("Paused by user.");
    }

    public void Resume(DownloadItem item, AppSettings settings)
    {
        if (item.IsActive || item.Status == DownloadStatusKind.Completed) return;
        item.Status = DownloadStatusKind.Queued;
        item.FailureReason = null;
        item.StatusMessage = "Resuming...";
        LaunchTask(item, settings);
    }

    public void Remove(DownloadItem item)
    {
        if (_activeTokens.TryRemove(item.Id, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
        if (_activeControllers.TryRemove(item.Id, out var controller))
        {
            controller.Terminate();
        }

        Items.Remove(item);
    }

    public void ClearCompleted()
    {
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i].Status == DownloadStatusKind.Completed)
            {
                Items.RemoveAt(i);
            }
        }
    }

    public void TerminateAllActive()
    {
        foreach (var kvp in _activeTokens)
        {
            if (_activeTokens.TryRemove(kvp.Key, out var cts))
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
        }

        foreach (var kvp in _activeControllers)
        {
            if (_activeControllers.TryRemove(kvp.Key, out var controller))
            {
                controller.Terminate();
            }
        }
    }

    public static string ResolveUniqueFilenameIfNeeded(string desiredName, string directory)
    {
        var target = Path.Combine(directory, desiredName);
        var control = Path.Combine(directory, desiredName + ".aria2");

        if (File.Exists(control))
        {
            return desiredName;
        }

        if (!File.Exists(target))
        {
            return desiredName;
        }

        var stem = Path.GetFileNameWithoutExtension(desiredName);
        var ext = Path.GetExtension(desiredName);

        for (var counter = 1; counter <= 999; counter++)
        {
            var candidate = string.IsNullOrEmpty(ext) ? $"{stem} ({counter})" : $"{stem} ({counter}){ext}";
            if (!File.Exists(Path.Combine(directory, candidate)))
            {
                return candidate;
            }
        }

        return $"{Guid.NewGuid().ToString("N")[..6]}-{desiredName}";
    }

    private void LaunchTask(DownloadItem item, AppSettings settings)
    {
        if (_activeTokens.TryRemove(item.Id, out var existing))
        {
            existing.Cancel();
            existing.Dispose();
        }

        var cts = new CancellationTokenSource();
        _activeTokens[item.Id] = cts;

        _ = Task.Run(() => RunDownloadLoopAsync(item, settings, cts.Token));
    }

    private async Task RunDownloadLoopAsync(DownloadItem item, AppSettings settings, CancellationToken ct)
    {
        try
        {
            var aria2 = Aria2Locator.Locate();
            if (aria2 is null)
            {
                Dispatch(() =>
                {
                    item.Status = DownloadStatusKind.Failed;
                    item.FailureReason = "aria2c not found";
                    item.StatusMessage = "aria2c.exe missing. Install via `winget install aria2.aria2`.";
                    item.AppendLog("Error: could not locate aria2c.exe.");
                });
                return;
            }

            try
            {
                Directory.CreateDirectory(item.DestinationDirectory);
            }
            catch (Exception ex)
            {
                Dispatch(() =>
                {
                    item.Status = DownloadStatusKind.Failed;
                    item.FailureReason = "Folder error";
                    item.StatusMessage = $"Could not create folder: {ex.Message}";
                });
                return;
            }

            // If user hit Download before metadata resolved (filename is still raw ID), resolve proper filename now.
            if (item.Target is DownloadTargetKind.File fileTarget && string.Equals(item.Filename, fileTarget.Id, StringComparison.Ordinal))
            {
                Dispatch(() => item.StatusMessage = "Resolving filename...");
                var info = await PixeldrainApi.FetchFileInfoAsync(fileTarget.Id, cancellationToken: ct).ConfigureAwait(false);
                if (info is not null)
                {
                    var uniqueName = ResolveUniqueFilenameIfNeeded(PixeldrainApi.SanitizeFilename(info.Name), item.DestinationDirectory);
                    Dispatch(() =>
                    {
                        item.Filename = uniqueName;
                        if (info.Size > 0) item.TotalBytes = info.Size;
                    });
                }
                else
                {
                    var headerMeta = await PixeldrainApi.ProbeFilenameFromHeadersAsync(fileTarget.Id, ct).ConfigureAwait(false);
                    if (headerMeta is not null)
                    {
                        var uniqueName = ResolveUniqueFilenameIfNeeded(PixeldrainApi.SanitizeFilename(headerMeta.Value.Filename), item.DestinationDirectory);
                        Dispatch(() =>
                        {
                            item.Filename = uniqueName;
                            if (headerMeta.Value.Size.HasValue) item.TotalBytes = headerMeta.Value.Size;
                        });
                    }
                }
            }

            var useBypass = settings.UseBypassProxies;
            var proxies = useBypass
                ? await BypassProxyService.Shared.LoadProxiesAsync(cancellationToken: ct).ConfigureAwait(false)
                : [];

            var candidates = BypassProxyService.GetCandidateUrls(
                item.Target,
                proxies,
                useBypass,
                settings.MaxMirrors);

            if (candidates.Count == 0)
            {
                Dispatch(() =>
                {
                    item.Status = DownloadStatusKind.Failed;
                    item.FailureReason = "No bypass proxy available";
                    item.StatusMessage = "Could not load bypass proxy list from pixeldrain-bypass.cybar.to.";
                    item.AppendLog("No bypass proxies available for this link type.");
                });
                return;
            }

            var candidateIndex = item.NextCandidateIndex % candidates.Count;
            var consecutiveFastFailures = 0;
            var notFoundCount = 0;

            while (!ct.IsCancellationRequested)
            {
                if (IsDownloadComplete(item))
                {
                    MarkCompleted(item, settings);
                    return;
                }

                var candidate = candidates[candidateIndex];
                candidateIndex = (candidateIndex + 1) % candidates.Count;

                Dispatch(() =>
                {
                    item.NextCandidateIndex = candidateIndex;
                    item.ActiveSourceLabel = candidate.Label;
                    item.IsUsingBypassProxy = candidate.IsBypassProxy;
                    item.Status = DownloadStatusKind.Downloading;
                    item.SpeedMBps = 0;
                    item.ActiveConnections = 0;
                    item.EtaText = string.Empty;
                    item.StatusMessage = $"Connecting to {candidate.Label}...";
                    item.AppendLog($">>> {candidate.Label} ({candidate.Url.AbsoluteUri})");
                });

                var conn = Math.Clamp(settings.ConnectionsPerMirror, 1, 16);
                var currentFilename = item.Filename;
                var args = new List<string>
                {
                    $"-x{conn}",
                    $"-s{conn}",
                    "-k1M",
                    "--stream-piece-selector=inorder",
                    "--file-allocation=trunc",
                    "--continue=true",
                    "--auto-file-renaming=false",
                    "--console-log-level=error",
                    "--summary-interval=2",
                    "-d", item.DestinationDirectory,
                    "-o", currentFilename,
                    candidate.Url.AbsoluteUri
                };

                using var controller = new Aria2ProcessController(
                    aria2.Path,
                    args,
                    onLine: line => Dispatch(() => item.AppendLog(line)),
                    onSample: sample => Dispatch(() =>
                    {
                        if (!item.IsActive) return;
                        if (sample.DownloadedBytes.HasValue)
                        {
                            item.DownloadedBytes = Math.Max(item.DownloadedBytes, sample.DownloadedBytes.Value);
                        }
                        if (sample.TotalBytes is > 0)
                        {
                            item.TotalBytes = sample.TotalBytes;
                        }
                        if (sample.Percent.HasValue)
                        {
                            item.ParsedPercent = Math.Max(item.ParsedPercent, sample.Percent.Value);
                        }
                        if (sample.Connections.HasValue)
                        {
                            item.ActiveConnections = sample.Connections.Value;
                        }
                        if (sample.SpeedMBps.HasValue)
                        {
                            item.SpeedMBps = sample.SpeedMBps.Value;
                        }
                        if (!string.IsNullOrEmpty(sample.Eta))
                        {
                            item.EtaText = sample.Eta;
                        }
                    }),
                    _jobObject);

                _activeControllers[item.Id] = controller;

                try
                {
                    controller.Start();
                }
                catch (Exception ex)
                {
                    Dispatch(() =>
                    {
                        item.Status = DownloadStatusKind.Failed;
                        item.FailureReason = "Launch error";
                        item.StatusMessage = $"Failed to start aria2c: {ex.Message}";
                        item.AppendLog($"Failed to launch aria2c: {ex.Message}");
                    });
                    return;
                }

                var mirrorStart = DateTimeOffset.UtcNow;
                var warmupDuration = TimeSpan.FromSeconds(Math.Max(5, settings.WarmupSeconds));
                var checkInterval = TimeSpan.FromSeconds(Math.Max(2, settings.CheckIntervalSeconds));

                // Warm-up phase
                while (!ct.IsCancellationRequested && !controller.HasExited)
                {
                    var elapsed = DateTimeOffset.UtcNow - mirrorStart;
                    if (elapsed >= warmupDuration) break;

                    var remaining = (int)Math.Ceiling((warmupDuration - elapsed).TotalSeconds);
                    Dispatch(() => UpdateLiveStatusMessage(item, candidate.Label, remaining));
                    await DelayQuietlyAsync(500, ct).ConfigureAwait(false);
                }

                if (ct.IsCancellationRequested)
                {
                    await controller.TerminateAndWaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    return;
                }

                if (controller.HasExited)
                {
                    if (controller.ExitCode == 0 && IsDownloadComplete(item))
                    {
                        MarkCompleted(item, settings);
                        return;
                    }

                    if (controller.DetectedNotFoundError)
                    {
                        notFoundCount++;
                        if (notFoundCount >= 3)
                        {
                            Dispatch(() =>
                            {
                                item.Status = DownloadStatusKind.Failed;
                                item.FailureReason = "File not found";
                                item.StatusMessage = "Pixeldrain returned 404 Not Found for this file.";
                                item.AppendLog("Stopping: multiple sources returned 404 Not Found.");
                            });
                            return;
                        }
                    }

                    consecutiveFastFailures++;
                    var exitCode = controller.ExitCode;
                    Dispatch(() => item.AppendLog($"Source {candidate.Label} exited (code {exitCode}) — switching."));

                    if (consecutiveFastFailures >= candidates.Count)
                    {
                        Dispatch(() =>
                        {
                            item.Status = DownloadStatusKind.Failed;
                            item.FailureReason = "All sources failed";
                            item.StatusMessage = "All bypass proxies and CDN mirrors failed to respond.";
                        });
                        return;
                    }

                    Dispatch(() =>
                    {
                        item.Status = DownloadStatusKind.SwitchingMirror;
                        item.StatusMessage = "Source unavailable — switching...";
                    });
                    await DelayQuietlyAsync(1000, ct).ConfigureAwait(false);
                    continue;
                }

                consecutiveFastFailures = 0;

                // Speed monitor loop
                while (!ct.IsCancellationRequested && !controller.HasExited)
                {
                    var stepDeadline = DateTimeOffset.UtcNow + checkInterval;
                    while (!ct.IsCancellationRequested && !controller.HasExited && DateTimeOffset.UtcNow < stepDeadline)
                    {
                        Dispatch(() => UpdateLiveStatusMessage(item, candidate.Label, remainingWarmup: null));
                        await DelayQuietlyAsync(500, ct).ConfigureAwait(false);
                    }

                    if (ct.IsCancellationRequested)
                    {
                        await controller.TerminateAndWaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                        return;
                    }

                    if (controller.HasExited) break;

                    var minSpeed = settings.MinimumSpeedMBps;
                    var latest = controller.LatestSpeed;
                    if (latest.HasValue)
                    {
                        var isStale = (DateTimeOffset.UtcNow - latest.Value.Date) > (checkInterval + TimeSpan.FromSeconds(10));
                        if (isStale || latest.Value.Mbps < minSpeed)
                        {
                            var reason = isStale
                                ? "Source stalled — switching"
                                : string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Slow ({0:0.0} MB/s < {1:0.0} MB/s) — switching",
                                    latest.Value.Mbps,
                                    minSpeed);

                            Dispatch(() =>
                            {
                                item.AppendLog(reason);
                                item.Status = DownloadStatusKind.SwitchingMirror;
                                item.StatusMessage = reason;
                            });
                            await controller.TerminateAndWaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                            break;
                        }
                    }
                    else if ((DateTimeOffset.UtcNow - mirrorStart) > (warmupDuration + checkInterval))
                    {
                        Dispatch(() =>
                        {
                            item.AppendLog("No throughput reported — switching source");
                            item.Status = DownloadStatusKind.SwitchingMirror;
                            item.StatusMessage = "No throughput — switching...";
                        });
                        await controller.TerminateAndWaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                        break;
                    }
                }

                if (controller.HasExited && controller.ExitCode == 0 && IsDownloadComplete(item))
                {
                    MarkCompleted(item, settings);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on pause/remove/exit.
        }
        finally
        {
            _activeControllers.TryRemove(item.Id, out _);
            if (_activeTokens.TryRemove(item.Id, out var cts))
            {
                cts.Dispose();
            }
        }
    }

    private static void UpdateLiveStatusMessage(DownloadItem item, string sourceLabel, int? remainingWarmup)
    {
        if (item.SpeedMBps > 0)
        {
            var speedStr = string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB/s", item.SpeedMBps);
            if (remainingWarmup is > 0)
            {
                item.StatusMessage = $"{sourceLabel} • {speedStr} (checking in {remainingWarmup.Value}s)";
            }
            else if (!string.IsNullOrEmpty(item.EtaText))
            {
                item.StatusMessage = $"{sourceLabel} • {speedStr} • ETA {item.EtaText}";
            }
            else
            {
                item.StatusMessage = $"{sourceLabel} • {speedStr}";
            }
        }
        else if (remainingWarmup is > 0)
        {
            item.StatusMessage = $"Warming up {sourceLabel} ({remainingWarmup.Value}s)...";
        }
        else
        {
            item.StatusMessage = $"Downloading via {sourceLabel}...";
        }
    }

    private static bool IsDownloadComplete(DownloadItem item)
    {
        if (File.Exists(item.ControlFilePath)) return false;
        var info = new FileInfo(item.DestinationFilePath);
        return info.Exists && info.Length > 0;
    }

    private void MarkCompleted(DownloadItem item, AppSettings settings)
    {
        var fileSize = 0L;
        try
        {
            var info = new FileInfo(item.DestinationFilePath);
            if (info.Exists) fileSize = info.Length;
        }
        catch { }

        Dispatch(() =>
        {
            if (fileSize > 0)
            {
                item.DownloadedBytes = fileSize;
                if (item.TotalBytes is null or 0)
                {
                    item.TotalBytes = fileSize;
                }
            }

            item.ParsedPercent = 100;
            item.SpeedMBps = 0;
            item.ActiveConnections = 0;
            item.EtaText = string.Empty;
            item.Status = DownloadStatusKind.Completed;
            item.StatusMessage = "Completed";
            item.AppendLog($"DONE — {item.DestinationFilePath}");

            if (settings.PlayCompletionSound)
            {
                _playCompletionSound?.Invoke();
            }
        });
    }

    private void Dispatch(Action action) => _dispatchToUi(action);

    private static async Task DelayQuietlyAsync(int ms, CancellationToken ct)
    {
        try
        {
            await Task.Delay(ms, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Handled by loop check.
        }
    }

    public void Dispose()
    {
        TerminateAllActive();
        _jobObject.Dispose();
    }
}
