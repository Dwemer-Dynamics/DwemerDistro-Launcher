using System.Text;
using System.Windows;
using DwemerDistro.Launcher.Wpf.Services;

namespace DwemerDistro.Launcher.Wpf.Views;

/// <summary>
/// Follows a distro log in the launcher instead of a tail -f terminal. The tail runs hidden under the root job
/// supervisor, so closing the window also stops it inside the distro. It keeps the newest lines only.
/// </summary>
public partial class LogViewerWindow : Window
{
    private const int MaxLines = 2000;
    /// <summary>The process name every viewer's tail runs under, so shutdown can stop the ones still open.</summary>
    internal const string TailProcessName = "dwemerdistro-logviewer";
    private static int s_openCount;
    private readonly Queue<string> _lines = new();
    private readonly CancellationTokenSource _cancellation = new();
    private bool _flushQueued;

    private LogViewerWindow(string title, string source)
    {
        InitializeComponent();
        Title = title;
        HeadingText.Text = title;
        SourceText.Text = source;
        Closed += (_, _) =>
        {
            Interlocked.Decrement(ref s_openCount);
            _cancellation.Cancel();
        };
    }

    /// <summary>Opens a viewer that runs <paramref name="tailCommand"/> as root and shows its output.</summary>
    internal static void Open(WslService wsl, string title, string source, string tailCommand)
    {
        var window = new LogViewerWindow(title, source);
        Interlocked.Increment(ref s_openCount);
        tailCommand = tailCommand.Replace("exec tail ", $"exec -a {TailProcessName} tail ", StringComparison.Ordinal);
        if (System.Windows.Application.Current?.MainWindow is { IsVisible: true } owner) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Show();
        _ = window.FollowAsync(wsl, tailCommand);
    }

    private async Task FollowAsync(WslService wsl, string tailCommand)
    {
        StatusText.Text = "Following";
        try
        {
            var result = await DistroUpdateRunner.RunRootJobAsync(wsl, tailCommand, Append, _cancellation.Token);
            StatusText.Text = result.ExitCode switch
            {
                0 => "Ended",
                124 => "Stopped after 3 hours. Open the log again to keep following.",
                _ => "The log could not be read."
            };
        }
        catch (OperationCanceledException)
        {
            // The window closed; the supervisor stopped the tail.
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Stopped: {ex.Message}";
        }
    }

    // Output arrives on a pool thread in bursts; one queued UI update per burst keeps a busy log cheap.
    private void Append(string text)
    {
        lock (_lines)
        {
            foreach (var line in text.Split('\n'))
            {
                if (line.Length == 0) continue;
                _lines.Enqueue(ViewModels.MainWindowViewModel.RemoveAnsiEscapeSequences(line.TrimEnd('\r')));
                while (_lines.Count > MaxLines) _lines.Dequeue();
            }
            if (_flushQueued) return;
            _flushQueued = true;
        }
        Dispatcher.BeginInvoke(Flush);
    }

    private void Flush()
    {
        var builder = new StringBuilder();
        lock (_lines)
        {
            _flushQueued = false;
            foreach (var line in _lines) builder.AppendLine(line);
        }
        LogBox.Text = builder.ToString();
        if (FollowBox.IsChecked == true) LogBox.ScrollToEnd();
    }

    /// <summary>True while any log viewer is open, so launcher shutdown knows to stop their tails.</summary>
    internal static bool AnyOpen => Volatile.Read(ref s_openCount) > 0;

    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (LogBox.Text.Length > 0) System.Windows.Clipboard.SetText(LogBox.Text);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
