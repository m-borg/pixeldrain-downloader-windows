using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace PixeldrainDownloader.Core.Models;

public enum DownloadStatusKind
{
    Queued,
    Downloading,
    SwitchingMirror,
    Paused,
    Completed,
    Failed
}

public static class DownloadStatusExtensions
{
    public static bool IsActive(this DownloadStatusKind status) =>
        status is DownloadStatusKind.Queued or DownloadStatusKind.Downloading or DownloadStatusKind.SwitchingMirror;
}

public sealed class DownloadItem : INotifyPropertyChanged
{
    private string _filename;
    private DownloadStatusKind _status = DownloadStatusKind.Queued;
    private string? _failureReason;
    private string? _activeSourceLabel;
    private bool _isUsingBypassProxy;
    private int _nextCandidateIndex;
    private string _statusMessage = "Queued";
    private double _speedMBps;
    private long _downloadedBytes;
    private long? _totalBytes;
    private double _parsedPercent;
    private string _etaText = string.Empty;
    private int _activeConnections;
    private bool _fileExistsOnDisk;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid Id { get; } = Guid.NewGuid();
    public DownloadTargetKind Target { get; }
    public string SourceUrl { get; }
    public string DestinationDirectory { get; }
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.Now;

    public ObservableCollection<string> LogLines { get; } = [];

    public string Filename
    {
        get => _filename;
        set
        {
            if (SetField(ref _filename, value))
            {
                OnPropertyChanged(nameof(DestinationFilePath));
                OnPropertyChanged(nameof(ControlFilePath));
                RefreshFileExists();
            }
        }
    }

    public DownloadStatusKind Status
    {
        get => _status;
        set
        {
            if (SetField(ref _status, value))
            {
                OnPropertyChanged(nameof(IsActive));
                OnPropertyChanged(nameof(CanResume));
                OnPropertyChanged(nameof(IsCompleted));
                OnPropertyChanged(nameof(ShowProgressBar));
                OnPropertyChanged(nameof(HasActiveSourceBadge));
                OnPropertyChanged(nameof(ProgressFraction));
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(SizeSummary));
                OnPropertyChanged(nameof(HasSizeSummary));
                RefreshFileExists();
            }
        }
    }

    public string? FailureReason
    {
        get => _failureReason;
        set => SetField(ref _failureReason, value);
    }

    public string? ActiveSourceLabel
    {
        get => _activeSourceLabel;
        set
        {
            if (SetField(ref _activeSourceLabel, value))
            {
                OnPropertyChanged(nameof(SourceBadgeText));
                OnPropertyChanged(nameof(HasActiveSourceBadge));
            }
        }
    }

    public bool IsUsingBypassProxy
    {
        get => _isUsingBypassProxy;
        set
        {
            if (SetField(ref _isUsingBypassProxy, value))
            {
                OnPropertyChanged(nameof(SourceBadgeText));
            }
        }
    }

    public int NextCandidateIndex
    {
        get => _nextCandidateIndex;
        set => SetField(ref _nextCandidateIndex, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetField(ref _statusMessage, value);
    }

    public double SpeedMBps
    {
        get => _speedMBps;
        set => SetField(ref _speedMBps, value);
    }

    public long DownloadedBytes
    {
        get => _downloadedBytes;
        set
        {
            if (SetField(ref _downloadedBytes, value))
            {
                OnPropertyChanged(nameof(ProgressFraction));
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(SizeSummary));
                OnPropertyChanged(nameof(HasSizeSummary));
                if (!_fileExistsOnDisk && value > 0)
                {
                    RefreshFileExists();
                }
            }
        }
    }

    public long? TotalBytes
    {
        get => _totalBytes;
        set
        {
            if (SetField(ref _totalBytes, value))
            {
                OnPropertyChanged(nameof(ProgressFraction));
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(SizeSummary));
                OnPropertyChanged(nameof(HasSizeSummary));
            }
        }
    }

    public double ParsedPercent
    {
        get => _parsedPercent;
        set
        {
            if (SetField(ref _parsedPercent, value))
            {
                OnPropertyChanged(nameof(ProgressFraction));
                OnPropertyChanged(nameof(ProgressPercent));
                OnPropertyChanged(nameof(SizeSummary));
                OnPropertyChanged(nameof(HasSizeSummary));
            }
        }
    }

    public string EtaText
    {
        get => _etaText;
        set => SetField(ref _etaText, value);
    }

    public int ActiveConnections
    {
        get => _activeConnections;
        set => SetField(ref _activeConnections, value);
    }

    public bool FileExistsOnDisk
    {
        get => _fileExistsOnDisk;
        private set => SetField(ref _fileExistsOnDisk, value);
    }

    public string DestinationFilePath => Path.Combine(DestinationDirectory, _filename);
    public string ControlFilePath => Path.Combine(DestinationDirectory, _filename + ".aria2");

    public bool IsActive => _status.IsActive();
    public bool CanResume => !IsActive && _status != DownloadStatusKind.Completed;
    public bool IsCompleted => _status == DownloadStatusKind.Completed;
    public bool ShowProgressBar => _status != DownloadStatusKind.Completed;

    public bool HasActiveSourceBadge => !string.IsNullOrEmpty(_activeSourceLabel) && IsActive;

    public string SourceBadgeText => string.IsNullOrEmpty(_activeSourceLabel)
        ? string.Empty
        : (_isUsingBypassProxy ? $"bypass: {_activeSourceLabel}" : _activeSourceLabel);

    public double ProgressFraction
    {
        get
        {
            if (_status == DownloadStatusKind.Completed) return 1.0;
            if (_totalBytes is > 0)
            {
                return Math.Clamp((double)_downloadedBytes / _totalBytes.Value, 0.0, 1.0);
            }
            return Math.Clamp(_parsedPercent / 100.0, 0.0, 1.0);
        }
    }

    public double ProgressPercent => ProgressFraction * 100.0;

    public string SizeSummary
    {
        get
        {
            if (_status == DownloadStatusKind.Completed && _totalBytes is > 0)
            {
                return FormatBytes(_totalBytes.Value);
            }
            if (_totalBytes is > 0)
            {
                var pct = (int)Math.Floor(ProgressFraction * 100.0);
                if (_status != DownloadStatusKind.Completed && pct >= 100) pct = 99;
                return $"{FormatBytes(_downloadedBytes)} / {FormatBytes(_totalBytes.Value)} ({pct}%)";
            }
            if (_downloadedBytes > 0)
            {
                return FormatBytes(_downloadedBytes);
            }
            return string.Empty;
        }
    }

    public bool HasSizeSummary => !string.IsNullOrEmpty(SizeSummary);

    public DownloadItem(
        DownloadTargetKind target,
        string sourceUrl,
        string filename,
        string destinationDirectory,
        long? totalBytes = null)
    {
        Target = target;
        SourceUrl = sourceUrl;
        _filename = filename;
        DestinationDirectory = destinationDirectory;
        _totalBytes = totalBytes;
        RefreshFileExists();
    }

    public void RefreshFileExists()
    {
        FileExistsOnDisk = File.Exists(DestinationFilePath);
    }

    public void AppendLog(string line)
    {
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        LogLines.Add(trimmed);
        while (LogLines.Count > 400)
        {
            LogLines.RemoveAt(0);
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1_000) return $"{bytes} B";

        string[] units = ["KB", "MB", "GB", "TB"];
        double value = bytes;
        var unitIndex = -1;
        while (value >= 1_000.0 && unitIndex < units.Length - 1)
        {
            value /= 1_000.0;
            unitIndex++;
        }

        var format = unitIndex >= 2 ? "0.##" : "0.#";
        return $"{value.ToString(format, CultureInfo.CurrentCulture)} {units[unitIndex]}";
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
