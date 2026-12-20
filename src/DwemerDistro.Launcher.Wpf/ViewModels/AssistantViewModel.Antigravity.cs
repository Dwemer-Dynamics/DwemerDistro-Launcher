using DwemerDistro.Launcher.Wpf.Services;

namespace DwemerDistro.Launcher.Wpf.ViewModels;

/// <summary>
/// Google's Antigravity CLI as a third assistant engine, run like Claude: each turn is one local <c>agy.exe acp</c>
/// process (<see cref="AntigravityTurnProcess"/>) signed in with the user's own Google account, whose only tools are
/// Core's broker tools through <see cref="AssistantMcpRelay"/>. It shares Claude's local-CLI flow (thread, relay, local
/// chat copy, Stop) with its own task reference (task.antigravity.json), History entries (provider <c>antigravity</c>)
/// and local chat folder.
/// </summary>
public sealed partial class AssistantViewModel
{
    internal const string AntigravityProviderId = "antigravity";
    internal const string AntigravityCatalogProvider = "antigravity";
    internal const string AntigravityEngine = "antigravity";
    internal const string AntigravityRole = "Antigravity";
    internal const string AntigravityCoreTooOldText =
        "Update DwemerDistro Core to use Antigravity. Run Update Distro in Settings > First-Time Setup, then Connect again.";
    internal const string AntigravityDefaultModel = AntigravityTurnProcess.AntigravityDefaultModel;

    /// <summary>Antigravity's own default first; the rest are used only when the signed-in account offers them.</summary>
    internal static readonly AssistantModelOption[] AntigravityModels =
    [
        new(AntigravityDefaultModel, "Antigravity default"),
        new("gemini-4-neon-xhigh", "Gemini 4 Neon"),
        new("gemini-4-carbon-high", "Gemini 4 Carbon"),
        new("gemini-helium-xhigh", "Gemini Helium"),
        new("gemini-4-hydrogen-xhigh", "Gemini 4 Hydrogen"),
        new("gemini-4-argon-high", "Gemini 4 Argon"),
        new("gemini-3.8-flash-medium", "Gemini 3.8 Flash")
    ];

    private readonly IAssistantStateStore? _antigravityStore;
    private readonly ClaudeChatStore? _antigravityChats;
    private readonly Func<CancellationToken, Task<ClaudeCodeStatus>>? _antigravityStatus;

    public bool IsAntigravity => _selectedProvider.Id == AntigravityProviderId;

    /// <summary>A local CLI engine (Claude Code or Antigravity) that this launcher runs per turn.</summary>
    private bool IsLocalCli => IsClaude || IsAntigravity;

    private string LocalCliName => IsAntigravity ? "Antigravity" : "Claude Code";

    private string LocalProviderName => IsAntigravity ? "Antigravity" : "Claude";

    private string LocalEngine => IsAntigravity ? AntigravityEngine : ClaudeEngine;

    private AssistantModelOption[] LocalModels => IsAntigravity ? AntigravityModels : ClaudeModels;

    private string LocalDefaultModel => IsAntigravity ? AntigravityDefaultModel : ClaudeDefaultModel;

    private ClaudeChatStore? LocalChats => IsAntigravity ? _antigravityChats : _claudeChats;

    private Func<CancellationToken, Task<ClaudeCodeStatus>>? LocalStatusSource => IsAntigravity ? _antigravityStatus : _claudeStatus;

    internal static string DescribeAntigravityCli(ClaudeCodeStatus status) => status.State switch
    {
        ClaudeCodeState.SignedOut => "Not signed in with a Google account",
        _ => DescribeClaudeCode(status)
    };

    internal static string DescribeAntigravityProblem(ClaudeCodeStatus status) => status.State switch
    {
        ClaudeCodeState.NotFound => "Antigravity CLI is not installed on this PC. Install it from antigravity.google, run agy once in a terminal to sign in, then press Connect.",
        ClaudeCodeState.TooOld => $"This Antigravity CLI is too old for DwemerDistro (version {AntigravityCliLocator.MinimumVersion} or newer is needed). Run agy update, then press Connect.",
        ClaudeCodeState.SignedOut => "Antigravity CLI is not signed in. Run agy login in a terminal and sign in with your Google account, then press Connect.",
        _ => "Antigravity CLI could not be checked. Make sure agy --version works in a terminal, then press Connect."
    };

    private string DescribeLocalCli(ClaudeCodeStatus status) => IsAntigravity ? DescribeAntigravityCli(status) : DescribeClaudeCode(status);

    private string DescribeLocalProblem(ClaudeCodeStatus status) => IsAntigravity ? DescribeAntigravityProblem(status) : DescribeClaudeProblem(status);
}
