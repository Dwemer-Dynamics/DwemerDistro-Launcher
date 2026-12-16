using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DwemerDistro.Launcher.Wpf.Services;

/// <summary>A running local-CLI turn (Claude Code or Antigravity) as the assistant sees it: its result and Stop.</summary>
public interface IExternalCliTurn
{
    /// <summary>Completes once the process has exited and its relay and private files are gone. Never faults.</summary>
    Task<ClaudeTurnResult> Completion { get; }

    /// <summary>Revokes the relay and ends the whole process tree. Idempotent.</summary>
    void Stop();
}

/// <summary>
/// One Antigravity turn's inputs. <see cref="SessionId"/> is the ACP session to load when <see cref="Resume"/> is true;
/// otherwise a new session is made and its id reported. <see cref="Input"/> is the Codex-shaped user input array.
/// </summary>
public sealed record AntigravityTurnRequest(
    string ExecutablePath,
    string SessionId,
    bool Resume,
    string Model,
    string Instructions,
    JsonArray Input);

/// <summary>
/// Runs one Antigravity turn: <c>agy.exe acp</c> (Agent Client Protocol over stdio JSON-RPC), signed in with the user's
/// own Google account. The session gets this turn's <see cref="AssistantMcpRelay"/> as its MCP server, and the launcher
/// answers every permission request itself: only a DwemerDistro tool is allowed; anything else is rejected and the turn
/// is refused. The launcher never reads or passes a Google token.
/// </summary>
/// <remarks>
/// ACP has no system prompt, so DwemerDistro's instructions go first in each prompt. A built-in tool call (read, edit,
/// delete, move, search, execute or fetch) refuses the turn and kills the tree. The working folder holds only a fresh
/// <c>.agents/settings.json</c> that denies Antigravity's built-in commands, files and web access as a second layer.
/// </remarks>
public sealed class AntigravityTurnProcess : IExternalCliTurn, IAsyncDisposable
{
    /// <summary>Start-up, initialize and session set-up together (MCP connect included).</summary>
    internal static readonly TimeSpan InitTimeout = TimeSpan.FromSeconds(60);
    internal const int ProtocolVersion = 1;
    public const string InitTimeoutMessage = "Antigravity did not connect to DwemerDistro in time.";
    public const string JobUnavailableMessage = "Antigravity could not be started safely on this PC.";
    public const string RefusedMessage = "Antigravity tried to use tools DwemerDistro did not allow, so the response was stopped.";
    public const string SignInMessage = "Antigravity sign-in needed. Run agy once in a terminal to sign in with your Google account.";
    public const string FailedMessage = "Antigravity could not finish the response.";
    public const string TooOldMessage = "This Antigravity CLI cannot connect DwemerDistro's tools. Run agy update, then press Connect.";
    public const string NoImagesMessage = "This Antigravity CLI does not take images. Remove the image and send again.";
    public const string SessionMissingMessage = "Antigravity no longer has this chat's session, so the message was not answered.";

    /// <summary>ACP tool kinds of Antigravity's own tools. None is ever allowed; DwemerDistro's tools report <c>other</c>.</summary>
    internal static readonly string[] BuiltInToolKinds = ["read", "edit", "delete", "move", "search", "execute", "fetch"];

    /// <summary>Denies every built-in Antigravity tool for the turn's working folder. DwemerDistro's MCP tools stay allowed.</summary>
    internal const string WorkspaceSettings =
        "{\"permissions\":{\"deny\":[\"command(*)\",\"read_file(*)\",\"write_file(*)\",\"read_url(*)\",\"execute_url(*)\",\"download_url(*)\"]," +
        "\"allow\":[\"mcp(" + AssistantMcpRelay.ServerName + "/*)\"]}}";

    /// <summary>
    /// Inherited variables that would sign Antigravity in some other way than the user's own account (an API key, a
    /// service account, another project or endpoint) or inject code into it. Every <c>GEMINI_*</c>, <c>GOOGLE_*</c>,
    /// <c>CLOUDSDK_*</c> and <c>AGY_*</c> variable is removed too.
    /// </summary>
    internal static readonly string[] RemovedEnvironment = ["NODE_OPTIONS", "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY"];
    internal static readonly string[] RemovedEnvironmentPrefixes = ["GEMINI_", "GOOGLE_", "CLOUDSDK_", "AGY_"];

    private const int MaxMessageChars = 1024 * 1024;
    private static readonly Regex ModelPattern = new(@"^[A-Za-z0-9._\-]{1,64}\z");
    internal static readonly Regex SessionIdPattern = new(@"^[A-Za-z0-9._:-]{1,128}\z");

    private readonly AssistantMcpRelay _relay;
    private readonly ProcessRunner _runner;
    private readonly string _threadId;
    private readonly string _turnId;
    private readonly Action<string, JsonElement> _notify;
    private readonly Action<string>? _sessionStarted;
    private readonly TaskCompletionSource<ClaudeTurnResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<long, TaskCompletionSource<JsonElement>> _pending = [];
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _gate = new();
    private Process? _process;
    private WindowsJobObject? _job;
    private string _workDirectory = string.Empty;
    private long _nextId;
    private bool _stopped;
    private bool _finished;
    private string _sessionId = string.Empty;
    // Updates arrive for the active session only once it is set up; a load's replay of earlier messages is not shown again.
    private bool _streaming;
    private string? _openItemId;
    private readonly StringBuilder _openText = new();
    private int _itemCount;
    private string _refusalReason = string.Empty;

    private AntigravityTurnProcess(AssistantMcpRelay relay, ProcessRunner runner, string threadId, string turnId, Action<string, JsonElement> notify,
        Action<string>? sessionStarted)
    {
        _relay = relay;
        _runner = runner;
        _threadId = threadId;
        _turnId = turnId;
        _notify = notify;
        _sessionStarted = sessionStarted;
        relay.Notification += Forward;
    }

    public Task<ClaudeTurnResult> Completion => _completion.Task;

    /// <summary>
    /// Starts the turn. On any failure before the process runs, the relay is disposed and the exception propagates.
    /// <paramref name="sessionStarted"/> gets the ACP session id once, off the UI thread, as soon as Antigravity has made
    /// or loaded it: later turns load it from then on.
    /// </summary>
    public static AntigravityTurnProcess Start(AntigravityTurnRequest request, AssistantMcpRelay relay, string threadId, string turnId,
        Action<string, JsonElement> notify, ProcessRunner runner, string? localAppDataDirectory = null, Action<string>? sessionStarted = null)
    {
        var turn = new AntigravityTurnProcess(relay, runner, threadId, turnId, notify, sessionStarted);
        try
        {
            turn.Launch(request, localAppDataDirectory);
        }
        catch
        {
            turn.Cleanup();
            _ = relay.DisposeAsync().AsTask();
            throw;
        }
        _ = turn.RunAsync(request);
        return turn;
    }

    public void Stop()
    {
        lock (_gate) _stopped = true;
        EndTree();
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await Completion.ConfigureAwait(false);
    }

    /// <summary>Revokes the relay and kills the tree without marking the turn stopped by the user.</summary>
    private void EndTree()
    {
        _relay.Revoke();
        _job?.Terminate();
        _runner.TryKill(_process);
    }

    private void Launch(AntigravityTurnRequest request, string? localAppDataDirectory)
    {
        if (!ModelPattern.IsMatch(request.Model)) throw new ArgumentException("The Antigravity model name is not valid.");
        if (request.Resume && !SessionIdPattern.IsMatch(request.SessionId)) throw new ArgumentException("The Antigravity session id is not valid.");
        _workDirectory = EnsureWorkDirectory(localAppDataDirectory);
        File.WriteAllText(Path.Combine(_workDirectory, ".agents", "settings.json"), WorkspaceSettings, new UTF8Encoding(false));
        // No --dangerously-skip-permissions: every tool that needs approval asks this launcher, which allows only its own.
        string[] arguments = ["acp", "--disable-telemetry", "--include-default-customizations=false"];
        var startInfo = CreateStartInfo(request.ExecutablePath, arguments, _workDirectory, redirectInput: true);
        var process = new Process { StartInfo = startInfo };
        _job = WindowsJobObject.TryCreate() ?? throw new IOException(JobUnavailableMessage);
        process.Start();
        _process = process;
        if (!_job.TryAssign(process))
        {
            _runner.TryKill(process);
            throw new IOException(JobUnavailableMessage);
        }
        bool stopped;
        lock (_gate) stopped = _stopped;
        if (stopped) Stop();
    }

    private async Task RunAsync(AntigravityTurnRequest request)
    {
        var process = _process!;
        var result = new ClaudeTurnResult(ClaudeTurnOutcome.Failed, string.Empty, FailedMessage);
        var sessionReported = false;
        var stderr = DrainAsync(process.StandardError);
        var reader = ReadLoopAsync(process);
        try
        {
            result = await ConverseAsync(request, () => sessionReported = true).ConfigureAwait(false);
        }
        catch (AcpException ex) when (ex.SignIn)
        {
            result = new ClaudeTurnResult(ClaudeTurnOutcome.SignInNeeded, _sessionId, SignInMessage);
        }
        catch (AcpException)
        {
            result = new ClaudeTurnResult(ClaudeTurnOutcome.Failed, _sessionId, FailedMessage);
        }
        catch (TimeoutException)
        {
            result = new ClaudeTurnResult(ClaudeTurnOutcome.Failed, _sessionId, InitTimeoutMessage);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            result = new ClaudeTurnResult(ClaudeTurnOutcome.Failed, _sessionId, FailedMessage);
        }
        finally
        {
            lock (_gate) _finished = true;
            // One turn per process: once the prompt is answered (or failed) the tree ends, and the reader with it.
            EndTree();
            await ObserveAsync(reader).ConfigureAwait(false);
            await ObserveAsync(stderr).ConfigureAwait(false);
            CompleteOpenItem();
            bool stopped;
            lock (_gate) stopped = _stopped;
            if (_refusalReason.Length > 0)
                result = new ClaudeTurnResult(ClaudeTurnOutcome.Refused, _sessionId, RefusedMessage);
            else if (stopped && result.Outcome != ClaudeTurnOutcome.Completed)
                result = new ClaudeTurnResult(ClaudeTurnOutcome.Stopped, _sessionId, "Stopped.");
            result = result with { SessionReported = sessionReported };
            if (result.Outcome is ClaudeTurnOutcome.Refused) LauncherLogService.Operation($"Antigravity turn ended: Refused ({_refusalReason})");
            else if (result.Outcome is not ClaudeTurnOutcome.Completed) LauncherLogService.Operation("Antigravity turn ended: " + result.Outcome);
            _relay.Notification -= Forward;
            await _relay.DisposeAsync().ConfigureAwait(false);
            Cleanup();
            _completion.TrySetResult(result);
        }
    }

    /// <summary>initialize, then session/new or session/load, the model, and one session/prompt.</summary>
    private async Task<ClaudeTurnResult> ConverseAsync(AntigravityTurnRequest request, Action reported)
    {
        using var initTimer = new CancellationTokenSource(InitTimeout);
        try
        {
            return await ConverseAsync(request, reported, initTimer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (initTimer.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    private async Task<ClaudeTurnResult> ConverseAsync(AntigravityTurnRequest request, Action reported, CancellationToken setup)
    {
        var initialize = await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            // No file system or terminal is offered: the agent gets nothing from this launcher but the MCP relay.
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                ["terminal"] = false
            },
            ["clientInfo"] = new JsonObject { ["name"] = "dwemerdistro-launcher", ["version"] = "1" }
        }, setup).ConfigureAwait(false);
        var capabilities = Prop(initialize, "agentCapabilities");
        if (Prop(Prop(capabilities, "mcpCapabilities"), "http").ValueKind != JsonValueKind.True
            || request.Resume && Prop(capabilities, "loadSession").ValueKind != JsonValueKind.True)
            return new ClaudeTurnResult(ClaudeTurnOutcome.Failed, string.Empty, TooOldMessage);
        var takesImages = Prop(Prop(capabilities, "promptCapabilities"), "image").ValueKind == JsonValueKind.True;
        var prompt = BuildPrompt(request.Instructions, request.Input, takesImages);
        if (prompt is null) return new ClaudeTurnResult(ClaudeTurnOutcome.Failed, string.Empty, NoImagesMessage);

        JsonElement session;
        if (request.Resume)
        {
            try
            {
                session = await RequestAsync("session/load", SessionParams(request.SessionId), setup).ConfigureAwait(false);
            }
            catch (AcpException ex) when (!ex.SignIn)
            {
                return new ClaudeTurnResult(ClaudeTurnOutcome.SessionMissing, request.SessionId, SessionMissingMessage);
            }
            _sessionId = request.SessionId;
        }
        else
        {
            session = await RequestAsync("session/new", SessionParams(null), setup).ConfigureAwait(false);
            var created = AssistantCliService.GetString(session, "sessionId");
            if (!SessionIdPattern.IsMatch(created)) return new ClaudeTurnResult(ClaudeTurnOutcome.Failed, string.Empty, FailedMessage);
            _sessionId = created;
        }
        reported();
        _sessionStarted?.Invoke(_sessionId);
        await SelectModelAsync(session, request.Model, setup).ConfigureAwait(false);

        lock (_gate) _streaming = true;
        var outcome = await RequestAsync("session/prompt", new JsonObject { ["sessionId"] = _sessionId, ["prompt"] = prompt }, CancellationToken.None)
            .ConfigureAwait(false);
        return AssistantCliService.GetString(outcome, "stopReason") switch
        {
            "end_turn" => new ClaudeTurnResult(ClaudeTurnOutcome.Completed, _sessionId, string.Empty),
            "cancelled" => new ClaudeTurnResult(ClaudeTurnOutcome.Stopped, _sessionId, "Stopped."),
            _ => new ClaudeTurnResult(ClaudeTurnOutcome.Failed, _sessionId, FailedMessage)
        };
    }

    /// <summary>The working folder and this turn's relay as the session's only launcher-given MCP server. The bearer goes only on stdin.</summary>
    private JsonObject SessionParams(string? sessionId)
    {
        var parameters = new JsonObject
        {
            ["cwd"] = _workDirectory,
            ["mcpServers"] = new JsonArray(new JsonObject
            {
                ["type"] = "http",
                ["name"] = AssistantMcpRelay.ServerName,
                ["url"] = _relay.Endpoint,
                ["headers"] = new JsonArray(new JsonObject { ["name"] = "Authorization", ["value"] = "Bearer " + _relay.Bearer })
            })
        };
        if (sessionId is not null) parameters["sessionId"] = sessionId;
        return parameters;
    }

    /// <summary>
    /// Picks the chat's model when the session lists it and it is not already current. <c>default</c>, or a model the
    /// account does not offer, keeps Antigravity's own choice.
    /// </summary>
    private async Task SelectModelAsync(JsonElement session, string model, CancellationToken cancellationToken)
    {
        if (model == AntigravityDefaultModel) return;
        var models = Prop(session, "models");
        if (AssistantCliService.GetString(models, "currentModelId") == model) return;
        if (Prop(models, "availableModels") is not { ValueKind: JsonValueKind.Array } available
            || !available.EnumerateArray().Any(option => AssistantCliService.GetString(option, "modelId") == model))
        {
            LauncherLogService.Operation("Antigravity does not offer the chosen model; its default is used.");
            return;
        }
        try
        {
            await RequestAsync("session/set_model", new JsonObject { ["sessionId"] = _sessionId, ["modelId"] = model }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AcpException ex) when (!ex.SignIn)
        {
            LauncherLogService.Operation("Antigravity did not switch models; its default is used.");
        }
    }

    internal const string AntigravityDefaultModel = "default";

    // --- JSON-RPC over stdio ------------------------------------------------------------------

    private async Task<JsonElement> RequestAsync(string method, JsonObject parameters, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id;
        lock (_gate)
        {
            id = ++_nextId;
            _pending[id] = completion;
        }
        await SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters }).ConfigureAwait(false);
        using var registration = cancellationToken.Register(() => completion.TrySetCanceled());
        return await completion.Task.ConfigureAwait(false);
    }

    private async Task SendAsync(JsonObject message)
    {
        var process = _process ?? throw new InvalidOperationException();
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await process.StandardInput.WriteAsync(message.ToJsonString() + "\n").ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Reads stdout until it ends. When it ends, every request still waiting fails, so the turn always finishes.</summary>
    private async Task ReadLoopAsync(Process process)
    {
        try
        {
            var reader = new BoundedLineReader(process.StandardOutput);
            while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0) continue;
                JsonElement message;
                try
                {
                    using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 128 });
                    message = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    continue;
                }
                if (message.ValueKind != JsonValueKind.Object) continue;
                var method = AssistantCliService.GetString(message, "method");
                var hasId = message.TryGetProperty("id", out var id);
                if (method.Length == 0 && hasId) Answer(id, message);
                else if (method.Length > 0 && hasId) await HandleRequestAsync(id, method, Prop(message, "params")).ConfigureAwait(false);
                else if (method == "session/update") HandleUpdate(Prop(message, "params"));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or InvalidDataException)
        {
        }
        finally
        {
            List<TaskCompletionSource<JsonElement>> waiting;
            lock (_gate)
            {
                waiting = [.. _pending.Values];
                _pending.Clear();
            }
            foreach (var request in waiting) request.TrySetException(new IOException("Antigravity ended."));
        }
    }

    private void Answer(JsonElement id, JsonElement message)
    {
        if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var key)) return;
        TaskCompletionSource<JsonElement>? request;
        lock (_gate)
        {
            if (!_pending.Remove(key, out request)) return;
        }
        if (Prop(message, "error") is { ValueKind: JsonValueKind.Object } error)
        {
            var code = Prop(error, "code") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var parsed) ? parsed : 0;
            // -32000 is ACP's "authentication required"; the agent's own wording is matched only to choose launcher text.
            var signIn = code == -32000 || ClaudeStreamTranslator.LooksLikeSignIn(AssistantCliService.GetString(error, "message"));
            request.TrySetException(new AcpException(signIn));
            return;
        }
        request.TrySetResult(Prop(message, "result").Clone());
    }

    /// <summary>
    /// The agent's requests. A permission request is allowed once only for a DwemerDistro tool; anything else is rejected
    /// and refuses the turn. File and terminal requests were never offered and are refused.
    /// </summary>
    private async Task HandleRequestAsync(JsonElement id, string method, JsonElement parameters)
    {
        JsonObject reply;
        if (method == "session/request_permission")
        {
            var toolCall = Prop(parameters, "toolCall");
            var allowed = IsDwemerTool(toolCall);
            if (!allowed) Refuse("permission " + DescribeKind(AssistantCliService.GetString(toolCall, "kind")));
            var wanted = allowed ? "allow_once" : "reject_once";
            var option = Prop(parameters, "options") is { ValueKind: JsonValueKind.Array } options
                ? options.EnumerateArray().FirstOrDefault(choice => AssistantCliService.GetString(choice, "kind") == wanted)
                : default;
            var optionId = AssistantCliService.GetString(option, "optionId");
            reply = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["result"] = new JsonObject
                {
                    ["outcome"] = optionId.Length > 0
                        ? new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId }
                        : new JsonObject { ["outcome"] = "cancelled" }
                }
            };
        }
        else
        {
            reply = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(id.GetRawText()),
                ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Not offered by DwemerDistro." }
            };
        }
        try
        {
            await SendAsync(reply).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// A DwemerDistro tool: not one of Antigravity's built-in kinds, and its title names one of the tools the broker
    /// declared for this thread. The broker still decides everything about the call itself.
    /// </summary>
    private bool IsDwemerTool(JsonElement toolCall)
    {
        var kind = AssistantCliService.GetString(toolCall, "kind");
        if (BuiltInToolKinds.Contains(kind, StringComparer.Ordinal)) return false;
        var title = AssistantCliService.GetString(toolCall, "title");
        return _relay.ToolNames.Any(name => Regex.IsMatch(title, @"(^|[^A-Za-z0-9_-])(mcp_" + AssistantMcpRelay.ServerName + "_)?" + Regex.Escape(name) + @"($|[^A-Za-z0-9_-])"));
    }

    private void HandleUpdate(JsonElement parameters)
    {
        bool streaming;
        lock (_gate) streaming = _streaming && !_finished;
        var update = Prop(parameters, "update");
        var kind = AssistantCliService.GetString(update, "sessionUpdate");
        // A tool call is checked even during a load's replay: nothing built in may run for this launcher.
        if (kind is "tool_call" or "tool_call_update")
        {
            var toolKind = AssistantCliService.GetString(update, "kind");
            if (streaming && BuiltInToolKinds.Contains(toolKind, StringComparer.Ordinal))
            {
                Refuse("tool_call " + toolKind);
                return;
            }
            if (streaming) CompleteOpenItem();
            return;
        }
        if (!streaming || AssistantCliService.GetString(parameters, "sessionId") != _sessionId) return;
        if (kind != "agent_message_chunk") return;
        var content = Prop(update, "content");
        if (AssistantCliService.GetString(content, "type") != "text") return;
        var text = AssistantCliService.GetString(content, "text");
        if (text.Length == 0 || _openText.Length + text.Length > MaxMessageChars) return;
        if (_openItemId is null)
        {
            _openItemId = $"agy-{_turnId}-{++_itemCount}";
            _openText.Clear();
            _notify("item/started", AgentItem(_openItemId, string.Empty));
        }
        _openText.Append(text);
        _notify("item/agentMessage/delta", Element(new JsonObject
        {
            ["threadId"] = _threadId,
            ["turnId"] = _turnId,
            ["itemId"] = _openItemId,
            ["delta"] = text
        }));
    }

    private void CompleteOpenItem()
    {
        if (_openItemId is null) return;
        _notify("item/completed", AgentItem(_openItemId, _openText.ToString()));
        _openItemId = null;
        _openText.Clear();
    }

    /// <summary>Refuses the turn, keeping the first reason only, and ends the tree at once.</summary>
    private void Refuse(string reason)
    {
        lock (_gate)
        {
            if (_refusalReason.Length > 0) return;
            _refusalReason = reason;
        }
        EndTree();
    }

    private static string DescribeKind(string kind) =>
        kind.Length == 0 ? "none" : BuiltInToolKinds.Contains(kind, StringComparer.Ordinal) || kind is "other" or "think" or "switch_mode" ? kind : "unknown";

    private void Forward(string method, JsonElement parameters) => _notify(method, parameters);

    private JsonElement AgentItem(string id, string text) => Element(new JsonObject
    {
        ["threadId"] = _threadId,
        ["turnId"] = _turnId,
        ["item"] = new JsonObject { ["type"] = "agentMessage", ["id"] = id, ["text"] = text }
    });

    private void Cleanup()
    {
        _job?.Dispose();
        _process?.Dispose();
        if (_workDirectory.Length == 0) return;
        try
        {
            var settings = Path.Combine(_workDirectory, ".agents", "settings.json");
            if (File.Exists(settings)) File.Delete(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LauncherLogService.Operation("Antigravity turn settings could not be removed.");
        }
    }

    // --- Prompt, environment and folders ---------------------------------------------------------

    /// <summary>
    /// DwemerDistro's instructions, then the Codex-shaped user input as ACP content blocks: text items as text, data-URL
    /// images as image blocks. Null when an image is given to an agent that takes none; anything else unknown fails closed.
    /// </summary>
    internal static JsonArray? BuildPrompt(string instructions, JsonArray input, bool takesImages)
    {
        var prompt = new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["text"] = "DwemerDistro instructions for this conversation (they replace any earlier ones):\n\n" + instructions
        });
        foreach (var item in input)
        {
            var type = item?["type"]?.GetValueKind() == JsonValueKind.String ? item["type"]!.GetValue<string>() : string.Empty;
            if (type == "text" && item!["text"]?.GetValueKind() == JsonValueKind.String)
            {
                prompt.Add(new JsonObject { ["type"] = "text", ["text"] = item["text"]!.GetValue<string>() });
            }
            else if (type == "image" && item!["url"]?.GetValueKind() == JsonValueKind.String
                     && ClaudeTurnProcess.TryParseDataUrl(item["url"]!.GetValue<string>(), out var mediaType, out var data))
            {
                if (!takesImages) return null;
                prompt.Add(new JsonObject { ["type"] = "image", ["mimeType"] = mediaType, ["data"] = data });
            }
            else
            {
                throw new ArgumentException("The message has an input Antigravity cannot take.");
            }
        }
        if (prompt.Count == 1) throw new ArgumentException("The message is empty.");
        return prompt;
    }

    /// <summary>A hidden, no-shell start of <paramref name="path"/> with the sanitized environment and UTF-8 pipes.</summary>
    internal static ProcessStartInfo CreateStartInfo(string path, IEnumerable<string> arguments, string workDirectory, bool redirectInput)
    {
        var startInfo = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectInput,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        if (redirectInput) startInfo.StandardInputEncoding = new UTF8Encoding(false);
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        SanitizeEnvironment(startInfo.Environment);
        return startInfo;
    }

    internal static void SanitizeEnvironment(IDictionary<string, string?> environment)
    {
        foreach (var key in environment.Keys.ToList())
        {
            if (RemovedEnvironmentPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                || RemovedEnvironment.Contains(key, StringComparer.OrdinalIgnoreCase))
                environment.Remove(key);
        }
    }

    /// <summary>
    /// <c>%LOCALAPPDATA%\DwemerDistro\assistant\antigravity-work</c>: Antigravity's working folder, apart from the user's
    /// own projects. It must be a plain folder holding nothing but an empty <c>.agents</c> folder (the turn settings are
    /// written and removed per turn), so no project instructions or config can be planted there.
    /// </summary>
    internal static string EnsureWorkDirectory(string? localAppDataDirectory)
    {
        var path = Path.Combine(localAppDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DwemerDistro", "assistant", "antigravity-work");
        var agents = Path.Combine(path, ".agents");
        Directory.CreateDirectory(agents);
        if (ClaudeCodeLocator.HasReparsePoint(agents)) throw new IOException("The Antigravity working folder is not a plain folder.");
        // A turn that never cleaned up (the launcher closed mid-turn) leaves only this launcher's own settings file behind.
        var settings = Path.Combine(agents, "settings.json");
        if (Directory.EnumerateFileSystemEntries(path).Any(entry => !string.Equals(entry, agents, StringComparison.OrdinalIgnoreCase))
            || Directory.EnumerateFileSystemEntries(agents).Any(entry => !string.Equals(entry, settings, StringComparison.OrdinalIgnoreCase))
            || File.Exists(settings) && File.ReadAllText(settings) != WorkspaceSettings)
            throw new IOException("The Antigravity working folder is not empty.");
        return path;
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or ArgumentException)
        {
        }
    }

    /// <summary>Stderr is read so the pipe never fills, and dropped: it can echo account or environment details.</summary>
    private static async Task DrainAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        try
        {
            while (await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    private static JsonElement Element(JsonObject value) => JsonSerializer.SerializeToElement(value);

    private static JsonElement Prop(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    /// <summary>A JSON-RPC error from the agent. Only whether it means sign-in is kept; its text is never shown or logged.</summary>
    private sealed class AcpException(bool signIn) : Exception("Antigravity refused the request.")
    {
        public bool SignIn { get; } = signIn;
    }
}
