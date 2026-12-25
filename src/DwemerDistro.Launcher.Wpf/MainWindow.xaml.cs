using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using DwemerDistro.Launcher.Wpf.Services;
using DwemerDistro.Launcher.Wpf.ViewModels;
using DwemerDistro.Launcher.Wpf.Views;
using Brushes = System.Windows.Media.Brushes;
using MessageBox = System.Windows.MessageBox;
using RichTextBox = System.Windows.Controls.RichTextBox;

namespace DwemerDistro.Launcher.Wpf;

public partial class MainWindow : Window
{
    public void ShowComponentTest(string id, string title)
    {
        ComponentBeltOverflowButton.IsChecked = false;
        new ComponentTestWindow(_viewModel, id, title) { Owner = this }.ShowDialog();
    }

    private void ComponentTest_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ComponentStatusItemViewModel item })
        {
            e.Handled = true;
            ShowComponentTest(item.Id, item.Name);
        }
    }

    private void ComponentTest_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && sender is FrameworkElement { DataContext: ComponentStatusItemViewModel item })
        {
            e.Handled = true;
            ShowComponentTest(item.Id, item.Name);
        }
    }
    private const int WmGetMinMaxInfo = 0x0024;
    private const int ComponentsTabIndex = 1;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private static readonly Regex UrlRegex = new(@"https?://[^\s]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly MainWindowViewModel _viewModel = new();
    private InstallComponentsWindowViewModel? _componentsViewModel;
    private Paragraph? _outputParagraph;
    private RichTextBox? _outputRichTextBox;
    private int _renderedOutputLength;
    private int _renderedOutputGeneration = -1;
    private bool _isConsoleExpanded;
    private int _landmarkIndex = -1;
    private bool _shutdownStarted;
    private bool _shutdownCompleted;
    private StartupUpdateNoticeWindow? _startupUpdateNotice;
    // The open notice only says a Debian 13 upgrade can be started, so a failure notice may take its place.
    private bool _startupUpdateNoticeIsOffer;
    // A website mod link waits here until startup and its first-time setup check have finished; the newest one wins.
    private string? _pendingModLinkRepository;
    private bool _modLinksReady;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        SourceInitialized += MainWindow_SourceInitialized;
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.ApiKeysPageRequested += (_, _) => ApiKeysNavButton.IsChecked = true;
        // Opens the console without taking focus from the control the user just used.
        _viewModel.ConsoleRequested += (_, _) =>
        {
            if (!_shutdownStarted && !_isConsoleExpanded) ToggleConsole();
        };
        _viewModel.StartupDistroUpdateNoticeRaised += ViewModel_StartupDistroUpdateNoticeRaised;
        _viewModel.DebianUpgradeNoticeRaised += ViewModel_DebianUpgradeNoticeRaised;
        _viewModel.LmStudioTestRequested += ViewModel_LmStudioTestRequested;
        _viewModel.LmStudioLibraryFocusRequested += ViewModel_LmStudioLibraryFocusRequested;
        SystemParameters.StaticPropertyChanged += SystemParameters_StaticPropertyChanged;
        Activated += (_, _) => UpdateLmStudioRefresh();
        Deactivated += (_, _) => UpdateLmStudioRefresh();
        StateChanged += (_, _) => UpdateLmStudioRefresh();
        IsVisibleChanged += (_, _) => UpdateLmStudioRefresh();
        // The header belt polls while the window can be seen, on every tab.
        StateChanged += (_, _) => UpdateComponentBeltRefresh();
        IsVisibleChanged += (_, _) => UpdateComponentBeltRefresh();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            LauncherLogService.Startup("Main window loaded.");
            UpdateSelectedGameDetails();
            ApplyConsoleLayout();
            ApplyHighContrastState();
            await _viewModel.InitializeAsync().ConfigureAwait(true);
            _ = OpenModLinksAfterStartupCheckAsync(_viewModel.RunFirstRunSetupStartupCheckAsync());
        }
        catch (Exception ex)
        {
            LauncherLogService.Startup("Main window initialization failed.", ex);
            _ = OpenModLinksAfterStartupCheckAsync(Task.CompletedTask);
            MessageBox.Show(
                $"Launcher startup hit an error but stayed open.\n\n{ex.Message}\n\nDetails were written to:\n{LauncherLogService.StartupLogPath}",
                "DwemerDistro Launcher",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    /// <summary>
    /// Shows a website link's Community Mod preview once the launcher is ready. Preview only: it reads the release from
    /// GitHub, never starts the distro, and installs nothing until Install server is pressed.
    /// </summary>
    internal void QueueCommunityModPreview(string repository)
    {
        _pendingModLinkRepository = repository;
        if (_modLinksReady) _ = OpenPendingModLinkAsync();
    }

    private async Task OpenModLinksAfterStartupCheckAsync(Task startupCheck)
    {
        try
        {
            await startupCheck.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // The check reports its own failures; a link can still be previewed without it.
            LauncherLogService.Startup($"Mod links waited for a startup check that ended with {ex.GetType().Name}.");
        }

        _modLinksReady = true;
        await OpenPendingModLinkAsync().ConfigureAwait(true);
    }

    private async Task OpenPendingModLinkAsync()
    {
        if (_pendingModLinkRepository is not { } repository || _shutdownStarted) return;
        _pendingModLinkRepository = null;
        try
        {
            if (_viewModel.CommunityModLinkBlockedMessage(repository) is { } blocked)
            {
                MessageBox.Show(this, blocked, "Community mods", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            LibraryNavButton.IsChecked = true;
            await _viewModel.OpenCommunityModLinkAsync(repository).ConfigureAwait(true);
        }
        catch (Exception error)
        {
            LauncherLogService.Startup("Mod link preview failed.", error);
            MessageBox.Show(this, error.Message, "Community mods", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void CommunityMod_Requested(object? sender, string repository)
    {
        try
        {
            await _viewModel.BrowseCommunityModsAsync(repository);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Community mods", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_shutdownCompleted) return;
        if (_shutdownStarted) { e.Cancel = true; return; }
        if (ApiKeysHost.Content is ApiKeysView { IsBusy: true } keys)
        {
            e.Cancel = true;
            ApiKeysNavButton.IsChecked = true;
            keys.ShowCloseBlocked();
            return;
        }
        if (_viewModel.IsCriticalMaintenanceInProgress)
        {
            e.Cancel = true;
            // Compact Distro has its own window: bring it back so the player sees where it is.
            _viewModel.ShowCompactDistroWindow();
            MessageBox.Show(
                "Compact Distro or another critical distro operation is still running. Wait for it to finish before closing the launcher.",
                "Dwemer Distro",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (_viewModel.IsCustomModMutationInProgress)
        {
            e.Cancel = true;
            MessageBox.Show(
                "A custom mod operation is still running in the distro. Wait for it to finish before closing the launcher.",
                "Dwemer Distro",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        // Closing cancels the Echoes check, download or installer; a killed installer can leave its service half set up.
        if (_viewModel.IsEchoesBusy)
        {
            e.Cancel = true;
            MessageBox.Show(
                "Mirthwood: Echoes is still being checked, downloaded or installed. Wait for it to finish before closing the launcher.",
                "Dwemer Distro",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (_viewModel.IsAssistantLiveChangeInProgress)
        {
            e.Cancel = true;
            // Explain inline on the Assistant page; the apply or rollback keeps running.
            AssistantNavButton.IsChecked = true;
            _viewModel.Assistant.ShowCloseBlocked();
            _ = Dispatcher.BeginInvoke(AssistantLandmark.RevealStatus, System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }

        // Closing ends the assistant session, which stops its live commands; it waits until they end or the user presses Stop.
        if (_viewModel.IsAssistantLiveCommandRunning)
        {
            e.Cancel = true;
            AssistantNavButton.IsChecked = true;
            _viewModel.Assistant.ShowCloseBlockedByJobs();
            _ = Dispatcher.BeginInvoke(AssistantLandmark.RevealStatus, System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }

        // Closing is synchronous to WPF: defer it until the asynchronous session/update cleanup has finished.
        e.Cancel = true;
        _shutdownStarted = true;
        IsEnabled = false;
        // The notice only explains; it must not outlive the window or hold up cleanup.
        _startupUpdateNotice?.Close();
        SystemParameters.StaticPropertyChanged -= SystemParameters_StaticPropertyChanged;
        _viewModel.CloseCommunityModDetails();
        try
        {
            await _viewModel.ShutdownAsync();
        }
        catch (Exception ex)
        {
            LauncherLogService.Operation($"Launcher shutdown cleanup failed: {ex.GetType().Name}");
        }
        finally
        {
            _shutdownCompleted = true;
            // Queue even when cleanup completed synchronously; Close cannot run inside the original Closing event.
            _ = Dispatcher.BeginInvoke(Close);
        }
    }

    /// <summary>
    /// Shows the automatic startup update's failure notice, owned by this window and modeless, so the assistant's
    /// startup connection and shutdown cleanup never wait on it. One at a time; never once closing has started.
    /// </summary>
    private void ViewModel_StartupDistroUpdateNoticeRaised(object? sender, StartupDistroUpdateNotice notice)
    {
        // A failure outranks the Upgrade DwemerDistro offer: the top-bar button stays available at any time.
        if (_startupUpdateNoticeIsOffer)
        {
            _startupUpdateNotice?.Close();
        }

        ShowStartupUpdateNotice(notice, isOffer: false);
    }

    /// <summary>
    /// The Upgrade DwemerDistro offer, in the same modeless notice: it never takes focus from a game or blocks the launcher,
    /// and its Upgrade DwemerDistro button opens the same recheck and review as the top bar. Never over a failure notice.
    /// </summary>
    private void ViewModel_DebianUpgradeNoticeRaised(object? sender, StartupDistroUpdateNotice notice) =>
        ShowStartupUpdateNotice(notice, isOffer: true);

    private void ShowStartupUpdateNotice(StartupDistroUpdateNotice notice, bool isOffer)
    {
        if (_shutdownStarted || _startupUpdateNotice is not null || !IsLoaded)
        {
            return;
        }

        var window = new StartupUpdateNoticeWindow(notice) { Owner = this };
        if (isOffer)
        {
            // Shown without activation so it never pulls focus from whatever the user is doing.
            window.ShowActivated = false;
        }

        window.Closed += StartupUpdateNotice_Closed;
        _startupUpdateNotice = window;
        _startupUpdateNoticeIsOffer = isOffer;
        window.Show();
    }

    private void StartupUpdateNotice_Closed(object? sender, EventArgs e)
    {
        if (sender is not StartupUpdateNoticeWindow window)
        {
            return;
        }

        window.Closed -= StartupUpdateNotice_Closed;
        if (ReferenceEquals(_startupUpdateNotice, window))
        {
            _startupUpdateNotice = null;
            _startupUpdateNoticeIsOffer = false;
        }

        if (_shutdownStarted)
        {
            return;
        }

        switch (window.Choice)
        {
            case StartupUpdateNoticeChoice.OpenSettings:
                ShowSystemUpdateSettings();
                break;
            case StartupUpdateNoticeChoice.PrimaryAction:
                // The same command as the top-bar button, so it rechecks and asks; disabled while another operation runs.
                if (_viewModel.UpgradeDwemerDistroCommand.CanExecute(null))
                    _viewModel.UpgradeDwemerDistroCommand.Execute(null);
                else
                    UpgradeDwemerDistroButton.Focus();
                break;
            case StartupUpdateNoticeChoice.ShowConsole:
                ShowConsole();
                break;
        }
    }

    /// <summary>
    /// Opens Settings at First-Time Setup, whose Update Distro step is the manual retry. Opening it changes nothing on its own.
    /// </summary>
    private void ShowSystemUpdateSettings()
    {
        SettingsNavButton.IsChecked = true;
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (_shutdownStarted || MainTabs.SelectedIndex != 2)
            {
                return;
            }

            FirstTimeSetupButton.BringIntoView();
            // Disabled while another operation runs or an unfinished Debian upgrade blocks writes; the row stays in view.
            FirstTimeSetupButton.Focus();
        });
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.DisplayedGame))
        {
            _ = Dispatcher.BeginInvoke(UpdateSelectedGameDetails);
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsLmStudioView))
        {
            UpdateLmStudioRefresh();
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsDebianUpgradeAvailable))
        {
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                var available = _viewModel.IsDebianUpgradeAvailable;
                // Only the moment it becomes available, not every re-raise of the same answer.
                if (available && !_debianUpgradePulseShownForOffer) PulseDebianUpgradeButton();
                _debianUpgradePulseShownForOffer = available;
                if (!available) StopDebianUpgradePulse();
            });
        }

        if (e.PropertyName == nameof(MainWindowViewModel.CompactDistroStatusText))
        {
            _ = Dispatcher.BeginInvoke(AnnounceCompactDistroStatus);
        }

        if (e.PropertyName == nameof(MainWindowViewModel.ConnectionDetailsStatus))
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (MainTabs.SelectedIndex == 3 && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                {
                    var peer = UIElementAutomationPeer.FromElement(ConnectionDetailsStatusTextBlock)
                               ?? UIElementAutomationPeer.CreatePeerForElement(ConnectionDetailsStatusTextBlock);
                    peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
                }
            });
        }

        // As for Connection Details: LiveSetting alone does not speak, so each Echoes status is raised while it is on screen.
        if (e.PropertyName == nameof(MainWindowViewModel.EchoesStatusText))
        {
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (EchoesStatusTextBlock.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                {
                    var peer = UIElementAutomationPeer.FromElement(EchoesStatusTextBlock)
                               ?? UIElementAutomationPeer.CreatePeerForElement(EchoesStatusTextBlock);
                    peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
                }
            });
        }

        if (e.PropertyName != nameof(MainWindowViewModel.OutputText))
        {
            return;
        }

        if (_isConsoleExpanded)
        {
            var output = _viewModel.OutputText;
            var generation = _viewModel.OutputGeneration;
            _ = Dispatcher.BeginInvoke(() => RenderOutputText(output, generation));
        }
    }

    /// <summary>
    /// AutomationProperties.LiveSetting only marks the region as polite. The change still has to be
    /// raised for a screen reader to speak each Compact Distro stage while the row is on screen.
    /// </summary>
    private void AnnounceCompactDistroStatus()
    {
        if (CompactDistroStatusTextBlock is null ||
            !_viewModel.HasCompactDistroStatus ||
            !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            return;
        }

        var peer = UIElementAutomationPeer.FromElement(CompactDistroStatusTextBlock)
                   ?? UIElementAutomationPeer.CreatePeerForElement(CompactDistroStatusTextBlock);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Branch combo boxes and other nested selectors bubble their own SelectionChanged
        // through the TabControl, and the control raises this once during XAML load before
        // the host exists. Only a real tab switch may move the Components page.
        if (SetupComponentsHost is null || !ReferenceEquals(e.OriginalSource, MainTabs))
        {
            return;
        }

        UpdateComponentsPageLifetime();
        UpdateLmStudioRefresh();
        if (MainTabs.SelectedIndex == 5 && ApiKeysHost.Content is null)
            ApiKeysHost.Content = new ApiKeysView(_viewModel.CreateApiKeysService());
        if (MainTabs.SelectedIndex == 3)
        {
            _viewModel.RefreshConnectionDetailsCommand.Execute(null);
        }
    }

    private void ComponentsViewModel_ActiveOperationsCompleted(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _componentsViewModel))
        {
            return;
        }

        // An install or configuration run held the page open. Retry the unload now that it
        // has finished, in case the user moved to another destination while it ran.
        _ = Dispatcher.BeginInvoke(UpdateComponentsPageLifetime);
    }

    private void UpdateComponentsPageLifetime()
    {
        if (SetupComponentsHost is null)
        {
            return;
        }

        var componentsSelected = MainTabs.SelectedIndex == ComponentsTabIndex;
        if (componentsSelected)
        {
            if (SetupComponentsHost.Content is null)
            {
                var viewModel = new InstallComponentsWindowViewModel(_viewModel);
                viewModel.ActiveOperationsCompleted += ComponentsViewModel_ActiveOperationsCompleted;
                _componentsViewModel = viewModel;
                SetupComponentsHost.Content = new InstallComponentsView
                {
                    DataContext = viewModel,
                    MinHeight = 0
                };
            }

            return;
        }

        var componentsViewModel = _componentsViewModel;
        if (SetupComponentsHost.Content is null
            || componentsViewModel is null
            || !InstallComponentsWindowViewModel.ShouldUnloadComponentsPage(
                componentsSelected,
                componentsViewModel.HasActiveOperation))
        {
            return;
        }

        // Alt+M and the Settings shortcut switch destinations without moving focus first.
        // Hand focus to the tab region before the page goes, so keyboard users land in the
        // destination they picked and no discarded control stays focused.
        if (SetupComponentsHost.IsKeyboardFocusWithin)
        {
            Keyboard.Focus(MainTabs);
        }

        var detachTask = componentsViewModel.DetachAsync();
        componentsViewModel.ActiveOperationsCompleted -= ComponentsViewModel_ActiveOperationsCompleted;
        if (SetupComponentsHost.Content is FrameworkElement componentsView)
        {
            componentsView.DataContext = null;
            if (componentsView is ContentControl componentsContent)
            {
                componentsContent.Content = null;
            }
        }

        SetupComponentsHost.Content = null;
        _componentsViewModel = null;

        _ = ReclaimComponentsPageAsync(detachTask);
    }

    // Wait for canceled probes and their Loaded continuation to release the discarded visual tree.
    private async Task ReclaimComponentsPageAsync(Task detachTask)
    {
        try
        {
            await detachTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LauncherLogService.Startup("Components cleanup failed after leaving the page.", ex);
        }

        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        await Dispatcher.InvokeAsync(
            () => GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false),
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private void DestinationNav_Checked(object sender, RoutedEventArgs e)
    {
        if (MainTabs is null || sender is not System.Windows.Controls.RadioButton { Tag: string tag } || !int.TryParse(tag, out var index))
        {
            return;
        }

        MainTabs.SelectedIndex = index;
    }

    /// <summary>
    /// The Official/Custom switch belongs to the Mods page, so a user's click (mouse, Space, or
    /// access key) on either view shows it. Click is not raised by binding updates.
    /// </summary>
    private void ModsView_Click(object sender, RoutedEventArgs e)
    {
        LibraryNavButton.IsChecked = true;
    }

    /// <summary>
    /// Swallows the second press of a double-click on the header's Start/Stop Server button.
    /// </summary>
    // Start runs synchronously into the starting state, which swaps this button to Stop Server, so the
    // second press of a double-click or an auto-repeated Enter would stop the server just started.
    private void ServerRuntimeButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1)
        {
            e.Handled = true;
        }
    }

    private void ServerRuntimeButton_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.IsRepeat && e.Key == Key.Enter)
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// A user's click on a sidebar mod shows it on the Mods page, including a click on the mod
    /// that is already selected. Binding and refresh selection changes never raise this.
    /// </summary>
    private void ModRail_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is ItemsControl rail &&
            e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(rail, source) is ListBoxItem)
        {
            LibraryNavButton.IsChecked = true;
        }
    }

    private void ModRail_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None ||
            sender is not ItemsControl rail ||
            e.OriginalSource is not DependencyObject source ||
            (!ReferenceEquals(source, rail) && ItemsControl.ContainerFromElement(rail, source) is not ListBoxItem))
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Up:
            case Key.Down:
            case Key.Home:
            case Key.End:
            case Key.PageUp:
            case Key.PageDown:
            case Key.Space:
            case Key.Enter:
                LibraryNavButton.IsChecked = true;
                break;
        }
    }

    private void GameRail_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // SelectedItem binds one way so the empty selection while a standalone entry shows never reaches SelectedGame.
        if (GameRail.SelectedItem is Models.GameProfile game)
        {
            _viewModel.SelectedGame = game;
            _viewModel.IsLmStudioSelected = false;
            _viewModel.IsC3Selected = false;
        }

        UpdateSelectedGameDetails();
    }

    // Clearing the game highlight preserves the last server profile.
    private void StandaloneRail_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StandaloneRail.SelectedIndex >= 0)
        {
            GameRail.SelectedIndex = -1;
        }
    }

    // Polls only while the LLM Studio panel is actually in front of the user.
    private void UpdateLmStudioRefresh()
    {
        _viewModel.SetLmStudioPanelActive(
            MainTabs.SelectedIndex == 0 && _viewModel.IsLmStudioView &&
            IsActive && IsVisible && WindowState != WindowState.Minimized);
    }

    // Two columns of LLM Studio cards when there is room, one otherwise; tab order follows the cards either way.
    private void LmStudioColumns_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= 860;
        Grid.SetColumnSpan(LmStudioMainColumn, wide ? 1 : 3);
        Grid.SetRow(LmStudioSideColumn, wide ? 0 : 1);
        Grid.SetColumn(LmStudioSideColumn, wide ? 2 : 0);
        Grid.SetColumnSpan(LmStudioSideColumn, wide ? 1 : 3);
    }

    // Open the shared utility menu without invoking any of its actions.
    private void ToolsLinksButton_Click(object sender, RoutedEventArgs e)
    {
        ToolsLinksMenu.PlacementTarget = ToolsLinksButton;
        ToolsLinksMenu.IsOpen = true;
    }

    private void LmStudioMoreButton_Click(object sender, RoutedEventArgs e)
    {
        LmStudioMoreMenu.DataContext = DataContext;
        LmStudioMoreMenu.PlacementTarget = LmStudioMoreButton;
        LmStudioMoreMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        LmStudioMoreMenu.IsOpen = true;
    }

    // A slot's Test picks that model in Try a model; the prompt is where the user continues.
    private void ViewModel_LmStudioTestRequested(object? sender, EventArgs e)
    {
        LmStudioPromptBox.BringIntoView();
        LmStudioPromptBox.Focus();
    }

    // A deleted model's row took its focused Delete button with it. Once the list has its new rows, focus moves to the
    // first available button in the library, unless the user has already moved focus elsewhere.
    private void ViewModel_LmStudioLibraryFocusRequested(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (Keyboard.FocusedElement is DependencyObject focused && focused != this && PresentationSource.FromDependencyObject(focused) is not null)
                return;
            FirstEnabledButton(LmStudioLibraryList)?.Focus();
        });
    }

    private static System.Windows.Controls.Button? FirstEnabledButton(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is System.Windows.Controls.Button { IsEnabled: true, IsVisible: true, Focusable: true } button) return button;
            if (FirstEnabledButton(child) is { } found) return found;
        }
        return null;
    }

    private void UpdateComponentBeltRefresh()
    {
        _viewModel.SetComponentBeltActive(IsVisible && WindowState != WindowState.Minimized);
    }

    private void ComponentBeltHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _viewModel.ComponentBelt.SetAvailableWidth(e.NewSize.Width);
    }

    // The overflow list takes focus when it opens so keyboard users land on its first row.
    private void ComponentBeltOverflowPopup_Opened(object? sender, EventArgs e)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (ComponentBeltOverflowList.ItemContainerGenerator.ContainerFromIndex(0) is ContentPresenter presenter
                && VisualTreeHelper.GetChildrenCount(presenter) > 0
                && VisualTreeHelper.GetChild(presenter, 0) is UIElement row)
            {
                row.Focus();
            }
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void ComponentBeltOverflowPopup_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        ComponentBeltOverflowButton.IsChecked = false;
        ComponentBeltOverflowButton.Focus();
    }

    private void UpdateSelectedGameDetails()
    {
        if (ChimDetails is null)
        {
            return;
        }

        var key = _viewModel.DisplayedGame.Key;
        C3Details.Visibility = key == "C3" ? Visibility.Visible : Visibility.Collapsed;
        ChimDetails.Visibility = key == "CHIM" ? Visibility.Visible : Visibility.Collapsed;
        LorkhanDetails.Visibility = key == "LORKHAN" ? Visibility.Visible : Visibility.Collapsed;
        ChimBetaDetails.Visibility = key == "CHIM4" ? Visibility.Visible : Visibility.Collapsed;
        StobeDetails.Visibility = key == "STOBE" ? Visibility.Visible : Visibility.Collapsed;
        DialecticDetails.Visibility = key == "DIALECTIC" ? Visibility.Visible : Visibility.Collapsed;
        ReignDetails.Visibility = key == "REIGN" ? Visibility.Visible : Visibility.Collapsed;
        EchoesDetails.Visibility = key == "ECHOES" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleConsoleButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleConsole();
    }

    /// <summary>Skip for now on the startup update overlay: the same as Stop waiting under Database Maintenance.</summary>
    private void StartupUpdateOverlay_SkipRequested(object? sender, EventArgs e)
    {
        if (!_viewModel.StopDatabaseUpgradeWaitCommand.CanExecute(null)) return;
        _viewModel.StopDatabaseUpgradeWaitCommand.Execute(null);
        _viewModel.StartupUpdate.SetWaitingForGames([], "Skipping the database upgrade for now...");
    }

    /// <summary>The overlay's console link opens and closes the console like the dock's own button.</summary>
    private void StartupUpdateOverlay_ConsoleToggleRequested(object? sender, EventArgs e) => ToggleConsole();

    /// <summary>Opens the console if it is closed and moves focus to it, bringing the launcher forward first.</summary>
    internal void ShowConsole()
    {
        if (_shutdownStarted)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            SystemCommands.RestoreWindow(this);
        }

        Activate();
        if (!_isConsoleExpanded)
        {
            ToggleConsole();
        }

        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (_outputRichTextBox is { } output) output.Focus();
        });
    }

    private void ToggleConsole()
    {
        _isConsoleExpanded = !_isConsoleExpanded;
        ApplyConsoleLayout();
        if (_isConsoleExpanded && _outputRichTextBox is { } output)
        {
            // The console was just built and has no template or layout yet, so an immediate ScrollToEnd does nothing:
            // it opens at the latest line once laid out. Later output keeps following as RenderOutputText appends it.
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (ReferenceEquals(output, _outputRichTextBox)) output.ScrollToEnd();
            });
        }
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyConsoleLayout();
    }

    private void ApplyConsoleLayout()
    {
        if (ConsoleDockHost is null)
        {
            return;
        }

        // The fixed 220px console row only fits when the window is both wide and tall
        // enough. Short windows clip the product Webpage/Rollback row, so overlay there too.
        var compact = (ActualWidth > 0 && ActualWidth < 1120)
            || (ActualHeight > 0 && ActualHeight < 760);
        var toggleLabel = _isConsoleExpanded ? "Hide Console" : "Show Console";
        AutomationProperties.SetName(ToggleConsoleButton, toggleLabel);
        ToggleConsoleButton.Content = toggleLabel;
        StartupUpdateOverlayHost.SetConsoleOpen(_isConsoleExpanded);

        if (!_isConsoleExpanded)
        {
            ReleaseOutputConsole();
            _renderedOutputLength = 0;
            _renderedOutputGeneration = -1;
            ConsoleRow.Height = new GridLength(38);
            Grid.SetRow(ConsoleDockHost, 3);
            Grid.SetRowSpan(ConsoleDockHost, 1);
            ConsoleDockHost.Height = double.NaN;
            ConsoleDockHost.VerticalAlignment = VerticalAlignment.Stretch;
            ConsoleScrim.Visibility = Visibility.Collapsed;
            return;
        }

        EnsureOutputConsole();
        RenderOutputText(_viewModel.OutputText, _viewModel.OutputGeneration);

        if (compact)
        {
            ConsoleRow.Height = new GridLength(38);
            Grid.SetRow(ConsoleDockHost, 2);
            Grid.SetRowSpan(ConsoleDockHost, 2);
            ConsoleDockHost.Height = Math.Min(300, Math.Max(220, ActualHeight * 0.42));
            ConsoleDockHost.VerticalAlignment = VerticalAlignment.Bottom;
            ConsoleScrim.Visibility = Visibility.Visible;
            return;
        }

        ConsoleRow.Height = new GridLength(220);
        Grid.SetRow(ConsoleDockHost, 3);
        Grid.SetRowSpan(ConsoleDockHost, 1);
        ConsoleDockHost.Height = double.NaN;
        ConsoleDockHost.VerticalAlignment = VerticalAlignment.Stretch;
        ConsoleScrim.Visibility = Visibility.Collapsed;
    }

    // Build the document control only while the user is looking at console output.
    private RichTextBox EnsureOutputConsole()
    {
        if (_outputRichTextBox is not null)
        {
            return _outputRichTextBox;
        }

        var paragraph = new Paragraph();
        var output = new RichTextBox
        {
            Margin = new Thickness(14, 0, 14, 12),
            Padding = new Thickness(10),
            IsReadOnly = true,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(9, 9, 9)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(1),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            FontSize = 11,
            Document = new FlowDocument(paragraph)
            {
                PagePadding = new Thickness(0),
                TextAlignment = TextAlignment.Left,
                Foreground = Brushes.White
            }
        };
        output.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "GameCenter.Border");
        ScrollViewer.SetVerticalScrollBarVisibility(output, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(output, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(output, "Dwemer Distro output console");

        _outputParagraph = paragraph;
        _outputRichTextBox = output;
        OutputConsoleHost.Content = output;
        return output;
    }

    private void ReleaseOutputConsole()
    {
        _outputParagraph?.Inlines.Clear();
        if (_outputRichTextBox is not null)
        {
            _outputRichTextBox.Document.Blocks.Clear();
        }

        OutputConsoleHost.Content = null;
        _outputParagraph = null;
        _outputRichTextBox = null;
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0)
        {
            var key = e.SystemKey == Key.None ? e.Key : e.SystemKey;
            if (TryHandleAltShortcut(key))
            {
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.F6)
        {
            FocusNextLandmark((Keyboard.Modifiers & ModifierKeys.Shift) != 0);
            e.Handled = true;
        }
    }

    private bool TryHandleAltShortcut(Key key)
    {
        switch (key)
        {
            case Key.D1:
            case Key.NumPad1:
                GameRail.SelectedIndex = 0;
                LibraryNavButton.IsChecked = true;
                _viewModel.IsOfficialModsView = true;
                return true;
            case Key.D2:
            case Key.NumPad2:
                GameRail.SelectedIndex = 1;
                LibraryNavButton.IsChecked = true;
                _viewModel.IsOfficialModsView = true;
                return true;
            case Key.D3:
            case Key.NumPad3:
                GameRail.SelectedIndex = 2;
                LibraryNavButton.IsChecked = true;
                _viewModel.IsOfficialModsView = true;
                return true;
            case Key.M:
                LibraryNavButton.IsChecked = true;
                return true;
            case Key.C:
                SetupNavButton.IsChecked = true;
                return true;
            case Key.S:
                SettingsNavButton.IsChecked = true;
                return true;
            case Key.G:
                LogsNavButton.IsChecked = true;
                return true;
            case Key.A:
                AssistantNavButton.IsChecked = true;
                return true;
            case Key.P:
                PloofyNavButton.IsChecked = true;
                return true;
            case Key.Space:
                SystemCommands.ShowSystemMenu(this, PointToScreen(new System.Windows.Point(8, 36)));
                return true;
            default:
                return false;
        }
    }

    private void FocusNextLandmark(bool reverse)
    {
        FrameworkElement activePage = MainTabs.SelectedIndex switch
        {
            1 => (FrameworkElement)SetupLandmark,
            2 => SettingsLandmark,
            3 => LogsLandmark,
            4 => AssistantLandmark,
            5 => ApiKeysHost,
            6 => PloofyLandmark,
            _ => _viewModel.IsLmStudioView ? LmStudioLandmark : LibraryLandmark
        };
        // Visual order: the full-width header, the sidebar's game list and utilities, then the page and console.
        var landmarks = new FrameworkElement[]
        {
            NavigationLandmark,
            GameRail,
            UtilityLandmark,
            activePage,
            _isConsoleExpanded && _outputRichTextBox is not null ? _outputRichTextBox : ToggleConsoleButton
        };

        _landmarkIndex = reverse
            ? (_landmarkIndex - 1 + landmarks.Length) % landmarks.Length
            : (_landmarkIndex + 1) % landmarks.Length;
        var landmark = landmarks[_landmarkIndex];
        if (!landmark.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)))
        {
            landmark.Focus();
        }
    }

    private void SystemParameters_StaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
        {
            _ = Dispatcher.BeginInvoke(ApplyHighContrastState);
        }

        if (e.PropertyName is nameof(SystemParameters.HighContrast) or nameof(SystemParameters.ClientAreaAnimation)
            && (SystemParameters.HighContrast || !SystemParameters.ClientAreaAnimation))
        {
            _ = Dispatcher.BeginInvoke(StopDebianUpgradePulse);
        }
    }

    private bool _debianUpgradePulseShownForOffer;

    /// <summary>
    /// Two soft copper ring pulses around the top-bar Upgrade DwemerDistro button when the offer appears. Only the ring's
    /// opacity moves, so the label never changes. Off when Windows turns client-area animation off or in high contrast,
    /// where the button's own fill and label already carry the state.
    /// </summary>
    private void PulseDebianUpgradeButton()
    {
        // The label check also skips the button's own recheck or run, which owns its text.
        if (_viewModel.DebianUpgradeTopBarText != MainWindowViewModel.DebianUpgradeButtonText || !UpgradeDwemerDistroButton.IsVisible
            || !SystemParameters.ClientAreaAnimation || SystemParameters.HighContrast)
            return;
        var pulse = new DoubleAnimation(0, 0.85, TimeSpan.FromMilliseconds(450))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(2),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        };
        UpgradeDwemerDistroPulse.BeginAnimation(OpacityProperty, pulse);
    }

    private void StopDebianUpgradePulse() => UpgradeDwemerDistroPulse.BeginAnimation(OpacityProperty, null);

    private void ApplyHighContrastState()
    {
        HeroArt.Visibility = SystemParameters.HighContrast ? Visibility.Collapsed : Visibility.Visible;
        HeroBackdrop.Visibility = HeroArt.Visibility;
        HeroHighContrastFallback.Visibility = SystemParameters.HighContrast ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Chrome_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Chrome_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        SystemCommands.ShowSystemMenu(this, PointToScreen(e.GetPosition(this)));
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        SystemCommands.MinimizeWindow(this);
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        SystemCommands.CloseWindow(this);
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var source = (HwndSource)PresentationSource.FromVisual(this);
        source.AddHook(ConstrainWindowToWorkArea);
    }

    // Supply the active monitor work area so custom chrome never covers its taskbar. Handling the
    // message skips WPF's own MinWidth/MinHeight enforcement, so apply the minimum here in device
    // pixels, capped to the work area so maximize still fits when the scaled minimum is larger.
    private IntPtr ConstrainWindowToWorkArea(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message != WmGetMinMaxInfo)
        {
            return IntPtr.Zero;
        }

        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var monitorInfo = new MonitorInfo
        {
            Size = Marshal.SizeOf<MonitorInfo>()
        };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
        {
            return IntPtr.Zero;
        }

        var workWidth = monitorInfo.WorkArea.Right - monitorInfo.WorkArea.Left;
        var workHeight = monitorInfo.WorkArea.Bottom - monitorInfo.WorkArea.Top;
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : VisualTreeHelper.GetDpi(this).DpiScaleX;
        var minMaxInfo = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        minMaxInfo.MaxPosition.X = monitorInfo.WorkArea.Left - monitorInfo.MonitorArea.Left;
        minMaxInfo.MaxPosition.Y = monitorInfo.WorkArea.Top - monitorInfo.MonitorArea.Top;
        minMaxInfo.MaxSize.X = workWidth;
        minMaxInfo.MaxSize.Y = workHeight;
        minMaxInfo.MinTrackSize.X = Math.Min((int)Math.Ceiling(MinWidth * scale), workWidth);
        minMaxInfo.MinTrackSize.Y = Math.Min((int)Math.Ceiling(MinHeight * scale), workHeight);
        Marshal.StructureToPtr(minMaxInfo, lParam, false);
        handled = true;
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo monitorInfo);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }

    private void RenderOutputText(string value, int generation)
    {
        var outputParagraph = _outputParagraph;
        var output = _outputRichTextBox;
        if (!_isConsoleExpanded || outputParagraph is null || output is null)
        {
            return;
        }

        if (string.IsNullOrEmpty(value))
        {
            outputParagraph.Inlines.Clear();
            _renderedOutputLength = 0;
            _renderedOutputGeneration = generation;
            return;
        }

        if (generation != _renderedOutputGeneration || value.Length < _renderedOutputLength)
        {
            outputParagraph.Inlines.Clear();
            _renderedOutputLength = 0;
            _renderedOutputGeneration = generation;
        }

        var appendedText = value[_renderedOutputLength..];
        if (appendedText.Length == 0)
        {
            return;
        }

        AppendFormattedText(outputParagraph, appendedText);
        _renderedOutputLength = value.Length;
        _renderedOutputGeneration = generation;
        output.ScrollToEnd();
    }

    private void AppendFormattedText(Paragraph outputParagraph, string text)
    {
        var lastIndex = 0;
        foreach (Match match in UrlRegex.Matches(text))
        {
            if (match.Index > lastIndex)
            {
                outputParagraph.Inlines.Add(new Run(text[lastIndex..match.Index]));
            }

            var url = match.Value.TrimEnd('.', ',', ';', ')', ']', '}');
            var trailing = match.Value[url.Length..];

            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                var hyperlink = new Hyperlink(new Run(url))
                {
                    NavigateUri = uri,
                    Foreground = Brushes.LightSkyBlue
                };
                hyperlink.Click += Hyperlink_Click;
                outputParagraph.Inlines.Add(hyperlink);
            }
            else
            {
                outputParagraph.Inlines.Add(new Run(match.Value));
                lastIndex = match.Index + match.Length;
                continue;
            }

            if (!string.IsNullOrEmpty(trailing))
            {
                outputParagraph.Inlines.Add(new Run(trailing));
            }

            lastIndex = match.Index + match.Length;
        }

        if (lastIndex < text.Length)
        {
            outputParagraph.Inlines.Add(new Run(text[lastIndex..]));
        }
    }

    private static void Hyperlink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Hyperlink { NavigateUri: not null } hyperlink)
        {
            return;
        }

        Process.Start(new ProcessStartInfo(hyperlink.NavigateUri.AbsoluteUri)
        {
            UseShellExecute = true
        });
    }
}
