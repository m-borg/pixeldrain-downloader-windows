using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using PixeldrainDownloader.Core.Models;
using PixeldrainDownloader.Core.Services;
using PixeldrainDownloader.Helpers;

namespace PixeldrainDownloader.Views;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly DownloadManager _downloadManager;
    private readonly Dictionary<Guid, LogWindow> _openLogWindows = new();

    private PixeldrainLink? _parsedLink;
    private string? _parseError;
    private bool _isFetchingInfo;
    private ResolvedPixeldrainPackage? _resolvedPackage;
    private bool _userEditedFilename;
    private bool _suppressTextEvents;
    private bool _aria2Available;
    private uint _lastAutoPastedClipboardSeq;
    private CancellationTokenSource? _lookupCts;

    public ICommand OpenSettingsCommand { get; }

    public MainWindow(AppSettings settings, DownloadManager downloadManager)
    {
        _settings = settings;
        _downloadManager = downloadManager;

        OpenSettingsCommand = new RelayCommand(OpenSettings);

        InitializeComponent();
        DataContext = this;

        DownloadsItemsControl.ItemsSource = _downloadManager.Items;
        _downloadManager.Items.CollectionChanged += Downloads_CollectionChanged;
        _settings.PropertyChanged += Settings_PropertyChanged;

        SourceInitialized += (_, _) =>
        {
            if (Application.Current is App app)
            {
                NativeInterop.ApplyWindowChromeTheme(this, app.IsDarkMode);
            }
        };

        Loaded += MainWindow_Loaded;
        Activated += MainWindow_Activated;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _aria2Available = Aria2Locator.Locate() is not null;
        Aria2WarningBanner.Visibility = _aria2Available ? Visibility.Collapsed : Visibility.Visible;

        SyncSettingsToUi();
        UpdateDownloadsListVisibility();
        UpdateComposerUi();
        AutoPasteClipboardIfPixeldrainLink();
    }

    private void MainWindow_Activated(object? sender, EventArgs e)
    {
        AutoPasteClipboardIfPixeldrainLink();
    }

    private void Settings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(SyncSettingsToUi);
    }

    private void SyncSettingsToUi()
    {
        SaveToPathText.Text = _settings.DisplayDownloadDirectory;
        SaveToPathText.ToolTip = _settings.DownloadDirectory;
        AutoBypassBadge.Visibility = _settings.UseBypassProxies ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Downloads_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
        {
            foreach (DownloadItem item in e.NewItems)
            {
                item.PropertyChanged += DownloadItem_PropertyChanged;
            }
        }

        if (e.OldItems is not null)
        {
            foreach (DownloadItem item in e.OldItems)
            {
                item.PropertyChanged -= DownloadItem_PropertyChanged;
                if (_openLogWindows.Remove(item.Id, out var win))
                {
                    win.Close();
                }
            }
        }

        UpdateDownloadsListVisibility();
    }

    private void DownloadItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadItem.Status))
        {
            UpdateClearCompletedVisibility();
        }
    }

    private void UpdateDownloadsListVisibility()
    {
        var hasItems = _downloadManager.Items.Count > 0;
        EmptyStatePanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;
        DownloadsScrollViewer.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        UpdateClearCompletedVisibility();
    }

    private void UpdateClearCompletedVisibility()
    {
        var hasCompleted = _downloadManager.Items.Any(i => i.Status == DownloadStatusKind.Completed);
        ClearCompletedButton.Visibility = hasCompleted ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool IsMultiFilePackage =>
        _resolvedPackage is not null
        && (_resolvedPackage.Entries.Count > 1 || (_resolvedPackage.Entries.Count == 0 && _resolvedPackage.ZipEntry is not null));

    private bool IsZipMode => ZipModeRadio.IsChecked == true;

    private bool ShowMultiFileComposer =>
        IsMultiFilePackage && _resolvedPackage is { Entries.Count: > 0 };

    private bool CanStartDownload
    {
        get
        {
            if (_parsedLink is null || !_aria2Available) return false;
            if (IsMultiFilePackage && !IsZipMode)
            {
                if (_resolvedPackage is { Entries.Count: > 0 }) return true;
                return _resolvedPackage?.ZipEntry is not null;
            }

            var name = ShowMultiFileComposer ? ZipNameTextBox.Text : FilenameTextBox.Text;
            return !string.IsNullOrWhiteSpace(name);
        }
    }

    private void UrlTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextEvents) return;

        var rawValue = UrlTextBox.Text;
        ClearUrlButton.Visibility = string.IsNullOrEmpty(rawValue) ? Visibility.Collapsed : Visibility.Visible;
        HandleUrlChange(rawValue);
    }

    private void FilenameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextEvents) return;
        _userEditedFilename = !string.IsNullOrWhiteSpace(FilenameTextBox.Text);
        UpdateDownloadButtonsState();
    }

    private void ZipNameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextEvents) return;
        _userEditedFilename = !string.IsNullOrWhiteSpace(ZipNameTextBox.Text);
        UpdateDownloadButtonsState();
    }

    private void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && CanStartDownload)
        {
            e.Handled = true;
            StartDownload();
        }
    }

    private void MultiFileMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        if (!_userEditedFilename && _resolvedPackage is not null)
        {
            if (IsZipMode && _resolvedPackage.ZipEntry is not null)
            {
                SetFilenameInputs(_resolvedPackage.ZipEntry.Filename);
            }
            else
            {
                SetFilenameInputs(_resolvedPackage.Title);
            }
        }

        UpdateComposerUi();
    }

    private void HandleUrlChange(string rawValue)
    {
        _lookupCts?.Cancel();
        _lookupCts?.Dispose();
        _lookupCts = null;
        _resolvedPackage = null;

        var (link, error) = PixeldrainLink.Parse(rawValue);
        if (link is not null && error == PixeldrainLinkError.None)
        {
            var changed = !Equals(_parsedLink, link);
            _parsedLink = link;
            _parseError = null;
            if (changed)
            {
                _userEditedFilename = false;
                IndividualModeRadio.IsChecked = true;
                _ = FetchMetadataAsync(link);
            }
        }
        else
        {
            _parsedLink = null;
            _parseError = error == PixeldrainLinkError.Empty ? null : error.GetDescription();
            _isFetchingInfo = false;
        }

        UpdateComposerUi();
    }

    private async Task FetchMetadataAsync(PixeldrainLink expectedLink)
    {
        _isFetchingInfo = true;
        UpdateComposerUi();

        var cts = new CancellationTokenSource();
        _lookupCts = cts;
        var ct = cts.Token;

        try
        {
            if (_settings.UseBypassProxies)
            {
                _ = BypassProxyService.Shared.LoadProxiesAsync(cancellationToken: ct);
            }

            var pkg = await PixeldrainApi.ResolveAsync(expectedLink, ct);
            if (ct.IsCancellationRequested || !Equals(_parsedLink, expectedLink))
            {
                return;
            }

            _isFetchingInfo = false;
            _resolvedPackage = pkg;

            if (pkg is not null)
            {
                if (!_userEditedFilename)
                {
                    if (pkg.Entries.Count == 1)
                    {
                        SetFilenameInputs(pkg.Entries[0].Filename);
                    }
                    else if (pkg.Entries.Count == 0 && pkg.ZipEntry is not null)
                    {
                        SetFilenameInputs(pkg.ZipEntry.Filename);
                    }
                    else
                    {
                        SetFilenameInputs(pkg.Title);
                    }
                }
            }
            else if (string.IsNullOrWhiteSpace(FilenameTextBox.Text))
            {
                SetFilenameInputs(expectedLink.FileId);
            }

            UpdateComposerUi();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer URL edit.
        }
    }

    private void SetFilenameInputs(string text)
    {
        _suppressTextEvents = true;
        try
        {
            FilenameTextBox.Text = text;
            ZipNameTextBox.Text = text;
        }
        finally
        {
            _suppressTextEvents = false;
        }
    }

    private void UpdateComposerUi()
    {
        UpdateLinkStatusBadge();

        var showMulti = IsMultiFilePackage && _resolvedPackage is { Entries.Count: > 0 };
        SingleFileComposer.Visibility = showMulti ? Visibility.Collapsed : Visibility.Visible;
        MultiFileComposer.Visibility = showMulti ? Visibility.Visible : Visibility.Collapsed;

        if (showMulti && _resolvedPackage is not null)
        {
            ZipNameRow.Visibility = IsZipMode ? Visibility.Visible : Visibility.Collapsed;
            MultiDownloadButtonLabel.Text = IsZipMode
                ? "Download ZIP"
                : $"Download All ({_resolvedPackage.Entries.Count})";
        }

        UpdateDownloadButtonsState();
    }

    private void UpdateDownloadButtonsState()
    {
        var enabled = CanStartDownload;
        SingleDownloadButton.IsEnabled = enabled;
        MultiDownloadButton.IsEnabled = enabled;
    }

    private void UpdateLinkStatusBadge()
    {
        if (_parsedLink is not null)
        {
            LinkStatusPanel.Visibility = Visibility.Visible;
            if (_isFetchingInfo)
            {
                LinkStatusIcon.Text = "\uE895";
                LinkStatusIcon.Foreground = (Brush)FindResource("SecondaryTextBrush");
                LinkStatusText.Foreground = (Brush)FindResource("SecondaryTextBrush");
                LinkStatusText.Text = $"Resolving {_parsedLink.Kind.TypeLabel.ToLowerInvariant()}…";
            }
            else
            {
                LinkStatusIcon.Text = "\uE73E";
                LinkStatusIcon.Foreground = (Brush)FindResource("SuccessBrush");
                LinkStatusText.Foreground = (Brush)FindResource("SecondaryTextBrush");

                var summary = $"{_parsedLink.Kind.TypeLabel}: {_parsedLink.FileId}";
                if (_resolvedPackage is not null)
                {
                    if (_resolvedPackage.Entries.Count > 1)
                    {
                        var totalSize = _resolvedPackage.Entries
                            .Where(e => e.Size.HasValue)
                            .Sum(e => e.Size!.Value);
                        summary += totalSize > 0
                            ? $" • {_resolvedPackage.Entries.Count} files ({DownloadItem.FormatBytes(totalSize)})"
                            : $" • {_resolvedPackage.Entries.Count} files";
                    }
                    else if (_resolvedPackage.Entries.Count == 1 && _resolvedPackage.Entries[0].Size is > 0)
                    {
                        summary += $" • {DownloadItem.FormatBytes(_resolvedPackage.Entries[0].Size!.Value)}";
                    }
                }
                LinkStatusText.Text = summary;
            }
        }
        else if (!string.IsNullOrEmpty(_parseError) && !string.IsNullOrWhiteSpace(UrlTextBox.Text))
        {
            LinkStatusPanel.Visibility = Visibility.Visible;
            LinkStatusIcon.Text = "\uEA39";
            LinkStatusIcon.Foreground = (Brush)FindResource("DangerBrush");
            LinkStatusText.Foreground = (Brush)FindResource("DangerBrush");
            LinkStatusText.Text = _parseError;
        }
        else
        {
            LinkStatusPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void PasteButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Clipboard.ContainsText()) return;
            var text = Clipboard.GetText()?.Trim();
            if (string.IsNullOrEmpty(text)) return;
            _lastAutoPastedClipboardSeq = NativeInterop.GetClipboardSequence();
            UrlTextBox.Text = text;
        }
        catch
        {
            // Clipboard may be locked temporarily by another application.
        }
    }

    private void AutoPasteClipboardIfPixeldrainLink()
    {
        var currentSeq = NativeInterop.GetClipboardSequence();
        if (currentSeq != 0 && currentSeq == _lastAutoPastedClipboardSeq) return;
        if (!string.IsNullOrWhiteSpace(UrlTextBox.Text)) return;

        try
        {
            if (!Clipboard.ContainsText()) return;
            var text = Clipboard.GetText();
            var candidate = PixeldrainLink.ParseClipboardCandidate(text);
            if (candidate is null) return;

            _lastAutoPastedClipboardSeq = currentSeq;
            UrlTextBox.Text = candidate.OriginalUrl;
        }
        catch
        {
            // Ignore transient clipboard access errors.
        }
    }

    private void ClearUrlButton_Click(object sender, RoutedEventArgs e) => ResetComposer();

    private void StartDownloadButton_Click(object sender, RoutedEventArgs e) => StartDownload();

    private void StartDownload()
    {
        if (_parsedLink is null) return;
        var link = _parsedLink;

        if (_resolvedPackage is not null)
        {
            var pkg = _resolvedPackage;
            if (IsMultiFilePackage)
            {
                if (!IsZipMode && pkg.Entries.Count > 0)
                {
                    _downloadManager.StartDownloads(
                        pkg.Entries,
                        link.OriginalUrl,
                        _settings.DownloadDirectory,
                        _settings);
                    ResetComposer();
                    return;
                }

                if (pkg.ZipEntry is not null)
                {
                    var chosen = (ShowMultiFileComposer ? ZipNameTextBox.Text : FilenameTextBox.Text).Trim();
                    var finalName = string.IsNullOrEmpty(chosen) ? pkg.ZipEntry.Filename : chosen;
                    _downloadManager.StartDownload(
                        pkg.ZipEntry.Target,
                        link.OriginalUrl,
                        finalName,
                        _settings.DownloadDirectory,
                        pkg.ZipEntry.Size,
                        _settings);
                    ResetComposer();
                    return;
                }
            }
            else if (pkg.Entries.Count > 0)
            {
                var single = pkg.Entries[0];
                var chosen = FilenameTextBox.Text.Trim();
                var finalName = string.IsNullOrEmpty(chosen) ? single.Filename : chosen;
                _downloadManager.StartDownload(
                    single.Target,
                    link.OriginalUrl,
                    finalName,
                    _settings.DownloadDirectory,
                    single.Size,
                    _settings);
                ResetComposer();
                return;
            }
        }

        // Fallback if metadata resolution hasn't completed yet
        var trimmedName = FilenameTextBox.Text.Trim();
        DownloadTargetKind target = link.Kind switch
        {
            PixeldrainLinkKind.File f => new DownloadTargetKind.File(f.Id),
            PixeldrainLinkKind.List l => new DownloadTargetKind.ListZip(l.Id),
            PixeldrainLinkKind.Directory d => new DownloadTargetKind.DirectoryZip(d.Id),
            _ => new DownloadTargetKind.File(link.FileId)
        };

        _downloadManager.StartDownload(
            target,
            link.OriginalUrl,
            string.IsNullOrEmpty(trimmedName) ? link.FileId : trimmedName,
            _settings.DownloadDirectory,
            knownSize: null,
            _settings);

        ResetComposer();
    }

    private void ResetComposer()
    {
        _lookupCts?.Cancel();
        _lookupCts?.Dispose();
        _lookupCts = null;

        _suppressTextEvents = true;
        try
        {
            UrlTextBox.Text = string.Empty;
            FilenameTextBox.Text = string.Empty;
            ZipNameTextBox.Text = string.Empty;
        }
        finally
        {
            _suppressTextEvents = false;
        }

        ClearUrlButton.Visibility = Visibility.Collapsed;
        _userEditedFilename = false;
        _parsedLink = null;
        _parseError = null;
        _resolvedPackage = null;
        _isFetchingInfo = false;
        IndividualModeRadio.IsChecked = true;
        UpdateComposerUi();
    }

    private void ChooseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Download Folder",
            InitialDirectory = _settings.DownloadDirectory,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            _settings.DownloadDirectory = dialog.FolderName;
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        => NativeInterop.OpenFolderInExplorer(_settings.DownloadDirectory);

    private void ClearCompletedButton_Click(object sender, RoutedEventArgs e)
        => _downloadManager.ClearCompleted();

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings()
    {
        var dialog = new SettingsWindow(_settings)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void PauseDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItem item })
        {
            _downloadManager.Pause(item);
        }
    }

    private void ResumeDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItem item })
        {
            _downloadManager.Resume(item, _settings);
        }
    }

    private void RevealDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItem item })
        {
            NativeInterop.RevealInExplorer(item.DestinationFilePath);
        }
    }

    private void ViewLogButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DownloadItem item }) return;

        if (_openLogWindows.TryGetValue(item.Id, out var existing))
        {
            existing.Activate();
            return;
        }

        var logWindow = new LogWindow(item)
        {
            Owner = this
        };
        logWindow.Closed += (_, _) => _openLogWindows.Remove(item.Id);
        _openLogWindows[item.Id] = logWindow;
        logWindow.Show();
    }

    private void RemoveDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadItem item })
        {
            _downloadManager.Remove(item);
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.UnicodeText) || e.Data.GetDataPresent(DataFormats.Text))
        {
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        string? dropped = null;
        if (e.Data.GetDataPresent(DataFormats.UnicodeText))
        {
            dropped = e.Data.GetData(DataFormats.UnicodeText) as string;
        }
        else if (e.Data.GetDataPresent(DataFormats.Text))
        {
            dropped = e.Data.GetData(DataFormats.Text) as string;
        }

        if (!string.IsNullOrWhiteSpace(dropped))
        {
            UrlTextBox.Text = dropped.Trim();
            Activate();
        }
    }

    private sealed class RelayCommand(Action execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => execute();
    }
}
