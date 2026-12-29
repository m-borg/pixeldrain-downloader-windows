using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PixeldrainDownloader.Core.Models;

namespace PixeldrainDownloader.Core.Services;

internal sealed class Aria2ProcessController : IDisposable
{
    private static readonly object ServerStatLock = new();
    private static string SharedServerStatPath => Path.Combine(AppSettings.AppDataDirectory, "server_stats.txt");

    private readonly object _lock = new();
    private readonly SemaphoreSlim _shutdownGate = new(1, 1);
    private readonly Process _process;
    private readonly Aria2RpcClient _rpc;
    private readonly string _tempStatPath;
    private readonly Action<string> _onLine;
    private readonly WindowsJobObject? _jobObject;

    private string? _gid;
    private bool _started;
    private bool _hasExited;
    private int _exitCode = -1;
    private bool _notFoundError;
    private bool _disposed;

    public Aria2RpcClient Rpc => _rpc;

    public Aria2ProcessController(
        string executablePath,
        AppSettings settings,
        Action<string> onLine,
        WindowsJobObject? jobObject)
    {
        _onLine = onLine;
        _jobObject = jobObject;

        var rpcPort = Aria2RpcClient.AllocateFreeLoopbackPort();
        var rpcSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        _rpc = new Aria2RpcClient(rpcPort, rpcSecret);

        Directory.CreateDirectory(AppSettings.AppDataDirectory);
        _tempStatPath = Path.Combine(AppSettings.AppDataDirectory, $"server_stats.{Guid.NewGuid():N}.tmp");

        var args = new List<string>
        {
            "--enable-rpc=true",
            "--rpc-listen-all=false",
            $"--rpc-listen-port={rpcPort}",
            $"--rpc-secret={rpcSecret}",
            $"--stop-with-process={Environment.ProcessId}",
            $"--disk-cache={settings.DiskCacheMB}M",
            "--file-allocation=none",
            "--socket-recv-buffer-size=4M",
            "--continue=true",
            "--auto-file-renaming=false",
            "--connect-timeout=8",
            "--timeout=12",
            "--max-tries=2",
            "--retry-wait=1",
            "--uri-selector=adaptive",
            "--server-stat-timeout=86400",
            $"--server-stat-of={_tempStatPath}",
            "--console-log-level=error",
            "--show-console-readout=false",
            "--summary-interval=0"
        };

        if (settings.DisableIPv6)
        {
            args.Add("--disable-ipv6=true");
        }

        lock (ServerStatLock)
        {
            if (File.Exists(SharedServerStatPath))
            {
                args.Add($"--server-stat-if={SharedServerStatPath}");
            }
        }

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

        foreach (var arg in args)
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

    public bool DetectedNotFoundError
    {
        get { lock (_lock) return _notFoundError; }
    }

    public void SetGid(string gid)
    {
        lock (_lock) _gid = gid;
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
            MergeServerStats();
        };

        if (!_process.Start())
        {
            throw new InvalidOperationException("Failed to start aria2c process.");
        }

        lock (_lock) _started = true;
        _jobObject?.AddProcess(_process);

        _ = Task.Run(() => PumpStreamAsync(_process.StandardOutput));
        _ = Task.Run(() => PumpStreamAsync(_process.StandardError));
    }

    /// <summary>
    /// Requests a graceful RPC shutdown so aria2c flushes its disk cache, .aria2 control file,
    /// and server performance stats before exiting. Serialized and guaranteed to terminate
    /// the process handle before returning (falls back to Kill if RPC shutdown times out).
    /// </summary>
    public async Task GracefulShutdownAndWaitAsync(TimeSpan timeout)
    {
        await _shutdownGate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool started;
            bool alreadyExited;
            string? gid;
            lock (_lock)
            {
                started = _started;
                alreadyExited = _hasExited;
                gid = _gid;
            }

            if (!started || alreadyExited)
            {
                MergeServerStats();
                return;
            }

            await _rpc.GracefulShutdownAsync(gid).ConfigureAwait(false);

            var deadline = DateTimeOffset.UtcNow + timeout;
            while (!HasExited && DateTimeOffset.UtcNow < deadline)
            {
                if (CheckProcessExited()) break;
                await Task.Delay(80).ConfigureAwait(false);
            }

            if (!HasExited)
            {
                ForceKill();
                var killDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
                while (!HasExited && DateTimeOffset.UtcNow < killDeadline)
                {
                    if (CheckProcessExited()) break;
                    await Task.Delay(50).ConfigureAwait(false);
                }
            }

            MergeServerStats();
        }
        finally
        {
            _shutdownGate.Release();
        }
    }

    private bool CheckProcessExited()
    {
        try
        {
            lock (_lock)
            {
                if (_hasExited) return true;
                if (_disposed || !_started) return true;
                if (_process.HasExited)
                {
                    _hasExited = true;
                    _exitCode = _process.ExitCode;
                    return true;
                }
            }
        }
        catch
        {
            lock (_lock) _hasExited = true;
            return true;
        }
        return false;
    }

    public void ForceKill()
    {
        lock (_lock)
        {
            if (!_started || _hasExited || _disposed) return;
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

        _onLine(trimmed);
    }

    private void MergeServerStats()
    {
        try
        {
            lock (ServerStatLock)
            {
                if (!File.Exists(_tempStatPath)) return;

                var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                void ReadInto(string path)
                {
                    if (!File.Exists(path)) return;
                    foreach (var line in File.ReadLines(path))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var comma = line.IndexOf(',');
                        var key = comma > 0 ? line[..comma] : line;
                        merged[key] = line;
                    }
                }

                ReadInto(SharedServerStatPath);
                ReadInto(_tempStatPath);

                if (merged.Count > 0)
                {
                    var writeTmp = SharedServerStatPath + ".swap";
                    File.WriteAllLines(writeTmp, merged.Values);
                    File.Move(writeTmp, SharedServerStatPath, overwrite: true);
                }
            }
        }
        catch
        {
            // Server stat persistence is best-effort.
        }
        finally
        {
            try
            {
                if (File.Exists(_tempStatPath)) File.Delete(_tempStatPath);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        // Safety net: never dispose the Process handle while aria2c is still alive.
        ForceKill();

        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _process.Dispose(); } catch { }
        _shutdownGate.Dispose();
        try
        {
            if (File.Exists(_tempStatPath)) File.Delete(_tempStatPath);
        }
        catch { }
    }
}

public sealed class DownloadManager : IDisposable
{
    private sealed class ActiveRun
    {
        public CancellationTokenSource Cts { get; } = new();
        public Task CompletionTask { get; set; } = Task.CompletedTask;
        public int RunId { get; }

        public ActiveRun(int runId)
        {
            RunId = runId;
        }
    }

    private readonly Action<Action> _dispatchToUi;
    private readonly Action? _playCompletionSound;
    private readonly WindowsJobObject _jobObject = new();

    private readonly object _queueLock = new();
    private readonly Queue<(DownloadItem Item, AppSettings Settings)> _pendingQueue = new();
    private readonly HashSet<Guid> _queuedIds = [];

    private readonly ConcurrentDictionary<Guid, ActiveRun> _activeRuns = new();
    private readonly ConcurrentDictionary<Guid, (int RunId, Task CompletionTask)> _stoppingRuns = new();
    private int _nextRunId;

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
        EnqueueOrLaunch(item, settings);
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

        RemoveFromPendingQueue(item.Id);

        if (_activeRuns.TryRemove(item.Id, out var run))
        {
            _stoppingRuns[item.Id] = (run.RunId, run.CompletionTask);
            try { run.Cts.Cancel(); } catch { }
            // Do NOT dispose run.Cts here — RunDownloadLoopAsync disposes it in its finally block
            // AFTER GracefulShutdownAndWaitAsync has guaranteed aria2c.exe has exited.
        }

        item.Status = DownloadStatusKind.Paused;
        item.SpeedMBps = 0;
        item.ActiveConnections = 0;
        item.EtaText = string.Empty;
        item.StatusMessage = "Paused";
        item.AppendLog("Paused by user (flushing disk cache cleanly).");

        PumpQueue();
    }

    public void Resume(DownloadItem item, AppSettings settings)
    {
        if (item.IsActive || item.Status == DownloadStatusKind.Completed) return;
        item.Status = DownloadStatusKind.Queued;
        item.FailureReason = null;
        item.StatusMessage = "Resuming...";
        EnqueueOrLaunch(item, settings);
    }

    public void Remove(DownloadItem item)
    {
        RemoveFromPendingQueue(item.Id);

        if (_activeRuns.TryRemove(item.Id, out var run))
        {
            _stoppingRuns[item.Id] = (run.RunId, run.CompletionTask);
            try { run.Cts.Cancel(); } catch { }
        }

        Items.Remove(item);
        PumpQueue();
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
        lock (_queueLock)
        {
            _pendingQueue.Clear();
            _queuedIds.Clear();
        }

        var tasksToWait = new List<Task>();

        foreach (var kvp in _activeRuns)
        {
            if (_activeRuns.TryRemove(kvp.Key, out var run))
            {
                try { run.Cts.Cancel(); } catch { }
                tasksToWait.Add(run.CompletionTask);
            }
        }

        foreach (var kvp in _stoppingRuns)
        {
            if (_stoppingRuns.TryRemove(kvp.Key, out var stopping))
            {
                tasksToWait.Add(stopping.CompletionTask);
            }
        }

        if (tasksToWait.Count > 0)
        {
            try
            {
                Task.WhenAll(tasksToWait).Wait(TimeSpan.FromSeconds(5));
            }
            catch { }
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

    public static string FormatEta(long remainingBytes, long speedBytesPerSec)
    {
        if (remainingBytes <= 0 || speedBytesPerSec <= 0) return string.Empty;
        var totalSeconds = remainingBytes / speedBytesPerSec;
        if (totalSeconds < 60) return $"{totalSeconds}s";
        var minutes = totalSeconds / 60;
        var seconds = totalSeconds % 60;
        if (minutes < 60) return $"{minutes}m{seconds:D2}s";
        var hours = minutes / 60;
        minutes %= 60;
        return $"{hours}h{minutes:D2}m";
    }

    internal static bool IsDownloadComplete(DownloadItem item)
    {
        if (File.Exists(item.ControlFilePath)) return false;
        var info = new FileInfo(item.DestinationFilePath);
        if (!info.Exists || info.Length <= 0) return false;
        if (item.TotalBytes is > 0)
        {
            return info.Length == item.TotalBytes.Value;
        }
        return true;
    }

    private void EnqueueOrLaunch(DownloadItem item, AppSettings settings)
    {
        lock (_queueLock)
        {
            if (_activeRuns.Count < Math.Clamp(settings.MaxConcurrentDownloads, 1, 8))
            {
                LaunchTask(item, settings);
                return;
            }

            if (_queuedIds.Add(item.Id))
            {
                _pendingQueue.Enqueue((item, settings));
                Dispatch(() =>
                {
                    item.Status = DownloadStatusKind.Queued;
                    item.StatusMessage = "Queued (waiting for slot)";
                });
            }
        }
    }

    private void RemoveFromPendingQueue(Guid itemId)
    {
        lock (_queueLock)
        {
            _queuedIds.Remove(itemId);
        }
    }

    private void PumpQueue()
    {
        lock (_queueLock)
        {
            while (_pendingQueue.Count > 0)
            {
                var (nextItem, nextSettings) = _pendingQueue.Peek();
                if (!_queuedIds.Contains(nextItem.Id))
                {
                    _pendingQueue.Dequeue();
                    continue;
                }

                if (_activeRuns.Count >= Math.Clamp(nextSettings.MaxConcurrentDownloads, 1, 8))
                {
                    break;
                }

                _pendingQueue.Dequeue();
                _queuedIds.Remove(nextItem.Id);
                LaunchTask(nextItem, nextSettings);
            }
        }
    }

    private void LaunchTask(DownloadItem item, AppSettings settings)
    {
        Task? previousStopTask = null;
        if (_activeRuns.TryRemove(item.Id, out var existing))
        {
            try { existing.Cts.Cancel(); } catch { }
            previousStopTask = existing.CompletionTask;
        }
        else if (_stoppingRuns.TryRemove(item.Id, out var stopping))
        {
            previousStopTask = stopping.CompletionTask;
        }

        var run = new ActiveRun(Interlocked.Increment(ref _nextRunId));
        _activeRuns[item.Id] = run;
        run.CompletionTask = Task.Run(() => RunDownloadLoopAsync(item, settings, run, previousStopTask));
    }

    private async Task RunDownloadLoopAsync(
        DownloadItem item,
        AppSettings settings,
        ActiveRun run,
        Task? previousStopTask)
    {
        var ct = run.Cts.Token;

        void DispatchIfActive(Action action)
        {
            Dispatch(() =>
            {
                if (ct.IsCancellationRequested || !item.IsActive) return;
                action();
            });
        }

        try
        {
            // Never launch a second aria2c.exe on the same file/.aria2 until the previous run
            // has completely flushed and exited.
            if (previousStopTask is not null)
            {
                DispatchIfActive(() => item.StatusMessage = "Waiting for previous session to flush...");
                try { await previousStopTask.ConfigureAwait(false); } catch { }
                if (ct.IsCancellationRequested) return;
            }

            var aria2 = Aria2Locator.Locate();
            if (aria2 is null)
            {
                DispatchIfActive(() =>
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
                DispatchIfActive(() =>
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
                DispatchIfActive(() => item.StatusMessage = "Resolving filename...");
                var info = await PixeldrainApi.FetchFileInfoAsync(fileTarget.Id, cancellationToken: ct).ConfigureAwait(false);
                if (info is not null)
                {
                    var uniqueName = ResolveUniqueFilenameIfNeeded(PixeldrainApi.SanitizeFilename(info.Name), item.DestinationDirectory);
                    DispatchIfActive(() =>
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
                        DispatchIfActive(() =>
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
                settings.MaxMirrors,
                randomizeCdnOrder: true);

            if (candidates.Count == 0)
            {
                DispatchIfActive(() =>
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
            var useMultiMirror = settings.MultiMirrorEnabled && candidates.Count > 1;

            while (!ct.IsCancellationRequested)
            {
                if (IsDownloadComplete(item))
                {
                    MarkCompleted(item, settings, ct);
                    return;
                }

                // Select mirror batch (multi-mirror pre-probed or single-mirror fallback)
                var activeMirrors = new List<DownloadCandidate>();
                var isMultiBatch = false;

                if (useMultiMirror)
                {
                    const int probeBatchSize = 10;
                    const int maxMirrorsPerRun = 6;
                    var batchStart = candidateIndex;
                    var batch = TakeCandidateBatch(candidates, ref candidateIndex, Math.Min(probeBatchSize, candidates.Count));

                    DispatchIfActive(() =>
                    {
                        item.Status = DownloadStatusKind.Downloading;
                        item.StatusMessage = $"Probing {batch.Count} mirrors...";
                    });

                    var probed = await PixeldrainApi.ProbeHealthyMirrorsAsync(
                        batch,
                        item.TotalBytes,
                        maxHealthy: maxMirrorsPerRun,
                        timeoutMs: 2500,
                        cancellationToken: ct).ConfigureAwait(false);

                    if (ct.IsCancellationRequested) return;

                    var rangeCapable = probed.Where(p => p.SupportsRanges).ToList();
                    if (rangeCapable.Count >= 2)
                    {
                        activeMirrors.AddRange(rangeCapable.Select(p => p.Candidate));
                        isMultiBatch = true;

                        var knownLen = rangeCapable.FirstOrDefault(p => p.ContentLength is > 0)?.ContentLength;
                        var summary = string.Join(", ", rangeCapable.Select(p => $"{p.Candidate.Label} ({(int)p.LatencyMs}ms)"));
                        DispatchIfActive(() =>
                        {
                            if (knownLen is > 0 && (item.TotalBytes is null or 0))
                            {
                                item.TotalBytes = knownLen;
                            }
                            item.AppendLog($"Probed {batch.Count} mirrors -> {rangeCapable.Count} healthy: {summary}");
                        });
                    }
                    else if (probed.Count > 0)
                    {
                        activeMirrors.Add(probed[0].Candidate);
                        DispatchIfActive(() =>
                            item.AppendLog($"Probed {batch.Count} mirrors -> using {probed[0].Candidate.Label} ({(int)probed[0].LatencyMs}ms)"));
                    }
                    else
                    {
                        activeMirrors.Add(batch[0]);
                        candidateIndex = (batchStart + 1) % candidates.Count;
                        useMultiMirror = false;
                        DispatchIfActive(() =>
                            item.AppendLog($"HEAD probe found no fast matches; falling back to direct single-mirror mode ({batch[0].Label})."));
                    }
                }
                else
                {
                    var single = candidates[candidateIndex];
                    candidateIndex = (candidateIndex + 1) % candidates.Count;
                    activeMirrors.Add(single);
                }

                if (ct.IsCancellationRequested) return;

                var primaryCandidate = activeMirrors[0];
                var sourceLabel = isMultiBatch
                    ? $"{primaryCandidate.Label} +{activeMirrors.Count - 1}"
                    : primaryCandidate.Label;
                var anyBypass = activeMirrors.Any(m => m.IsBypassProxy);

                var connPerServer = Math.Clamp(settings.ConnectionsPerMirror, 1, 16);
                var totalSplit = isMultiBatch
                    ? Math.Clamp(Math.Max(connPerServer, settings.TotalConnections), 4, 32)
                    : connPerServer;
                var minSplitSize = BypassProxyService.GetAdaptiveMinSplitSize(item.TotalBytes);

                DispatchIfActive(() =>
                {
                    item.NextCandidateIndex = candidateIndex;
                    item.ActiveSourceLabel = sourceLabel;
                    item.IsUsingBypassProxy = anyBypass;
                    item.Status = DownloadStatusKind.Downloading;
                    item.SpeedMBps = 0;
                    item.ActiveConnections = 0;
                    item.EtaText = string.Empty;
                    item.StatusMessage = isMultiBatch
                        ? $"Connecting to {activeMirrors.Count} mirrors..."
                        : $"Connecting to {primaryCandidate.Label}...";

                    var urisLog = string.Join(" | ", activeMirrors.Select(m => m.Label));
                    item.AppendLog($">>> [{urisLog}] (-x{connPerServer} -s{totalSplit} -k{minSplitSize} cache={settings.DiskCacheMB}M)");
                });

                using var controller = new Aria2ProcessController(
                    aria2.Path,
                    settings,
                    onLine: line => Dispatch(() => item.AppendLog(line)),
                    _jobObject);

                try
                {
                    controller.Start();
                }
                catch (Exception ex)
                {
                    DispatchIfActive(() =>
                    {
                        item.Status = DownloadStatusKind.Failed;
                        item.FailureReason = "Launch error";
                        item.StatusMessage = $"Failed to start aria2c: {ex.Message}";
                        item.AppendLog($"Failed to launch aria2c: {ex.Message}");
                    });
                    return;
                }

                try
                {
                    var rpcReady = await controller.Rpc.WaitUntilReadyAsync(TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
                    if (!rpcReady || ct.IsCancellationRequested)
                    {
                        if (ct.IsCancellationRequested) return;

                        consecutiveFastFailures++;
                        DispatchIfActive(() => item.AppendLog("aria2c RPC did not become ready — retrying."));
                        if (consecutiveFastFailures >= 5)
                        {
                            DispatchIfActive(() =>
                            {
                                item.Status = DownloadStatusKind.Failed;
                                item.FailureReason = "RPC startup error";
                                item.StatusMessage = "Could not connect to local aria2c RPC server.";
                            });
                            return;
                        }
                        await DelayQuietlyAsync(500, ct).ConfigureAwait(false);
                        continue;
                    }

                    var perDownloadOptions = new Dictionary<string, string>
                    {
                        ["dir"] = item.DestinationDirectory,
                        ["out"] = item.Filename,
                        ["max-connection-per-server"] = connPerServer.ToString(CultureInfo.InvariantCulture),
                        ["split"] = totalSplit.ToString(CultureInfo.InvariantCulture),
                        ["min-split-size"] = minSplitSize,
                        ["stream-piece-selector"] = "inorder"
                    };

                    var gid = await controller.Rpc.AddUriAsync(
                        activeMirrors.Select(m => m.Url.AbsoluteUri).ToList(),
                        perDownloadOptions,
                        ct).ConfigureAwait(false);

                    if (string.IsNullOrEmpty(gid))
                    {
                        consecutiveFastFailures++;
                        DispatchIfActive(() => item.AppendLog("aria2.addUri returned no GID — switching mirrors."));
                        if (consecutiveFastFailures >= candidates.Count)
                        {
                            DispatchIfActive(() =>
                            {
                                item.Status = DownloadStatusKind.Failed;
                                item.FailureReason = "All sources failed";
                                item.StatusMessage = "All bypass proxies and CDN mirrors failed to respond.";
                            });
                            return;
                        }
                        continue;
                    }

                    controller.SetGid(gid);

                    var mirrorStart = DateTimeOffset.UtcNow;
                    var initialDownloaded = item.DownloadedBytes;
                    var warmupDuration = TimeSpan.FromSeconds(Math.Max(5, settings.WarmupSeconds));
                    var checkInterval = TimeSpan.FromSeconds(Math.Max(2, settings.CheckIntervalSeconds));
                    var earlyDeadTimeout = TimeSpan.FromSeconds(Math.Min(7, Math.Max(4, settings.WarmupSeconds / 2)));

                    DateTimeOffset? lastNonZeroSpeedAt = null;
                    double latestSpeedMBps = 0;
                    var lastCheckAt = mirrorStart + warmupDuration;
                    var finishedCleanly = false;
                    var failedWithError = false;
                    string? rpcErrorCode = null;
                    string? rpcErrorMessage = null;

                    while (!ct.IsCancellationRequested && !controller.HasExited)
                    {
                        var rpcStatus = await controller.Rpc.TellStatusAsync(gid, ct).ConfigureAwait(false);
                        if (rpcStatus is null)
                        {
                            if (controller.HasExited) break;
                            await DelayQuietlyAsync(300, ct).ConfigureAwait(false);
                            continue;
                        }

                        var now = DateTimeOffset.UtcNow;
                        var elapsed = now - mirrorStart;

                        if (rpcStatus.DownloadSpeedBytes > 0)
                        {
                            latestSpeedMBps = rpcStatus.SpeedMBps;
                            lastNonZeroSpeedAt = now;
                        }
                        else
                        {
                            latestSpeedMBps = 0;
                        }

                        var remainingBytes = rpcStatus.TotalLength > 0
                            ? Math.Max(0, rpcStatus.TotalLength - rpcStatus.CompletedLength)
                            : 0;
                        var etaStr = FormatEta(remainingBytes, rpcStatus.DownloadSpeedBytes);

                        var liveSourceLabel = sourceLabel;
                        if (isMultiBatch && rpcStatus.ActiveUris.Count > 0)
                        {
                            var distinctHosts = rpcStatus.ActiveUris
                                .Select(ExtractShortHostLabel)
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToList();
                            if (distinctHosts.Count == 1)
                            {
                                liveSourceLabel = distinctHosts[0];
                            }
                            else if (distinctHosts.Count > 1)
                            {
                                liveSourceLabel = $"{distinctHosts[0]} +{distinctHosts.Count - 1}";
                            }
                        }

                        int? remainingWarmup = elapsed < warmupDuration
                            ? (int)Math.Ceiling((warmupDuration - elapsed).TotalSeconds)
                            : null;

                        DispatchIfActive(() =>
                        {
                            item.ActiveSourceLabel = liveSourceLabel;
                            if (rpcStatus.CompletedLength > 0)
                            {
                                item.DownloadedBytes = Math.Max(item.DownloadedBytes, rpcStatus.CompletedLength);
                            }
                            if (rpcStatus.TotalLength > 0)
                            {
                                item.TotalBytes = rpcStatus.TotalLength;
                            }
                            item.ActiveConnections = rpcStatus.Connections;
                            item.SpeedMBps = latestSpeedMBps;
                            item.EtaText = etaStr;
                            UpdateLiveStatusMessage(item, liveSourceLabel, remainingWarmup);
                        });

                        if (string.Equals(rpcStatus.Status, "complete", StringComparison.OrdinalIgnoreCase))
                        {
                            finishedCleanly = true;
                            break;
                        }

                        if (string.Equals(rpcStatus.Status, "error", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(rpcStatus.Status, "removed", StringComparison.OrdinalIgnoreCase))
                        {
                            failedWithError = true;
                            rpcErrorCode = rpcStatus.ErrorCode;
                            rpcErrorMessage = rpcStatus.ErrorMessage;
                            break;
                        }

                        if (elapsed >= earlyDeadTimeout
                            && rpcStatus.Connections == 0
                            && rpcStatus.DownloadSpeedBytes == 0
                            && rpcStatus.CompletedLength <= initialDownloaded)
                        {
                            DispatchIfActive(() =>
                            {
                                item.AppendLog($"No connection after {(int)elapsed.TotalSeconds}s — switching mirrors early.");
                                item.Status = DownloadStatusKind.SwitchingMirror;
                                item.StatusMessage = "Mirror unresponsive — switching...";
                            });
                            break;
                        }

                        if (elapsed >= warmupDuration && now >= lastCheckAt)
                        {
                            lastCheckAt = now + checkInterval;
                            var minSpeed = settings.MinimumSpeedMBps;

                            if (lastNonZeroSpeedAt.HasValue)
                            {
                                var isStale = (now - lastNonZeroSpeedAt.Value) > (checkInterval + TimeSpan.FromSeconds(8));
                                if (isStale || latestSpeedMBps < minSpeed)
                                {
                                    var reason = isStale
                                        ? "Source stalled — switching"
                                        : string.Format(
                                            CultureInfo.InvariantCulture,
                                            "Slow ({0:0.0} MB/s < {1:0.0} MB/s) — switching",
                                            latestSpeedMBps,
                                            minSpeed);

                                    DispatchIfActive(() =>
                                    {
                                        item.AppendLog(reason);
                                        item.Status = DownloadStatusKind.SwitchingMirror;
                                        item.StatusMessage = reason;
                                    });
                                    break;
                                }
                            }
                            else if (elapsed > warmupDuration + checkInterval)
                            {
                                DispatchIfActive(() =>
                                {
                                    item.AppendLog("No throughput reported — switching mirrors");
                                    item.Status = DownloadStatusKind.SwitchingMirror;
                                    item.StatusMessage = "No throughput — switching...";
                                });
                                break;
                            }
                        }

                        await DelayQuietlyAsync(500, ct).ConfigureAwait(false);
                    }

                    // Shut down cleanly inside the try/finally so even cancellation/exceptions
                    // ALWAYS flush disk cache and terminate aria2c.exe before Dispose() runs.
                    await controller.GracefulShutdownAndWaitAsync(TimeSpan.FromSeconds(3.5)).ConfigureAwait(false);

                    if (ct.IsCancellationRequested) return;

                    if (finishedCleanly && IsDownloadComplete(item))
                    {
                        MarkCompleted(item, settings, ct);
                        return;
                    }

                    if (failedWithError)
                    {
                        var isNotFound = controller.DetectedNotFoundError
                            || string.Equals(rpcErrorCode, "22", StringComparison.Ordinal)
                            || (rpcErrorMessage?.Contains("404", StringComparison.OrdinalIgnoreCase) ?? false);

                        if (isNotFound)
                        {
                            notFoundCount++;
                            if (notFoundCount >= 3)
                            {
                                DispatchIfActive(() =>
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
                        var errDetail = string.IsNullOrEmpty(rpcErrorMessage)
                            ? $"code {rpcErrorCode ?? controller.ExitCode.ToString(CultureInfo.InvariantCulture)}"
                            : $"code {rpcErrorCode}: {rpcErrorMessage}";
                        DispatchIfActive(() => item.AppendLog($"Mirrors failed ({errDetail}) — switching."));

                        if (consecutiveFastFailures >= Math.Max(4, candidates.Count))
                        {
                            DispatchIfActive(() =>
                            {
                                item.Status = DownloadStatusKind.Failed;
                                item.FailureReason = "All sources failed";
                                item.StatusMessage = "All bypass proxies and CDN mirrors failed to respond.";
                            });
                            return;
                        }

                        DispatchIfActive(() =>
                        {
                            item.Status = DownloadStatusKind.SwitchingMirror;
                            item.StatusMessage = "Source unavailable — switching...";
                        });
                        await DelayQuietlyAsync(800, ct).ConfigureAwait(false);
                        continue;
                    }

                    consecutiveFastFailures = 0;
                }
                finally
                {
                    // Guaranteed cleanup even if an exception or cancellation interrupted RPC setup/polling.
                    await controller.GracefulShutdownAndWaitAsync(TimeSpan.FromSeconds(3.5)).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on pause/remove/exit.
        }
        finally
        {
            // Only remove our own run entry (avoid removing a newer run if replaced).
            if (_activeRuns.TryGetValue(item.Id, out var current) && current.RunId == run.RunId)
            {
                _activeRuns.TryRemove(item.Id, out _);
            }
            if (_stoppingRuns.TryGetValue(item.Id, out var stopping) && stopping.RunId == run.RunId)
            {
                _stoppingRuns.TryRemove(item.Id, out _);
            }
            run.Cts.Dispose();
            PumpQueue();
        }
    }

    private static List<DownloadCandidate> TakeCandidateBatch(
        IReadOnlyList<DownloadCandidate> candidates,
        ref int index,
        int count)
    {
        var batch = new List<DownloadCandidate>(count);
        for (var i = 0; i < count; i++)
        {
            batch.Add(candidates[index]);
            index = (index + 1) % candidates.Count;
        }
        return batch;
    }

    private static string ExtractShortHostLabel(string uriString)
    {
        if (Uri.TryCreate(uriString, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            var host = uri.Host;
            if (host.EndsWith(".pixeldrain.eu.cc", StringComparison.OrdinalIgnoreCase))
            {
                return host[..host.IndexOf('.')];
            }
            return host;
        }
        return "mirror";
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

    private void MarkCompleted(DownloadItem item, AppSettings settings, CancellationToken ct)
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
            if (ct.IsCancellationRequested || !item.IsActive) return;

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
