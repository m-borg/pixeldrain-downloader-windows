using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PixeldrainDownloader.Core.Models;

public sealed class AppSettings : INotifyPropertyChanged
{
    private readonly string _settingsFilePath;
    private bool _suppressSave;

    private string _downloadDirectory = DefaultDownloadDirectory;
    private double _minimumSpeedMBps = 3.0;
    private int _warmupSeconds = 20;
    private int _checkIntervalSeconds = 6;
    private int _connectionsPerMirror = 16;
    private int _totalConnections = 24;
    private int _maxConcurrentDownloads = 3;
    private int _diskCacheMB = 64;
    private bool _multiMirrorEnabled = true;
    private bool _disableIPv6 = true;
    private bool _playCompletionSound = true;
    private bool _useBypassProxies = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int MaxMirrors => 48;

    public static string AppDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PixeldrainDownloader");

    public static string DefaultDownloadDirectory
    {
        get
        {
            var downloads = GetWindowsDownloadsFolder()
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return Path.Combine(downloads, "files");
        }
    }

    public string DownloadDirectory
    {
        get => _downloadDirectory;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (SetField(ref _downloadDirectory, value))
            {
                OnPropertyChanged(nameof(DisplayDownloadDirectory));
                Save();
            }
        }
    }

    public string DisplayDownloadDirectory => AbbreviatePath(_downloadDirectory);

    public double MinimumSpeedMBps
    {
        get => _minimumSpeedMBps;
        set
        {
            var clamped = Math.Round(Math.Clamp(value, 0.5, 50.0), 1);
            if (SetField(ref _minimumSpeedMBps, clamped))
            {
                Save();
            }
        }
    }

    public int WarmupSeconds
    {
        get => _warmupSeconds;
        set
        {
            var clamped = Math.Clamp(value, 5, 60);
            if (SetField(ref _warmupSeconds, clamped))
            {
                Save();
            }
        }
    }

    public int CheckIntervalSeconds
    {
        get => _checkIntervalSeconds;
        set
        {
            var clamped = Math.Clamp(value, 3, 20);
            if (SetField(ref _checkIntervalSeconds, clamped))
            {
                Save();
            }
        }
    }

    public int ConnectionsPerMirror
    {
        get => _connectionsPerMirror;
        set
        {
            var clamped = Math.Clamp(value, 1, 16);
            if (SetField(ref _connectionsPerMirror, clamped))
            {
                Save();
            }
        }
    }

    public int TotalConnections
    {
        get => _totalConnections;
        set
        {
            var clamped = Math.Clamp(value, 4, 32);
            if (SetField(ref _totalConnections, clamped))
            {
                Save();
            }
        }
    }

    public int MaxConcurrentDownloads
    {
        get => _maxConcurrentDownloads;
        set
        {
            var clamped = Math.Clamp(value, 1, 8);
            if (SetField(ref _maxConcurrentDownloads, clamped))
            {
                Save();
            }
        }
    }

    public int DiskCacheMB
    {
        get => _diskCacheMB;
        set
        {
            var clamped = Math.Clamp(value, 16, 256);
            if (SetField(ref _diskCacheMB, clamped))
            {
                Save();
            }
        }
    }

    public bool MultiMirrorEnabled
    {
        get => _multiMirrorEnabled;
        set
        {
            if (SetField(ref _multiMirrorEnabled, value))
            {
                Save();
            }
        }
    }

    public bool DisableIPv6
    {
        get => _disableIPv6;
        set
        {
            if (SetField(ref _disableIPv6, value))
            {
                Save();
            }
        }
    }

    public bool PlayCompletionSound
    {
        get => _playCompletionSound;
        set
        {
            if (SetField(ref _playCompletionSound, value))
            {
                Save();
            }
        }
    }

    public bool UseBypassProxies
    {
        get => _useBypassProxies;
        set
        {
            if (SetField(ref _useBypassProxies, value))
            {
                Save();
            }
        }
    }

    public AppSettings(string? settingsFilePath = null)
    {
        _settingsFilePath = settingsFilePath ?? Path.Combine(AppDataDirectory, "settings.json");
        Load();
    }

    public void ResetDefaults()
    {
        _suppressSave = true;
        try
        {
            DownloadDirectory = DefaultDownloadDirectory;
            MinimumSpeedMBps = 3.0;
            WarmupSeconds = 20;
            CheckIntervalSeconds = 6;
            ConnectionsPerMirror = 16;
            TotalConnections = 24;
            MaxConcurrentDownloads = 3;
            DiskCacheMB = 64;
            MultiMirrorEnabled = true;
            DisableIPv6 = true;
            PlayCompletionSound = true;
            UseBypassProxies = true;
        }
        finally
        {
            _suppressSave = false;
        }
        Save();
    }

    public static string AbbreviatePath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(userProfile)
            && path.StartsWith(userProfile, StringComparison.OrdinalIgnoreCase))
        {
            var rest = path[userProfile.Length..];
            if (string.IsNullOrEmpty(rest) || rest[0] is '\\' or '/')
            {
                return "~" + rest;
            }
        }
        return path;
    }

    private void Load()
    {
        _suppressSave = true;
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                return;
            }

            var json = File.ReadAllText(_settingsFilePath);
            var dto = JsonSerializer.Deserialize<SettingsDto>(json);
            if (dto is null) return;

            if (!string.IsNullOrWhiteSpace(dto.DownloadDirectory))
            {
                _downloadDirectory = dto.DownloadDirectory;
            }
            if (dto.MinimumSpeedMBps.HasValue)
            {
                _minimumSpeedMBps = Math.Round(Math.Clamp(dto.MinimumSpeedMBps.Value, 0.5, 50.0), 1);
            }
            if (dto.WarmupSeconds.HasValue)
            {
                _warmupSeconds = Math.Clamp(dto.WarmupSeconds.Value, 5, 60);
            }
            if (dto.CheckIntervalSeconds.HasValue)
            {
                _checkIntervalSeconds = Math.Clamp(dto.CheckIntervalSeconds.Value, 3, 20);
            }
            if (dto.ConnectionsPerMirror.HasValue)
            {
                _connectionsPerMirror = Math.Clamp(dto.ConnectionsPerMirror.Value, 1, 16);
            }
            if (dto.TotalConnections.HasValue)
            {
                _totalConnections = Math.Clamp(dto.TotalConnections.Value, 4, 32);
            }
            if (dto.MaxConcurrentDownloads.HasValue)
            {
                _maxConcurrentDownloads = Math.Clamp(dto.MaxConcurrentDownloads.Value, 1, 8);
            }
            if (dto.DiskCacheMB.HasValue)
            {
                _diskCacheMB = Math.Clamp(dto.DiskCacheMB.Value, 16, 256);
            }
            if (dto.MultiMirrorEnabled.HasValue)
            {
                _multiMirrorEnabled = dto.MultiMirrorEnabled.Value;
            }
            if (dto.DisableIPv6.HasValue)
            {
                _disableIPv6 = dto.DisableIPv6.Value;
            }
            if (dto.PlayCompletionSound.HasValue)
            {
                _playCompletionSound = dto.PlayCompletionSound.Value;
            }
            if (dto.UseBypassProxies.HasValue)
            {
                _useBypassProxies = dto.UseBypassProxies.Value;
            }
        }
        catch
        {
            // Keep defaults on malformed/unreadable settings file.
        }
        finally
        {
            _suppressSave = false;
        }
    }

    private void Save()
    {
        if (_suppressSave) return;
        try
        {
            var dir = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var dto = new SettingsDto
            {
                DownloadDirectory = _downloadDirectory,
                MinimumSpeedMBps = _minimumSpeedMBps,
                WarmupSeconds = _warmupSeconds,
                CheckIntervalSeconds = _checkIntervalSeconds,
                ConnectionsPerMirror = _connectionsPerMirror,
                TotalConnections = _totalConnections,
                MaxConcurrentDownloads = _maxConcurrentDownloads,
                DiskCacheMB = _diskCacheMB,
                MultiMirrorEnabled = _multiMirrorEnabled,
                DisableIPv6 = _disableIPv6,
                PlayCompletionSound = _playCompletionSound,
                UseBypassProxies = _useBypassProxies
            };

            var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_settingsFilePath, json);
        }
        catch
        {
            // Ignore transient IO failures.
        }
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

    private static string? GetWindowsDownloadsFolder()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var downloadsGuid = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            var hr = SHGetKnownFolderPath(ref downloadsGuid, 0, IntPtr.Zero, out var pszPath);
            if (hr == 0 && pszPath != IntPtr.Zero)
            {
                try
                {
                    return Marshal.PtrToStringUni(pszPath);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pszPath);
                }
            }
        }
        catch
        {
            // Fall back to UserProfile\Downloads.
        }

        return null;
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    private sealed class SettingsDto
    {
        public string? DownloadDirectory { get; set; }
        public double? MinimumSpeedMBps { get; set; }
        public int? WarmupSeconds { get; set; }
        public int? CheckIntervalSeconds { get; set; }
        public int? ConnectionsPerMirror { get; set; }
        public int? TotalConnections { get; set; }
        public int? MaxConcurrentDownloads { get; set; }
        public int? DiskCacheMB { get; set; }
        public bool? MultiMirrorEnabled { get; set; }
        public bool? DisableIPv6 { get; set; }
        public bool? PlayCompletionSound { get; set; }
        public bool? UseBypassProxies { get; set; }
    }
}
