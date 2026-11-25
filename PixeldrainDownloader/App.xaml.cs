using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using PixeldrainDownloader.Core.Models;
using PixeldrainDownloader.Core.Services;
using PixeldrainDownloader.Helpers;
using PixeldrainDownloader.Views;

namespace PixeldrainDownloader;

public partial class App : Application
{
    public AppSettings Settings { get; private set; } = null!;
    public DownloadManager DownloadManager { get; private set; } = null!;
    public bool IsDarkMode { get; private set; } = true;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ApplyThemeResources(NativeInterop.IsSystemDarkMode());
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;

        Settings = new AppSettings();
        DownloadManager = new DownloadManager(
            dispatchToUi: action =>
            {
                if (Dispatcher.CheckAccess())
                {
                    action();
                }
                else
                {
                    Dispatcher.BeginInvoke(action);
                }
            },
            playCompletionSound: NativeInterop.PlayCompletionSound);

        var mainWindow = new MainWindow(Settings, DownloadManager);
        MainWindow = mainWindow;
        mainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        DownloadManager?.Dispose();
        base.OnExit(e);
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            Dispatcher.BeginInvoke(() =>
            {
                var dark = NativeInterop.IsSystemDarkMode();
                if (dark != IsDarkMode)
                {
                    ApplyThemeResources(dark);
                    foreach (Window window in Windows)
                    {
                        NativeInterop.ApplyWindowChromeTheme(window, dark);
                    }
                }
            });
        }
    }

    public void ApplyThemeResources(bool isDark)
    {
        IsDarkMode = isDark;
        if (isDark)
        {
            SetBrush("WindowBackgroundBrush", "#1C1C1F");
            SetBrush("HeaderBackgroundBrush", "#202024");
            SetBrush("SurfaceCardBrush", "#26262A");
            SetBrush("SurfaceCardHoverBrush", "#2C2C31");
            SetBrush("SurfaceInputBrush", "#1B1B1E");
            SetBrush("SurfaceDividerBrush", "#333338");
            SetBrush("CardBorderBrush", "#38383E");
            SetBrush("InputBorderBrush", "#424249");
            SetBrush("ButtonBackgroundBrush", "#35353B");
            SetBrush("ButtonHoverBrush", "#42424A");
            SetBrush("ButtonPressedBrush", "#2D2D33");
            SetBrush("ProgressTrackBrush", "#36363C");

            SetBrush("PrimaryTextBrush", "#F4F4F6");
            SetBrush("SecondaryTextBrush", "#A0A0AA");
            SetBrush("PlaceholderTextBrush", "#6F6F79");
            SetBrush("DisabledTextBrush", "#666670");

            SetBrush("AccentBrush", "#38BDF8");
            SetBrush("AccentHoverBrush", "#56C9FA");
            SetBrush("AccentPressedBrush", "#0EA5E9");
            SetBrush("AccentTextBrush", "#0A1924");
            SetBrush("AccentPillBackgroundBrush", "#2638BDF8");

            SetBrush("TealBrush", "#2DD4BF");
            SetBrush("TealPillBackgroundBrush", "#242DD4BF");
            SetBrush("SuccessBrush", "#34D399");
            SetBrush("WarningBrush", "#FBBF24");
            SetBrush("WarningBannerBackgroundBrush", "#22FBBF24");
            SetBrush("DangerBrush", "#F87171");
        }
        else
        {
            SetBrush("WindowBackgroundBrush", "#F3F3F5");
            SetBrush("HeaderBackgroundBrush", "#EAEAEF");
            SetBrush("SurfaceCardBrush", "#FFFFFF");
            SetBrush("SurfaceCardHoverBrush", "#F8F8FA");
            SetBrush("SurfaceInputBrush", "#FFFFFF");
            SetBrush("SurfaceDividerBrush", "#DFDFE5");
            SetBrush("CardBorderBrush", "#DCDCE2");
            SetBrush("InputBorderBrush", "#CBCBD3");
            SetBrush("ButtonBackgroundBrush", "#EFEFF3");
            SetBrush("ButtonHoverBrush", "#E4E4EA");
            SetBrush("ButtonPressedBrush", "#D8D8E0");
            SetBrush("ProgressTrackBrush", "#E4E4EA");

            SetBrush("PrimaryTextBrush", "#18181B");
            SetBrush("SecondaryTextBrush", "#62626B");
            SetBrush("PlaceholderTextBrush", "#8E8E98");
            SetBrush("DisabledTextBrush", "#9A9AA4");

            SetBrush("AccentBrush", "#0284C7");
            SetBrush("AccentHoverBrush", "#0369A1");
            SetBrush("AccentPressedBrush", "#075985");
            SetBrush("AccentTextBrush", "#FFFFFF");
            SetBrush("AccentPillBackgroundBrush", "#1C0284C7");

            SetBrush("TealBrush", "#0D9488");
            SetBrush("TealPillBackgroundBrush", "#1C0D9488");
            SetBrush("SuccessBrush", "#059669");
            SetBrush("WarningBrush", "#D97706");
            SetBrush("WarningBannerBackgroundBrush", "#1EF59E0B");
            SetBrush("DangerBrush", "#DC2626");
        }
    }

    private void SetBrush(string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Resources[key] = brush;
    }
}
