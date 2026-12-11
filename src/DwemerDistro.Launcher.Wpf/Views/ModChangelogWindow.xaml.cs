using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows;
using DwemerDistro.Launcher.Wpf.Services;

namespace DwemerDistro.Launcher.Wpf.Views;

/// <summary>
/// Shows one mod's release changelog. It opens straight away with a loading line and fills in when the notes
/// arrive; closing it cancels a load still in progress.
/// </summary>
public partial class ModChangelogWindow : Window
{
    private readonly CancellationTokenSource _cancellation = new();
    private string? _releaseUrl;

    internal ModChangelogWindow(string modName, Func<CancellationToken, Task<ModChangelog?>> load)
    {
        InitializeComponent();
        Title = $"{modName} changelog";
        TitleTextBlock.Text = Title;
        Loaded += async (_, _) => await ShowChangelogAsync(modName, load);
        Closed += (_, _) => _cancellation.Cancel();
    }

    private async Task ShowChangelogAsync(string modName, Func<CancellationToken, Task<ModChangelog?>> load)
    {
        ModChangelog? changelog;
        try
        {
            changelog = await load(_cancellation.Token);
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidDataException or System.Text.Json.JsonException)
        {
            StatusTextBlock.Text = $"Couldn't load the changelog. {error.Message}";
            return;
        }

        if (changelog is null)
        {
            StatusTextBlock.Text = $"{modName} has no published release yet.";
            return;
        }

        TitleTextBlock.Text = $"{changelog.Title} changelog";
        StatusTextBlock.Text = changelog.IsBetaFallback
            ? $"{modName} has no beta release yet. Showing the latest release."
            : string.Empty;
        StatusTextBlock.Visibility = changelog.IsBetaFallback ? Visibility.Visible : Visibility.Collapsed;
        // Release notes put the list straight under "**Changelog:**"; a blank line lets it render as a list.
        var body = Regex.Replace(changelog.Body.Replace("\r\n", "\n"), @"(?m)^(?![-*] )(\S.*)\n(?=[-*] )", "$1\n\n");
        foreach (var chunk in AssistantMarkdown.SplitChunks(body))
        {
            NotesBox.Document.Blocks.AddRange(AssistantMarkdown.RenderChunk(chunk));
        }

        NotesBox.ScrollToHome();

        if (AssistantMarkdown.IsSafeLink(changelog.Url, out _))
        {
            _releaseUrl = changelog.Url;
            GitHubButton.IsEnabled = true;
        }
    }

    private void GitHubButton_Click(object sender, RoutedEventArgs e)
    {
        if (_releaseUrl is not null)
        {
            Process.Start(new ProcessStartInfo(_releaseUrl) { UseShellExecute = true });
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
