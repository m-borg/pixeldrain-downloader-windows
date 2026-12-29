using System.Collections.Specialized;
using System.Windows;
using System.Windows.Input;
using PixeldrainDownloader.Core.Models;
using PixeldrainDownloader.Helpers;

namespace PixeldrainDownloader.Views;

public partial class LogWindow : Window
{
    private readonly DownloadItem _item;
    private bool _hasPopulated;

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

        Loaded += (_, _) => RebuildFullLog();
        _item.LogLines.CollectionChanged += LogLines_CollectionChanged;
        Closed += (_, _) => _item.LogLines.CollectionChanged -= LogLines_CollectionChanged;
    }

    private void LogLines_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is not null && _hasPopulated)
            {
                foreach (var added in e.NewItems)
                {
                    if (added is string line)
                    {
                        if (LogTextBox.Text.Length > 0)
                        {
                            LogTextBox.AppendText(Environment.NewLine);
                        }
                        LogTextBox.AppendText(line);
                    }
                }
                LogTextBox.ScrollToEnd();
                return;
            }

            if (e.Action == NotifyCollectionChangedAction.Remove && _hasPopulated && e.OldStartingIndex == 0 && e.OldItems is not null)
            {
                // Drop trimmed oldest lines in place instead of rebuilding the entire buffer.
                var text = LogTextBox.Text;
                var removeCount = e.OldItems.Count;
                var idx = 0;
                for (var i = 0; i < removeCount; i++)
                {
                    var nl = text.IndexOf(Environment.NewLine, idx, StringComparison.Ordinal);
                    if (nl < 0)
                    {
                        RebuildFullLog();
                        return;
                    }
                    idx = nl + Environment.NewLine.Length;
                }
                LogTextBox.Text = text[idx..];
                LogTextBox.ScrollToEnd();
                return;
            }

            RebuildFullLog();
        });
    }

    private void RebuildFullLog()
    {
        if (_item.LogLines.Count == 0)
        {
            _hasPopulated = false;
            LogTextBox.Text = "Waiting for aria2c output...";
            return;
        }

        _hasPopulated = true;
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
