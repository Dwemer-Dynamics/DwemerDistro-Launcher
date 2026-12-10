using System.Windows;

namespace DwemerDistro.Launcher.Wpf.Views;

/// <summary>
/// Launch-time offer to run Compact Distro. <see cref="Window.DialogResult"/> is true only when the user
/// chose Free Up Space; closing it any other way leaves everything as it was.
/// </summary>
public partial class CompactDistroOfferWindow : Window
{
    public CompactDistroOfferWindow(string reclaimableSize)
    {
        InitializeComponent();
        HeadingTextBlock.Text = $"Free up about {reclaimableSize} on your PC";
        // Focus starts on Not Now, because Free Up Space stops the server.
        Loaded += (_, _) => NotNowButton.Focus();
    }

    private void FreeUpSpaceButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void NotNowButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
