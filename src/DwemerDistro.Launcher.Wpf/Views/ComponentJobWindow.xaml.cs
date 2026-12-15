using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DwemerDistro.Launcher.Wpf.ViewModels;

namespace DwemerDistro.Launcher.Wpf.Views;

/// <summary>
/// A component install or uninstall: choose, then watch the steps, then read the result. It only shows
/// <see cref="ComponentJobProgress"/>, which outlives it, so closing it while the job runs just hides it.
/// Closing it during setup counts as Cancel. Touch it on the UI thread only.
/// </summary>
public partial class ComponentJobWindow : Window
{
    private readonly ComponentJobProgress _progress;
    private readonly DispatcherTimer _clock;

    internal ComponentJobWindow(ComponentJobProgress progress)
    {
        InitializeComponent();
        _progress = progress;
        DataContext = progress;
        MaxHeight = SystemParameters.WorkArea.Height - 24;
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Tick(), Dispatcher);
        Tick();
        Closing += OnClosing;
        Closed += (_, _) => _clock.Stop();
        // The window grows with its steps and details; keep its buttons above the taskbar on small screens.
        SizeChanged += (_, _) =>
        {
            var workArea = SystemParameters.WorkArea;
            if (Top + ActualHeight > workArea.Bottom) Top = Math.Max(workArea.Top, workArea.Bottom - ActualHeight);
        };
        Loaded += (_, _) =>
        {
            if (progress.IsSetup) CancelButton.Focus();
            else if (progress.IsFinished) CloseButton.Focus();
            else HideButton.Focus();
        };
    }

    public bool IsClosed { get; private set; }

    /// <summary>Shows it over the main window when that is visible, centred on screen otherwise.</summary>
    internal static ComponentJobWindow Open(ComponentJobProgress progress)
    {
        var window = new ComponentJobWindow(progress);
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
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        IsClosed = true;
        if (_progress.IsSetup) _progress.Decline();
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        _progress.Confirm();
        if (!_progress.IsSetup) HideButton.Focus();
    }

    private void StopButton_Click(object sender, RoutedEventArgs e) => _progress.RequestStop();

    private void TerminalButton_Click(object sender, RoutedEventArgs e)
    {
        _progress.ChooseTerminal();
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    // Quick actions run at once; the window stays in setup so the player can still apply other changes.
    private async void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { DataContext: ComponentJobAction action } button || action.IsBusy) return;
        action.IsBusy = true;
        button.IsEnabled = false;
        try
        {
            await action.Run();
        }
        catch (Exception ex)
        {
            _progress.ActionMessage = $"{action.Title} failed: {ex.Message}";
        }
        finally
        {
            action.IsBusy = false;
            button.IsEnabled = true;
        }
    }

    private void TokenBox_PasswordChanged(object sender, RoutedEventArgs e) => _progress.NewToken = TokenBox.Password;

    private void DetailsExpander_Expanded(object sender, RoutedEventArgs e) => LogBox.ScrollToEnd();

    private void LogBox_TextChanged(object sender, TextChangedEventArgs e) => LogBox.ScrollToEnd();
}
