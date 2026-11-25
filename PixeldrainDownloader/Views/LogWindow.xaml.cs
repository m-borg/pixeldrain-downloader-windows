using System.Collections.Specialized;
using System.Windows;
using System.Windows.Input;
using PixeldrainDownloader.Core.Models;
using PixeldrainDownloader.Helpers;

namespace PixeldrainDownloader.Views;

public partial class LogWindow : Window
{
    private readonly DownloadItem _item;

    public LogWindow(DownloadItem item)
    {
        _item = item;
        InitializeComponent();

        Title = $"Log — {item.Filename}";
        SubtitleText.Text = item.Filename;

        SourceInitialized += (_, _) =>
        {
            if (Application.Current is App app)
            {
                NativeInterop.ApplyWindowChromeTheme(this, app.IsDarkMode);
            }
        };

        Loaded += (_, _) => RefreshLog();
        _item.LogLines.CollectionChanged += LogLines_CollectionChanged;
        Closed += (_, _) => _item.LogLines.CollectionChanged -= LogLines_CollectionChanged;
    }

    private void LogLines_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(RefreshLog);
    }

    private void RefreshLog()
    {
        if (_item.LogLines.Count == 0)
        {
            LogTextBox.Text = "Waiting for aria2c output...";
            return;
        }

        LogTextBox.Text = string.Join(Environment.NewLine, _item.LogLines);
        LogTextBox.ScrollToEnd();
    }

    private async void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, _item.LogLines));
            CopyButton.Content = "Copied";
            await Task.Delay(1200);
            CopyButton.Content = "Copy";
        }
        catch
        {
            // Ignore clipboard errors.
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }
}
