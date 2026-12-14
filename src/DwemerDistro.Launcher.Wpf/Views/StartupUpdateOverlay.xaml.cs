using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DwemerDistro.Launcher.Wpf.ViewModels;

namespace DwemerDistro.Launcher.Wpf.Views;

/// <summary>
/// Shows <see cref="StartupUpdateOverlayState"/> over the launcher. The spinner and the clock only run while it is
/// visible, so a launch with no update costs nothing.
/// </summary>
public partial class StartupUpdateOverlay : System.Windows.Controls.UserControl
{
    private readonly DispatcherTimer _clock;
    private readonly DoubleAnimation _spin = new(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever };

    public StartupUpdateOverlay()
    {
        InitializeComponent();
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => ShowElapsed(), Dispatcher);
        _clock.Stop();
        IsVisibleChanged += (_, _) => UpdateRunning();
    }

    private StartupUpdateOverlayState? State => DataContext as StartupUpdateOverlayState;

    /// <summary>Raised by Skip for now; the main window stops the database step's wait.</summary>
    public event EventHandler? SkipRequested;

    private void UpdateRunning()
    {
        if (IsVisible)
        {
            ShowElapsed();
            _clock.Start();
            SpinnerRotation.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, _spin);
        }
        else
        {
            _clock.Stop();
            SpinnerRotation.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
        }
    }

    private void ShowElapsed() => ElapsedTextBlock.Text = State?.ElapsedText ?? string.Empty;

    private void SkipButton_Click(object sender, RoutedEventArgs e) => SkipRequested?.Invoke(this, EventArgs.Empty);

    private void ShowConsoleButton_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current?.MainWindow is MainWindow main) main.ShowConsole();
    }
}
