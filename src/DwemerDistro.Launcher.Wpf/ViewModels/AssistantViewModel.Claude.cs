using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DwemerDistro.Launcher.Wpf.Services;

namespace DwemerDistro.Launcher.Wpf.ViewModels;

/// <summary>One choice of the Provider picker. An unavailable one is listed, but cannot be chosen, and says why.</summary>
public sealed record AssistantProviderOption(string Id, string DisplayName, bool IsAvailable, string Note)
{
    public string Label => IsAvailable ? DisplayName : DisplayName + " (coming later)";
    public override string ToString() => Label;
}

/// <summary>
/// Local Claude Code as a second assistant engine. The session, tools, approval cards, live runs and Stop are the same
/// Core bridge and handlers ChatGPT uses; only the model runs differently: each turn is one <c>claude.exe</c> process
/// (<see cref="ClaudeTurnProcess"/>) signed in with the user's own Claude account, whose only tools are Core's broker tools
/// through <see cref="AssistantMcpRelay"/>. Claude chats have their own task reference (task.claude.json), their own
/// History entries (provider <c>claude</c>) and a private local transcript; the ChatGPT reference and history are untouched.
/// </summary>
public sealed partial class AssistantViewModel
{
    internal const string ChatGptProviderId = "chatgpt";
    internal const string ClaudeProviderId = "claude";
    internal const string OpenRouterProviderId = "openrouter";
    // The provider name Claude's task reference and History entries carry; ChatGPT's come from Core's agent status (codex).
    internal const string ClaudeCatalogProvider = "claude";
    internal const string CodexCatalogProvider = "codex";
    internal const string ClaudeEngine = "claude";
    internal const string ClaudeRole = "Claude";
    internal const string ClaudeCoreTooOldText = "Update DwemerDistro Core to use Claude. Run Update Distro in Settings, then Connect again.";
    internal const string ClaudeDefaultModel = "claude-sonnet-5-5";

    internal static readonly AssistantModelOption[] ClaudeModels =
    [
        new("claude-haiku-5-5", "Claude Haiku 5.5"),
        new("claude-sonnet-5-5", "Claude Sonnet 5.5"),
        new("claude-opus-5-5", "Claude Opus 5.5"),
        new("claude-fable-5-2", "Claude Fable 5.2")
    ];

    private readonly IAssistantStateStore _codexStore;
    private readonly IAssistantStateStore? _claudeStore;
    private readonly ClaudeChatStore? _claudeChats;
    private readonly Func<CancellationToken, Task<ClaudeCodeStatus>>? _claudeStatus;
    private readonly ProcessRunner? _claudeRunner;
    private AssistantProviderOption _selectedProvider = null!;
    private ClaudeCodeStatus? _claudeCode;
    private int _claudeStatusCheck;
    private bool _claudeStatusChecking;
    private string _claudeStatusText = "Not checked";
    // The broker's tools for the open Claude thread, from ddistro/external/thread/start or resume, passed verbatim to the relay.
    private JsonElement _claudeTools;
    private string _localAssistantInstructions = string.Empty;
    private ClaudeChat? _claudeChat;
    // The running local-CLI turn: Claude Code or Antigravity, whichever provider is open.
    private IExternalCliTurn? _claudeTurn;
    private string? _claudeTurnId;
    private bool _claudeStopRequested;

    public ObservableCollection<AssistantProviderOption> Providers { get; } = [];

    /// <summary>The engine for this tab. Changing it is a request: refused (and reverted) unless the tab is idle.</summary>
    public AssistantProviderOption SelectedProvider
    {
        get => _selectedProvider;
        set
        {
            if (value is null || ReferenceEquals(value, _selectedProvider)) return;
            _ = SwitchProviderAsync(value);
        }
    }

    public bool IsClaude => _selectedProvider.Id == ClaudeProviderId;

    /// <summary>Switching providers waits until nothing connects, responds, runs, applies, exports or loads.</summary>
    public bool CanSwitchProvider => CanSwitchChat && _claudeTurn is null && _actionRunningId is null && State != AssistantState.Checking;

    public string AccountLabelText => IsClaude ? "Claude Code" : IsAntigravity ? "Antigravity" : IsOpenRouter ? "Key" : "Account";

    /// <summary>ChatGPT's in-launcher sign-in; Claude Code signs in on its own, in a terminal, and OpenRouter uses a global API key.</summary>
    public bool IsChatGptSignInShown => !IsExternalEngine;

    /// <summary>Local Claude Code readiness: found, new enough, signed in with a Claude account. Never the account's identity.</summary>
    public string ClaudeStatusText { get => _claudeStatusText; private set => SetProperty(ref _claudeStatusText, value); }

    public bool IsClaudeStatusChecking { get => _claudeStatusChecking; private set => SetProperty(ref _claudeStatusChecking, value); }

    public string ProviderHint => IsClaude
        ? "Claude runs with Claude Code on this PC and your own Claude sign-in. DwemerDistro gives it only its own tools, with the same approvals."
        : IsAntigravity
        ? "Antigravity runs Google's Antigravity CLI on this PC with your own Google sign-in. DwemerDistro gives it only its own tools, with the same approvals."
        : IsOpenRouter
        ? "OpenRouter runs inside DwemerDistro with an OpenRouter key from API Keys. The key stays in DwemerDistro; the model gets only DwemerDistro's tools, with the same approvals."
        : "ChatGPT runs Codex inside DwemerDistro with your ChatGPT sign-in.";

    private string AgentRole => IsClaude ? ClaudeRole : IsAntigravity ? AntigravityRole : IsOpenRouter ? OpenRouterRole : "Codex";

    // Where a deleted chat's conversation lived, for the delete card and its outcome.
    private string ChatHome => IsLocalCli ? "DwemerDistro and this launcher" : IsOpenRouter ? "DwemerDistro" : "Codex";

    private void InitializeProviders()
    {
        Providers.Add(new AssistantProviderOption(ClaudeProviderId, "Claude", _claudeStore is not null && _claudeStatus is not null && _claudeRunner is not null,
            "Claude is not available in this launcher build."));
        Providers.Add(new AssistantProviderOption(ChatGptProviderId, "ChatGPT", true, string.Empty));
        Providers.Add(new AssistantProviderOption(AntigravityProviderId, "Antigravity",
            _antigravityStore is not null && _antigravityChats is not null && _antigravityStatus is not null && _claudeRunner is not null,
            "Antigravity is not available in this launcher build."));
        Providers.Add(new AssistantProviderOption(OpenRouterProviderId, "OpenRouter",
            _openRouterStore is not null && _openRouterChats is not null && _openRouterKeySource is not null,
            "OpenRouter is not available in this launcher build."));
        // ChatGPT stays the default; the list order is only how the picker shows them.
        _selectedProvider = Providers.First(option => option.Id == ChatGptProviderId);
    }

    private async Task SwitchProviderAsync(AssistantProviderOption option)
    {
        var previous = _selectedProvider;
        if (!option.IsAvailable || !CanSwitchProvider)
        {
            StatusDetail = !option.IsAvailable ? option.Note : "Switch providers when nothing is connecting, responding, running or exporting.";
            // The picker shows the provider in use again.
            _ = _dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(SelectedProvider)));
            return;
        }

        var reconnect = _client is not null;
        ClearAttachments();
        await EndSessionAsync(AssistantState.NotChecked, $"Switching to {option.DisplayName}…");
        if (!ReferenceEquals(_selectedProvider, previous)) return;
        // The open chat stays saved and in History under its own provider; nothing is carried to the other one.
        UpsertCurrentEntry(null);
        _selectedProvider = option;
        _store = option.Id switch
        {
            ClaudeProviderId => _claudeStore!,
            AntigravityProviderId => _antigravityStore!,
            OpenRouterProviderId => _openRouterStore!,
            _ => _codexStore
        };
        _provider = option.Id switch
        {
            ClaudeProviderId => ClaudeCatalogProvider,
            AntigravityProviderId => AntigravityCatalogProvider,
            OpenRouterProviderId => OpenRouterCatalogProvider,
            _ => CodexCatalogProvider
        };
        ResetChatState();
        Models.Clear();
        if (IsLocalCli) foreach (var model in LocalModels) Models.Add(model);
        if (IsOpenRouter) foreach (var model in OpenRouterModels) Models.Add(model);
        SelectedModel = IsLocalCli ? LocalModels.First(model => model.Id == LocalDefaultModel)
            : IsOpenRouter ? OpenRouterModels.First(model => model.Id == OpenRouterDefaultModel) : null;
        ProviderText = option.DisplayName;
        // Claude Code's and Antigravity's readiness are separate: the other CLI's last check never shows here.
        _claudeCode = null;
        ClaudeStatusText = "Not checked";
        AccountText = IsLocalCli ? ClaudeStatusText : IsOpenRouter ? "Chosen from API Keys on Connect" : "Not connected";
        OnPropertyChanged(nameof(SelectedProvider));
        OnPropertyChanged(nameof(IsClaude));
        OnPropertyChanged(nameof(IsAntigravity));
        OnPropertyChanged(nameof(AccountLabelText));
        OnPropertyChanged(nameof(IsChatGptSignInShown));
        OnPropertyChanged(nameof(ProviderHint));
        RaiseOpenRouter();
        RefreshHistoryItems();
        SetState(AssistantState.NotChecked, $"{option.DisplayName} chats are separate from other providers' chats. Press Connect to open your {option.DisplayName} chat.");
        if (IsLocalCli) _ = RefreshClaudeStatusAsync();
        PushWebEngine();
        if (reconnect && !_isShutDown) await ConnectAsync();
    }

    /// <summary>Everything that belongs to the open chat, cleared; the saved references and History stay as they are.</summary>
    private void ResetChatState()
    {
        _taskId = null;
        _threadId = null;
        _threadToolRevision = 0;
        _supersededThreads = [];
        _earlierTasks = [];
        _pendingUpgrade = null;
        ClearRecovery();
        _upgradeFailedThread = null;
        UsageText = string.Empty;
        _shownThreadId = null;
        ResetHistory();
        _historyLoadPending = false;
        _canRollback = false;
        _canCheckOutcome = false;
        _pendingContinuation = null;
        _lastUserRequest = string.Empty;
        ClearFileRequest();
        HasChanges = false;
        OutcomeText = string.Empty;
        Transcript.Clear();
        TaskText = "No task yet";
        _claudeChat = null;
        _claudeTools = default;
        _localAssistantInstructions = string.Empty;
        // Another provider's or chat's key read and binding never carry over; a read still running is dropped when it returns.
        _openRouterChat = null;
        _openRouterKeyCheck++;
        _openRouterKeysLoading = false;
        _openRouterKeysRead = false;
        _openRouterKeysFailed = false;
        OpenRouterKeys.Clear();
        SetSelectedOpenRouterKey(null);
        OpenRouterKeyStatus = OpenRouterIdleText;
    }

    // --- Readiness ----------------------------------------------------------------------------

    /// <summary>
    /// Reads the open local CLI's state (Claude Code or Antigravity: installed, new enough, signed in) through its locator's
    /// metadata commands. No auth file is read, no model is called. A result for an earlier check or provider is ignored.
    /// </summary>
    private async Task<ClaudeCodeStatus?> RefreshClaudeStatusAsync()
    {
        if (LocalStatusSource is not { } source) return null;
        var check = ++_claudeStatusCheck;
        IsClaudeStatusChecking = true;
        ClaudeStatusText = $"Checking {LocalCliName} on this PC…";
        if (IsLocalCli && _client is null) AccountText = ClaudeStatusText;
        ClaudeCodeStatus status;
        try
        {
            status = await source(_lifetime.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            status = new ClaudeCodeStatus(ClaudeCodeState.Unavailable);
        }
        if (check != _claudeStatusCheck || _isShutDown) return null;
        IsClaudeStatusChecking = false;
        _claudeCode = status;
        ClaudeStatusText = DescribeLocalCli(status);
        if (IsLocalCli) AccountText = ClaudeStatusText;
        return status;
    }

    internal static string DescribeClaudeCode(ClaudeCodeStatus status) => status.State switch
    {
        ClaudeCodeState.Ready => "Ready" + (status.Version is { } version ? $" (version {version})" : string.Empty),
        ClaudeCodeState.NotFound => "Not installed",
        ClaudeCodeState.TooOld => "Update needed",
        ClaudeCodeState.SignedOut => "Not signed in with a Claude account",
        _ => "Could not be checked"
    };

    internal static string DescribeClaudeProblem(ClaudeCodeStatus status) => status.State switch
    {
        ClaudeCodeState.NotFound => "Claude Code is not installed on this PC. Install it from claude.com/code, sign in once in a terminal, then press Connect.",
        ClaudeCodeState.TooOld => $"This Claude Code is too old for DwemerDistro (version {ClaudeCodeLocator.MinimumVersion} or newer is needed). Run claude update, then press Connect.",
        ClaudeCodeState.SignedOut => "Claude Code is not signed in with a Claude account. Run claude in a terminal and sign in with your Claude account, then press Connect.",
        _ => "Claude Code could not be checked. Make sure claude --version works in a terminal, then press Connect."
    };

    /// <summary>
    /// Connect's local-CLI gate: Core must offer the external engine with Claude (or Antigravity), and the local CLI must be
    /// ready. Neither needs a ChatGPT account. False means the state already says what to do.
    /// </summary>
    private async Task<bool> CheckClaudeReadyAsync(JsonElement capabilities)
    {
        var provider = _selectedProvider;
        var features = Prop(capabilities, "features");
        var engines = Prop(Prop(capabilities, "assistant_external_engine"), "engines");
        var offered = AssistantCliService.GetBool(features, "assistant_external_engine") && engines.ValueKind == JsonValueKind.Array
                      && engines.EnumerateArray().Any(engine => engine.ValueKind == JsonValueKind.String && engine.GetString() == LocalEngine);
        if (!offered || _toolRevision == 0)
        {
            SetState(AssistantState.RuntimeAbsent, IsAntigravity ? AntigravityCoreTooOldText : ClaudeCoreTooOldText);
            return false;
        }
        SetState(AssistantState.Checking, $"Checking {LocalCliName} on this PC…");
        var status = await RefreshClaudeStatusAsync();
        if (!ReferenceEquals(provider, _selectedProvider) || _isShutDown || status is null) return false;
        if (status.State != ClaudeCodeState.Ready)
        {
            SetState(AssistantState.Error, DescribeLocalProblem(status));
            StatusText = LocalCliName + " not ready";
            return false;
        }
        return true;
    }

    // --- Session and thread -------------------------------------------------------------------

    /// <summary>
    /// After <c>initialize</c> with <c>ddistroEngine:"claude"</c>: no account read, no model list, no sign-in. Opens or
    /// resumes the chat's external thread, then becomes Ready like a ChatGPT session.
    /// </summary>
    private async Task StartClaudeSessionAsync(CodexAppServerClient client)
    {
        AccountText = ClaudeStatusText;
        var previous = SelectedModel?.Id;
        Models.Clear();
        foreach (var model in LocalModels) Models.Add(model);
        await EnsureClaudeThreadAsync(client);
        if (!ReferenceEquals(_client, client)) return;
        // The chat's own saved model wins; the picker's previous choice only seeds a new chat.
        var preferred = _claudeChat?.Model is { } saved && LocalModels.Any(model => model.Id == saved) ? saved : previous ?? LocalDefaultModel;
        SelectedModel = LocalModels.FirstOrDefault(model => model.Id == preferred) ?? LocalModels.First(model => model.Id == LocalDefaultModel);
        await LoadRecoveryAsync(client, supplyContext: true);
        if (!ReferenceEquals(_client, client)) return;
        RememberConnection(reconnectOnStartup: true);
        SetState(AssistantState.Ready, ReadyText());
        if (_pendingContinuation is { } continuation)
        {
            _pendingContinuation = null;
            await StartTurnAsync(continuation);
        }
        else
        {
            await RefreshChangesAsync();
        }
    }

    private async Task EnsureClaudeThreadAsync(CodexAppServerClient client)
    {
        JsonElement result = default;
        var resumed = false;
        if (_threadId is { } existing)
        {
            try
            {
                result = await client.RequestAsync("ddistro/external/thread/resume", new JsonObject { ["threadId"] = existing }, RpcTimeout);
                resumed = true;
            }
            catch (AppServerException) when (client.IsConnected)
            {
                AddSystem($"DwemerDistro could not resume this {LocalProviderName} chat (it may have been forgotten), so a new {LocalProviderName} chat was started. " +
                          "The earlier one stays in History.");
            }
        }
        if (!resumed)
            result = await client.RequestAsync("ddistro/external/thread/start", new JsonObject { ["engine"] = LocalEngine }, RpcTimeout);
        var threadId = AssistantCliService.GetString(result, "threadId");
        if (!Guid.TryParseExact(threadId, "D", out _) || AssistantCliService.GetString(result, "engine") != LocalEngine)
            throw new AppServerException(0, $"DwemerDistro did not open a {LocalProviderName} chat.");
        if (resumed && threadId != _threadId) throw new AppServerException(0, "DwemerDistro resumed a different chat than this one.");
        var tools = Prop(result, "tools");
        try
        {
            if (AssistantMcpRelay.ParseTools(tools).Count == 0) throw new ArgumentException("No tools.");
        }
        catch (ArgumentException)
        {
            throw new AppServerException(0, $"DwemerDistro did not declare usable tools for {LocalProviderName}, so the session was closed.");
        }
        _claudeTools = tools.Clone();
        // Core supplies the same base and mod lookup rules it uses for its own engines. Older versions omit them.
        _localAssistantInstructions = AssistantCliService.GetString(result, "assistantInstructions");
        if (!resumed && _threadId is { } replaced && replaced != threadId) KeepSuperseded(replaced);
        _threadToolRevision = _toolRevision;
        _threadId = threadId;
        SaveReference();
        OnPropertyChanged(nameof(HasReadTools));

        if (_shownThreadId != threadId || _claudeChat?.ThreadId != threadId)
        {
            ResetHistory();
            var saved = resumed ? LocalChats?.Load(threadId) : null;
            if (resumed && saved is null)
                AddSystem($"The launcher's local copy of this {LocalProviderName} chat is missing or unreadable, so its earlier messages cannot be shown. " +
                          $"{LocalProviderName} starts a fresh session for it and will not remember them.");
            // Antigravity names its own session on the first turn; until then this placeholder is never sent.
            _claudeChat = saved ?? new ClaudeChat(ClaudeChat.CurrentVersion, threadId, Guid.NewGuid().ToString("D"), false,
                SelectedModel?.Id ?? LocalDefaultModel, []);
            if (saved is not null)
            {
                // Restored before the save below, so the picker's previous choice never overwrites this chat's model.
                if (LocalModels.FirstOrDefault(model => model.Id == saved.Model) is { } savedModel) SelectedModel = savedModel;
                Transcript.Clear();
                foreach (var message in saved.Messages) AddItem(new AssistantTranscriptItem(message.Role, message.Text));
            }
            _historyThreadId = threadId;
            // The local copy is shown whole; there are no Codex pages to load.
            _historyUnavailable = true;
            RaiseHistory();
            SaveClaudeChat();
        }
        _shownThreadId = threadId;
    }

    /// <summary>
    /// Claude Code created this chat's session (its init reported the requested id), so later turns must resume it. Saved
    /// now, not when the turn ends, so a crash or abort mid-turn never leads to reusing the id for a new session. Recorded
    /// even after the session closed or another chat was opened; only this chat's own record, and only for its own id.
    /// </summary>
    internal void RecordClaudeSessionStarted(string threadId, string sessionId) =>
        RecordLocalSessionStarted(_claudeChats, threadId, sessionId, sessionId);

    /// <summary>
    /// The local CLI made or loaded <paramref name="reportedId"/> for the chat whose record names <paramref name="requestedId"/>
    /// (the same id for Claude; Antigravity replaces the placeholder with its own). <paramref name="chats"/> is the store the
    /// turn started with, so a provider switch mid-turn never writes the record into the other provider's folder.
    /// </summary>
    internal void RecordLocalSessionStarted(ClaudeChatStore? chats, string threadId, string requestedId, string reportedId)
    {
        if (chats is null || _isShutDown) return;
        if (_claudeChat is { } open && open.ThreadId == threadId && ReferenceEquals(chats, LocalChats))
        {
            if (open.SessionStarted || open.SessionId != requestedId) return;
            _claudeChat = open with { SessionId = reportedId, SessionStarted = true };
            if (_threadId == threadId)
            {
                SaveClaudeChat();
                return;
            }
        }
        if (chats.Load(threadId) is { SessionStarted: false } saved && saved.SessionId == requestedId)
            chats.Save(saved with { SessionId = reportedId, SessionStarted = true });
    }

    internal const string ClaudeSessionReplacedText =
        "Claude Code no longer has this chat's earlier session, so Claude started a fresh session for it. The earlier messages " +
        "stay shown here, but Claude does not remember them.";

    internal const string AntigravitySessionReplacedText =
        "Antigravity no longer has this chat's earlier session, so it started a fresh session for it. The earlier messages " +
        "stay shown here, but Antigravity does not remember them.";

    internal const string AntigravitySessionMissingText =
        "Antigravity no longer has this chat's earlier session, so the message was not answered. Send it again to continue in a " +
        "fresh Antigravity session; the earlier messages stay shown here, but Antigravity will not remember them.";

    internal const string ClaudeSessionMissingText =
        "Claude Code no longer has this chat's earlier session, so the message was not answered. Send it again to continue in a " +
        "fresh Claude session; the earlier messages stay shown here, but Claude will not remember them.";

    /// <summary>
    /// Claude Code said <paramref name="chat"/>'s session does not exist, so the chat gets a new, not yet started session id;
    /// its messages, model and thread stay. Only this chat's own record, and only while it still names that session: the open
    /// chat (saved at once when it is shown), or else its saved file. Returns the open, shown chat's new record, else null.
    /// </summary>
    internal ClaudeChat? ForgetMissingClaudeSession(ClaudeChat chat)
    {
        if (LocalChats is not { } chats || _isShutDown) return null;
        var sessionId = Guid.NewGuid().ToString("D");
        if (_claudeChat is { } open && open.ThreadId == chat.ThreadId)
        {
            if (open.SessionId != chat.SessionId || !open.SessionStarted) return null;
            _claudeChat = open with { SessionId = sessionId, SessionStarted = false };
            if (_threadId == chat.ThreadId)
            {
                SaveClaudeChat();
                return _claudeChat;
            }
        }
        if (chats.Load(chat.ThreadId) is { SessionStarted: true } saved && saved.SessionId == chat.SessionId)
            chats.Save(saved with { SessionId = sessionId, SessionStarted = false });
        return null;
    }

    /// <summary>Saves the shown conversation of the open Claude chat (bounded), with its session and model.</summary>
    private void SaveClaudeChat()
    {
        if (LocalChats is not { } chats || _claudeChat is not { } chat || _threadId != chat.ThreadId || _isShutDown) return;
        var shown = Transcript.Where(item => ClaudeChat.Roles.Contains(item.Role) && item.Text.Length > 0)
            .Select(item => new ClaudeChatMessage(item.Role, item.Text)).ToArray();
        // The store keeps a bounded copy; the in-memory chat matches it, so Export never claims more than was kept.
        _claudeChat = ClaudeChatStore.Bound(chat with { Messages = shown, Model = SelectedModel?.Id ?? chat.Model });
        if (!chats.Save(_claudeChat))
            HistoryStatus = $"This {LocalProviderName} chat's local copy could not be saved, so a reopened chat may not show its latest messages.";
    }

    // --- Turns --------------------------------------------------------------------------------

    /// <summary>
    /// One Claude turn: Core's <c>ddistro/external/turn/start</c> (the same model-turn reservation, queue and Stop as a
    /// Codex turn), then this turn's relay and <c>claude.exe</c>. Core's <c>turn/completed</c> stays authoritative for the
    /// UI; the process ends the turn with <c>ddistro/external/turn/end</c>. A turn that never started is reported unsent.
    /// </summary>
    private async Task StartClaudeTurnAsync(CodexAppServerClient client, AssistantTurnRunner turns, JsonArray input)
    {
        var threadId = _threadId!;
        var generation = _sessionGeneration;
        if (_claudeCode is not { State: ClaudeCodeState.Ready } code || _claudeRunner is null || _claudeChat is not { } chat)
        {
            AddSystem($"The message was not sent: {LocalCliName} is not ready. Disconnect and Connect to check it again.");
            SetState(AssistantState.Ready);
            return;
        }
        var model = SelectedModel is { } selected && LocalModels.Any(option => option.Id == selected.Id) ? selected.Id : LocalDefaultModel;
        _claudeStopRequested = false;
        SaveClaudeChat();

        await turns.StartAsync(threadId, new JsonObject { ["threadId"] = threadId }, "ddistro/external/turn/start");
        var turnId = turns.ActiveTurnId;
        if (!ReferenceEquals(_client, client) || generation != _sessionGeneration) return;
        // Stop pressed before the turn had an id: the runner interrupts it as soon as the id arrives; nothing is launched.
        if (_claudeStopRequested || turnId is null) return;
        await LaunchClaudeProcessAsync(client, generation, threadId, turnId, code, chat, model, input, recovering: false);
    }

    /// <summary>
    /// Starts <c>claude.exe</c> and its relay for Core's turn <paramref name="turnId"/>. <paramref name="recovering"/> marks the
    /// one fresh-session start after Claude Code reported the chat's session missing; that start is never repeated.
    /// </summary>
    private async Task LaunchClaudeProcessAsync(CodexAppServerClient client, int generation, string threadId, string turnId, ClaudeCodeStatus code,
        ClaudeChat chat, string model, JsonArray input, bool recovering)
    {
        IExternalCliTurn process;
        var chats = LocalChats;
        try
        {
            var relay = AssistantMcpRelay.Start(_claudeTools, threadId, turnId, AssistantMcpRelay.ForBroker(client));
            var instructions = InstructionsFor(ActiveToolRevision);
            if (_localAssistantInstructions.Length > 0)
                instructions = _localAssistantInstructions + "\n\n" + instructions;
            void Notify(string method, JsonElement parameters) => Post(generation, () => OnNotification(method, parameters));
            if (IsAntigravity)
            {
                var request = new AntigravityTurnRequest(code.ExecutablePath, chat.SessionId, chat.SessionStarted, model, instructions, input);
                process = AntigravityTurnProcess.Start(request, relay, threadId, turnId, Notify, _claudeRunner!, chats?.LocalAppDataDirectory,
                    session => _dispatcher.BeginInvoke(() => RecordLocalSessionStarted(chats, threadId, chat.SessionId, session)));
            }
            else
            {
                var request = new ClaudeTurnRequest(code.ExecutablePath, chat.SessionId, chat.SessionStarted, model, null, instructions, input);
                process = ClaudeTurnProcess.Start(request, relay, threadId, turnId, Notify, _claudeRunner!, chats?.LocalAppDataDirectory,
                    session => _dispatcher.BeginInvoke(() => RecordLocalSessionStarted(chats, threadId, session, session)));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.ComponentModel.Win32Exception or System.Net.Sockets.SocketException)
        {
            if (_claudeTurnId == turnId)
            {
                _claudeTurn = null;
                _claudeTurnId = null;
            }
            AddSystem(LocalCliName + " could not start: " + Shorten(ex.Message, 200));
            await EndExternalTurnAsync(client, threadId, turnId, "failed");
            RaiseCommands();
            return;
        }
        _claudeTurn = process;
        _claudeTurnId = turnId;
        RaiseCommands();
        if (_claudeStopRequested) process.Stop();
        _ = FinishClaudeTurnAsync(client, generation, threadId, turnId, process, code, chat, model, input, recovering);
    }

    private async Task FinishClaudeTurnAsync(CodexAppServerClient client, int generation, string threadId, string turnId,
        IExternalCliTurn process, ClaudeCodeStatus code, ClaudeChat chat, string model, JsonArray input, bool recovered)
    {
        var result = await process.Completion;
        // Once Claude Code reported this session, later turns resume it, even if this session has since closed. Only an
        // allowed init proves that: a session id echoed by a refused init or a failed start was never created.
        if (!chat.SessionStarted && result.SessionReported && _claudeChat?.ThreadId == chat.ThreadId && _claudeChat.SessionId == chat.SessionId)
            _claudeChat = _claudeChat with { SessionId = result.SessionId.Length > 0 ? result.SessionId : chat.SessionId, SessionStarted = true };

        if (result.Outcome == ClaudeTurnOutcome.SessionMissing && chat.SessionStarted)
        {
            var fresh = ForgetMissingClaudeSession(chat);
            // Claude Code ran nothing (no init, no model turn), so this same message goes once more, to the fresh session, in
            // the same Core turn: only while it is still this session's running turn, not stopped, and never a second time.
            if (fresh is not null && !recovered && ReferenceEquals(_claudeTurn, process) && ReferenceEquals(_client, client)
                && generation == _sessionGeneration && !_isShutDown && !_claudeStopRequested && _threadId == threadId
                && _turns?.ActiveTurnId == turnId)
            {
                AddSystem(IsAntigravity ? AntigravitySessionReplacedText : ClaudeSessionReplacedText);
                SaveClaudeChat();
                await LaunchClaudeProcessAsync(client, generation, threadId, turnId, code, fresh, model, input, recovering: true);
                return;
            }
            result = result with { Message = IsAntigravity ? AntigravitySessionMissingText : ClaudeSessionMissingText };
        }

        if (ReferenceEquals(_claudeTurn, process))
        {
            _claudeTurn = null;
            _claudeTurnId = null;
        }

        // A user Stop already interrupted the turn through Core, and a broker turn/completed already ended it.
        if (result.Outcome != ClaudeTurnOutcome.Stopped)
            await EndExternalTurnAsync(client, threadId, turnId, result.Outcome == ClaudeTurnOutcome.Completed ? "completed" : "failed");
        if (generation != _sessionGeneration || _isShutDown)
        {
            SaveClaudeChat();
            return;
        }
        switch (result.Outcome)
        {
            case ClaudeTurnOutcome.SignInNeeded:
                AddSystem(result.Message);
                _claudeCode = null;
                ClaudeStatusText = DescribeLocalCli(new ClaudeCodeStatus(ClaudeCodeState.SignedOut));
                AccountText = ClaudeStatusText;
                break;
            case ClaudeTurnOutcome.Refused or ClaudeTurnOutcome.Failed or ClaudeTurnOutcome.SessionMissing:
                AddSystem(result.Message);
                break;
        }
        SaveClaudeChat();
        RaiseCommands();
    }

    /// <summary>
    /// Ends the external turn in Core. Already ended (-32001) is fine; any other refusal asks Core to interrupt it, so the
    /// model-turn reservation is never left held. Nothing is retried beyond that, and no tool call is replayed.
    /// </summary>
    private async Task EndExternalTurnAsync(CodexAppServerClient client, string threadId, string turnId, string status)
    {
        if (!client.IsConnected) return;
        try
        {
            await client.RequestAsync("ddistro/external/turn/end", new JsonObject { ["threadId"] = threadId, ["turnId"] = turnId, ["status"] = status }, RpcTimeout);
            return;
        }
        catch (AppServerException ex) when (ex.Code == -32001)
        {
            return;
        }
        catch (AppServerException)
        {
        }
        try
        {
            await client.RequestAsync("turn/interrupt", new JsonObject { ["threadId"] = threadId, ["turnId"] = turnId }, RpcTimeout);
        }
        catch (AppServerException ex)
        {
            if (client.IsConnected) AddSystem("DwemerDistro did not confirm the end of this response: " + Shorten(ex.Message, 160) + " Press Stop to end it.");
        }
    }

    /// <summary>Ends the running Claude process now: the relay is revoked first, so no further tool call reaches Core.</summary>
    private void StopClaudeProcess()
    {
        _claudeStopRequested = true;
        _claudeTurn?.Stop();
    }

    /// <summary>Core's turn/completed for the running Claude turn ends the process, whatever the process thinks.</summary>
    private void OnExternalTurnCompleted(string threadId, string turnId)
    {
        if (_claudeTurn is { } running && threadId == _threadId && (turnId.Length == 0 || turnId == _claudeTurnId)) running.Stop();
    }

    // --- Export -------------------------------------------------------------------------------

    /// <summary>The open Claude chat as Markdown, from the launcher's local copy (Core keeps no Claude transcript).</summary>
    internal const string ClaudePartialExportText =
        "This is only the part of the chat the launcher kept locally: older messages were dropped or long ones shortened, as marked.";

    internal static string BuildClaudeExport(string title, IEnumerable<ClaudeChatMessage> messages, DateTimeOffset now, bool partial = false,
        string provider = ClaudeRole)
    {
        var builder = new StringBuilder();
        builder.Append("# ").AppendLine(title).AppendLine();
        builder.Append("Exported from the DwemerDistro Launcher on ").Append(now.ToString("yyyy-MM-dd HH:mm 'UTC'"))
            .AppendLine($". Local {provider} chat, from the launcher's own copy.").AppendLine();
        if (partial) builder.AppendLine(ClaudePartialExportText).AppendLine();
        foreach (var message in messages.Where(message => message.Role == "You" || message.Role == provider))
            builder.Append("## ").AppendLine(message.Role).AppendLine().AppendLine(message.Text.TrimEnd()).AppendLine();
        return builder.ToString();
    }
}
