using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using DwemerDistro.Launcher.Wpf.Services;
using DwemerDistro.Launcher.Wpf.ViewModels;

namespace DwemerDistro.Launcher.Wpf.Views;

/// <summary>
/// The Compact Distro window: confirm, then watch the four steps, then read the result. It only shows
/// <see cref="CompactDistroProgress"/>, which outlives it, so closing it while the run continues just hides it.
/// Closing it while it asks counts as Cancel. Touch it on the UI thread only.
/// </summary>
public partial class CompactDistroWindow : Window
{
    private readonly CompactDistroProgress _progress;
    private readonly DispatcherTimer _clock;
    private int _ticks;

    internal CompactDistroWindow(CompactDistroProgress progress)
    {
        InitializeComponent();
        _progress = progress;
        DataContext = progress;
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        // The clock, the disk heartbeat and the live WSL program list only change while the window is open.
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Tick(), Dispatcher);
        Tick();
        Closing += OnClosing;
        Closed += (_, _) => _clock.Stop();
        Loaded += (_, _) =>
        {
            if (!ShowActivated) return;
            if (progress.IsConfirming) StartButton.Focus();
            else if (progress.IsFinished) CloseButton.Focus();
            else HideButton.Focus();
        };
    }

    public bool IsClosed { get; private set; }

    /// <summary>Shows it over the main window when that is visible, centred on screen otherwise.</summary>
    internal static CompactDistroWindow Open(CompactDistroProgress progress, bool activate = true)
    {
        var window = new CompactDistroWindow(progress) { ShowActivated = activate };
        if (System.Windows.Application.Current?.MainWindow is { IsVisible: true } owner) window.Owner = owner;
        else window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Show();
        window._clock.Start();
        return window;
    }

    private void Tick()
    {
        ElapsedTextBlock.Text = _progress.ElapsedText;
        TookTextBlock.Text = _progress.ElapsedText;
        _progress.RefreshHeartbeat();
        // Every 2 s while it asks: the snapshot is cheap, and a program that starts WSL shows up before Start.
        if (_progress.IsConfirming && _ticks++ % 2 == 0)
        {
            _progress.ReportWslClients(WslActivityProbe.FindWslClients().Select(client => client.Describe()));
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        IsClosed = true;
        if (_progress.IsConfirming) _progress.Decline();
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        _progress.Confirm();
        HideButton.Focus();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Close();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Opens the main window's console and leaves this window and the run as they are.</summary>
    private void ShowConsoleButton_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current?.MainWindow is MainWindow main) main.ShowConsole();
    }
}
