using System.Globalization;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using PixeldrainDownloader.Core.Models;
using PixeldrainDownloader.Core.Services;
using PixeldrainDownloader.Helpers;

namespace PixeldrainDownloader.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;

    public SettingsWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            if (Application.Current is App app)
            {
                NativeInterop.ApplyWindowChromeTheme(this, app.IsDarkMode);
            }
        };

        Loaded += SettingsWindow_Loaded;
    }

    private async void SettingsWindow_Loaded(object sender, RoutedEventArgs e)
    {
        SyncFromSettings();

        var aria2Text = await Task.Run(() =>
        {
            var bin = Aria2Locator.Locate();
            if (bin is null)
            {
                return "Not found — install via `winget install aria2.aria2`";
            }

            var source = bin.IsBundled ? "Bundled" : "System";
            var ver = Aria2Locator.GetVersionString(bin.Path) ?? "aria2c";
            return $"{source} ({ver})";
        });

        Aria2StatusText.Text = aria2Text;

        var cached = BypassProxyService.Shared.GetCachedProxies();
        ProxyStatusText.Text = cached.Count == 0 ? "Not cached yet" : $"{cached.Count} proxies";
    }

    private void SyncFromSettings()
    {
        FolderPathText.Text = _settings.DisplayDownloadDirectory;
        FolderPathText.ToolTip = _settings.DownloadDirectory;
        CompletionSoundToggle.IsChecked = _settings.PlayCompletionSound;
        UseBypassToggle.IsChecked = _settings.UseBypassProxies;
        MultiMirrorToggle.IsChecked = _settings.MultiMirrorEnabled;
        DisableIPv6Toggle.IsChecked = _settings.DisableIPv6;

        TotalConnectionsText.Text = $"{_settings.TotalConnections}";
        ConnectionsText.Text = $"{_settings.ConnectionsPerMirror}";
        MaxConcurrentText.Text = $"{_settings.MaxConcurrentDownloads}";
        DiskCacheText.Text = $"{_settings.DiskCacheMB} MB";

        MinSpeedText.Text = string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB/s", _settings.MinimumSpeedMBps);
        WarmupText.Text = $"{_settings.WarmupSeconds}s";
        CheckIntervalText.Text = $"{_settings.CheckIntervalSeconds}s";
    }

    private void ChooseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Default Download Folder",
            InitialDirectory = _settings.DownloadDirectory,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _settings.DownloadDirectory = dialog.FolderName;
            SyncFromSettings();
        }
    }

    private void CompletionSoundToggle_Click(object sender, RoutedEventArgs e)
        => _settings.PlayCompletionSound = CompletionSoundToggle.IsChecked == true;

    private void UseBypassToggle_Click(object sender, RoutedEventArgs e)
        => _settings.UseBypassProxies = UseBypassToggle.IsChecked == true;

    private void MultiMirrorToggle_Click(object sender, RoutedEventArgs e)
        => _settings.MultiMirrorEnabled = MultiMirrorToggle.IsChecked == true;

    private void DisableIPv6Toggle_Click(object sender, RoutedEventArgs e)
        => _settings.DisableIPv6 = DisableIPv6Toggle.IsChecked == true;

    private async void RefreshProxiesButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshProxiesButton.IsEnabled = false;
        RefreshProxiesButton.Content = "Refreshing…";
        try
        {
            var list = await BypassProxyService.Shared.LoadProxiesAsync(forceRefresh: true);
            ProxyStatusText.Text = list.Count == 0
                ? "Unavailable (will use CDN mirrors)"
                : $"{list.Count} proxies";
        }
        finally
        {
            RefreshProxiesButton.Content = "Refresh";
            RefreshProxiesButton.IsEnabled = true;
        }
    }

    private void TotalConnectionsDown_Click(object sender, RoutedEventArgs e)
    {
        _settings.TotalConnections -= 4;
        SyncFromSettings();
    }

    private void TotalConnectionsUp_Click(object sender, RoutedEventArgs e)
    {
        _settings.TotalConnections += 4;
        SyncFromSettings();
    }

    private void ConnectionsDown_Click(object sender, RoutedEventArgs e)
    {
        _settings.ConnectionsPerMirror -= 1;
        SyncFromSettings();
    }

    private void ConnectionsUp_Click(object sender, RoutedEventArgs e)
    {
        _settings.ConnectionsPerMirror += 1;
        SyncFromSettings();
    }

    private void MaxConcurrentDown_Click(object sender, RoutedEventArgs e)
    {
        _settings.MaxConcurrentDownloads -= 1;
        SyncFromSettings();
    }

    private void MaxConcurrentUp_Click(object sender, RoutedEventArgs e)
    {
        _settings.MaxConcurrentDownloads += 1;
        SyncFromSettings();
    }

    private void DiskCacheDown_Click(object sender, RoutedEventArgs e)
    {
        _settings.DiskCacheMB -= 16;
        SyncFromSettings();
    }

    private void DiskCacheUp_Click(object sender, RoutedEventArgs e)
    {
        _settings.DiskCacheMB += 16;
        SyncFromSettings();
    }

    private void MinSpeedDown_Click(object sender, RoutedEventArgs e)
    {
        _settings.MinimumSpeedMBps = Math.Round(_settings.MinimumSpeedMBps - 0.5, 1);
        SyncFromSettings();
    }

    private void MinSpeedUp_Click(object sender, RoutedEventArgs e)
    {
        _settings.MinimumSpeedMBps = Math.Round(_settings.MinimumSpeedMBps + 0.5, 1);
        SyncFromSettings();
    }

    private void WarmupDown_Click(object sender, RoutedEventArgs e)
    {
        _settings.WarmupSeconds -= 5;
        SyncFromSettings();
    }

    private void WarmupUp_Click(object sender, RoutedEventArgs e)
    {
        _settings.WarmupSeconds += 5;
        SyncFromSettings();
    }

    private void CheckIntervalDown_Click(object sender, RoutedEventArgs e)
    {
        _settings.CheckIntervalSeconds -= 1;
        SyncFromSettings();
    }

    private void CheckIntervalUp_Click(object sender, RoutedEventArgs e)
    {
        _settings.CheckIntervalSeconds += 1;
        SyncFromSettings();
    }

    private void ResetDefaultsButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.ResetDefaults();
        SyncFromSettings();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }
}
