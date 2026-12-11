using System.Windows;
using DwemerDistro.Launcher.Wpf.Services;

namespace DwemerDistro.Launcher.Wpf.Views;

public partial class PloofyView : System.Windows.Controls.UserControl
{
    public PloofyView()
    {
        InitializeComponent();
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url })
        {
            new ProcessRunner().OpenExternalUrl(url);
        }
    }
}
