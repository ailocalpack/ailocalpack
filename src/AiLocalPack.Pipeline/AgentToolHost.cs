using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Launch;
using AiLocalPack.Core.Storage;
using AiLocalPack.Mcp;
using AiLocalPack.Toolkit.Generation;
using AiLocalPack.Toolkit.Recipes;

namespace AiLocalPack.Pipeline;

/// <summary>
/// The app's side of the conversation's tools (<see cref="AppTools"/>) while the agent runs: opens the game and plays it
/// as the agent says (<see cref="IGamePlayer"/>), takes pictures of the screen, and puts the agent's permission questions
/// to the player (<see cref="IAgentPermissions"/>). What the player allowed "for this conversation" is kept in the job
/// (<see cref="AgentPermissionsFile"/>); allowing the game once covers this run of the agent. The game closes when the
/// agent stops it, after <see cref="IdleTime"/> without a call, and when the run ends; the pictures stay in
/// <c>fix/pictures/</c> for the thread. How often it opens is limited (<see cref="GameOpenings"/>), and what only the
/// player knows is asked with <see cref="AppTools.QuestionTool"/>; the answers are kept (<see cref="PlayerAnswersFile"/>).
/// </summary>
internal sealed class AgentToolHost(
    Game game,
    GenerationStepContext context,
    IAgentPermissions permissions,
    IGamePlayer? player,
    FixTestRuns? builds,
    int turn,
    OsKind os,
    Action<FixActivity> onActivity)
{
    /// <summary>A game nobody touches is closed after this long.</summary>
    public static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(5);

    /// <summary>A question nobody answered in this long counts as a no (the server waits 15 minutes for an answer).</summary>
    public static readonly TimeSpan AnswerTime = TimeSpan.FromMinutes(12);

    /// <summary>The same for opening the game again, which still has to load within the server's 15 minutes.</summary>
    private static readonly TimeSpan MoreGameAnswerTime = TimeSpan.FromMinutes(5);

    private const int PictureWidth = 1280;
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(150);
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Read = new(JsonSerializerDefaults.Web);

    private readonly SemaphoreSlim _asking = new(1, 1);
    private readonly SemaphoreSlim _playing = new(1, 1);
    private IGamePlay? _play;
    private (int Width, int Height) _shown;
    private bool _gameAllowed;
    private int _pictures;
    private DateTimeOffset _used;

    private GameOpenings? _openings;

    private AgentToolMailbox Mailbox => new(context.Folder);

    /// <summary>The request's openings of the game (<see cref="FixTestRuns.Openings"/> counts in the same).</summary>
    public GameOpenings Openings => _openings ??= new GameOpenings((goal, token) => AllowAsync(new AgentPermissionAsk(AgentPermissionKind.MoreGame, goal), token));

    /// <summary>Whether the agent has the game open (a test run has to wait).</summary>
    public bool IsPlaying => _play is not null;

    /// <summary>Answers calls until <paramref name="cancellationToken"/> fires, then closes the game.</summary>
    public async Task ServeAsync(CancellationToken cancellationToken)
    {
        var started = new HashSet<int>();
        var running = new List<Task>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                foreach (var ask in Mailbox.Pending().Where(a => started.Add(a.Number)))
                {
                    // Side by side: the agent may ask the player something while the game loads.
                    running.Add(AnswerAsync(ask, cancellationToken));
                }

                running.RemoveAll(t => t.IsCompleted);
                if (running.Count == 0 && _play is not null && context.Time.GetUtcNow() - _used > IdleTime)
                {
                    context.Log("Playing: nothing happened for a while, so the game is closed.");
                    await CloseAsync().ConfigureAwait(false);
                }

                await Task.Delay(Poll, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await Task.WhenAll(running).ConfigureAwait(false);
            await CloseAsync().ConfigureAwait(false);
        }
    }

    public void Clean() => Mailbox.Clear();

    private async Task AnswerAsync(AgentToolAsk ask, CancellationToken cancellationToken)
    {
        AgentToolReply reply;
        try
        {
            reply = await ReplyAsync(ask, cancellationToken).ConfigureAwait(false);
            // An open game isn't idle while the player was asked something.
            _used = context.Time.GetUtcNow();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or RecipeException or JsonException or GenerationFileException or InvalidOperationException)
        {
            reply = Error($"The app couldn't do that: {e.Message}");
        }

        try
        {
            Mailbox.Reply(ask.Number, reply);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Log($"Fix: the answer to {ask.Tool} can't be written: {e.Message}");
        }
    }

    private async Task<AgentToolReply> ReplyAsync(AgentToolAsk ask, CancellationToken cancellationToken)
    {
        if (ask.Tool == AppTools.PermissionTool)
        {
            return await PermissionAsync(ask.Arguments, cancellationToken).ConfigureAwait(false);
        }

        if (ask.Tool == AppTools.ScreenTool)
        {
            return await ScreenAsync(ask.Arguments, cancellationToken).ConfigureAwait(false);
        }

        if (ask.Tool == AppTools.QuestionTool)
        {
            return await QuestionAsync(ask.Arguments, cancellationToken).ConfigureAwait(false);
        }

        if (player is null)
        {
            return Error("The game can't be played here.");
        }

        await _playing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return ask.Tool switch
            {
                AppTools.GameStartTool => await StartAsync(player, ask.Arguments.Deserialize<GameStartAsk>(Read) ?? new GameStartAsk(), cancellationToken).ConfigureAwait(false),
                AppTools.GameLookTool => await LookAsync(ask.Arguments, cancellationToken).ConfigureAwait(false),
                AppTools.GameActTool => await ActAsync(ask.Arguments, cancellationToken).ConfigureAwait(false),
                AppTools.GameStopTool => await StopAsync().ConfigureAwait(false),
                _ => Error($"The app has no tool '{ask.Tool}'."),
            };
        }
        finally
        {
            _used = context.Time.GetUtcNow();
            _playing.Release();
        }
    }

    private async Task<AgentToolReply> StartAsync(IGamePlayer games, GameStartAsk ask, CancellationToken cancellationToken)
    {
        if (_play is not null)
        {
            return Error("The game is open already: use game_look and game_act, or game_stop first to start it anew.");
        }

        if (!_gameAllowed)
        {
            if (!await AllowAsync(new AgentPermissionAsk(AgentPermissionKind.Game, string.Empty), cancellationToken).ConfigureAwait(false))
            {
                return Error("The player didn't allow you to play the game now. Don't ask again in this request: work without it and say what you couldn't check.");
            }

            _gameAllowed = true;
        }

        // The builds share one folder with test_run.
        if (builds is not null && !await builds.Gate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            return Error("A test run is going on: wait for its answer first.");
        }

        try
        {
            IReadOnlyList<string> files = [];
            if (ask.Translated)
            {
                if (builds is null)
                {
                    return Error("The translation can't be built here; `translated: false` starts the untranslated game.");
                }

                var prepared = await builds.PrepareAsync(null, cancellationToken).ConfigureAwait(false);
                if (prepared.Answer is { } early)
                {
                    return Error(early.Message.Replace("test_run", AppTools.GameStartTool, StringComparison.Ordinal));
                }

                files = prepared.Files;
            }

            if (await Openings.RefusalAsync(Short(ask.Goal?.Trim() ?? string.Empty), cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                return Error(refusal);
            }

            var (play, problem) = await games.OpenAsync(
                new GamePlayRequest(game, context.GameFolder, builds?.BuildFolder ?? context.Folder, files, context.Folder, ask, context.Log), cancellationToken).ConfigureAwait(false);
            if (play is null)
            {
                return Error(problem ?? "The game couldn't be started.");
            }

            _play = play;
            Openings.Count();
        }
        finally
        {
            builds?.Gate.Release();
        }

        return Show(await _play.LookAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false), $"{_play.Started} {Openings.Describe()}{KnownAnswers()}");
    }

    /// <summary>What the player already said about this game, so no key is tried or asked about twice.</summary>
    private string KnownAnswers()
    {
        var answers = PlayerAnswersFile.Read(context.Folder);
        return answers.Count == 0 ? string.Empty : " What the player told you about this game:\n" + string.Join('\n', answers.Select(a => $"- {Short(a.Question)} → {Short(a.Answer)}")) + "\n";
    }

    private async Task<AgentToolReply> QuestionAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var text = arguments.TryGetProperty("question", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : string.Empty;
        if (text.Length == 0)
        {
            return Error("`question` is empty.");
        }

        var choices = arguments.TryGetProperty("choices", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()!.Trim()).Where(c => c.Length is > 0 and <= 80).Distinct(StringComparer.Ordinal).Take(4).ToList()
            : [];
        string? answer;
        await _asking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            context.Log($"Fix: asking the player: {Short(text)}");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(AnswerTime);
            try
            {
                answer = await permissions.QuestionAsync(game.Id, context.Job.Id, new AgentQuestion(text, choices), timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                answer = null;
            }
        }
        finally
        {
            _asking.Release();
        }

        answer = answer?.Trim() is { Length: > 0 } said ? said : null;
        context.Log(answer is null ? "Fix: the player didn't answer." : $"Fix: the player answered: {Short(answer)}");
        onActivity(new FixActivity(FixActivityKind.Question, text, answer, Refused: answer is null));
        if (answer is null)
        {
            return new AgentToolReply("The player doesn't know or didn't answer. Don't ask the same again: go on with your best judgement, or finish and say what you couldn't check.");
        }

        PlayerAnswersFile.Add(context.Folder, new PlayerAnswer(text, answer));
        return new AgentToolReply("The player answered: " + answer);
    }

    private async Task<AgentToolReply> LookAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (_play is null)
        {
            return NotOpen();
        }

        var wait = arguments.TryGetProperty("waitSeconds", out var value) && value.ValueKind == JsonValueKind.Number ? Math.Clamp(value.GetDouble(), 0, 120) : 0;
        return Show(await _play.LookAsync(TimeSpan.FromSeconds(wait), cancellationToken).ConfigureAwait(false), null);
    }

    private async Task<AgentToolReply> ActAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (_play is null)
        {
            return NotOpen();
        }

        var actions = arguments.TryGetProperty("actions", out var list) ? list.Deserialize<List<GameAction>>(Read) ?? [] : [];
        return Show(await _play.ActAsync(actions, _shown.Width, _shown.Height, cancellationToken).ConfigureAwait(false), null);
    }

    private async Task<AgentToolReply> StopAsync()
    {
        if (_play is null)
        {
            return new AgentToolReply("The game isn't open.");
        }

        return await CloseAsync().ConfigureAwait(false)
            ? new AgentToolReply("The game is closed and its folder is as before.")
            : Error("The game is closed, but its folder couldn't be put back yet: files there may still be your rebuilt ones, so don't take them for the game's own. The app puts them back before it builds.");
    }

    private static AgentToolReply NotOpen() => Error("The game isn't open: start it with game_start (it also closes after five minutes without a call).");

    private AgentToolReply Show(GameView view, string? intro)
    {
        var text = new StringBuilder();
        void Say(string? words)
        {
            if (!string.IsNullOrEmpty(words))
            {
                text.Append(text.Length > 0 ? " " : string.Empty).Append(words);
            }
        }

        Say(intro);
        Say(view.Note);
        if (!view.Running)
        {
            Say($"The game closed by itself (exit code {CrashReports.ExitCodeText(view.ExitCode ?? 0)}).");
            if (view.Output is { Count: > 0 } output)
            {
                Say("Its last output:\n" + string.Join('\n', output));
            }

            if (view.CrashReport is { Count: > 0 } report)
            {
                Say("What the system recorded:\n" + string.Join('\n', report));
            }

            Say("Call game_stop to put its folder back. Opening it again with the same files only crashes again: first find in your files what the game was reading at this place.");
            return new AgentToolReply(text.ToString(), IsError: true);
        }

        if (view.Frame is not { } frame)
        {
            Say("The game runs, but no picture of its window can be taken (it may have none yet: look again in a few seconds).");
            return new AgentToolReply(text.ToString());
        }

        var path = Save(frame);
        _shown = frame.SizeWithin(PictureWidth);
        Say(string.Create(CultureInfo.InvariantCulture, $"The game's window, {_shown.Width} × {_shown.Height} pixels.") + (frame.HasContent ? string.Empty : " It is all one colour: it may still be loading or changing scenes."));
        return new AgentToolReply(text.ToString(), [path]);
    }

    private async Task<AgentToolReply> ScreenAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var reason = arguments.TryGetProperty("reason", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;
        if (!await AllowAsync(new AgentPermissionAsk(AgentPermissionKind.Screen, reason.Trim()), cancellationToken).ConfigureAwait(false))
        {
            return Error("The player didn't allow a picture of the screen. Go on without it.");
        }

        if (player?.CaptureScreen() is not { } frame)
        {
            return Error("The screen can't be taken here (the system doesn't allow it).");
        }

        var (width, height) = frame.SizeWithin(PictureWidth);
        return new AgentToolReply(string.Create(CultureInfo.InvariantCulture, $"The player's screen, {width} × {height} pixels. Clicks go only to the game's window (game_act)."), [Save(frame)]);
    }

    private string Save(GameFrame frame)
    {
        string path;
        do
        {
            path = Path.Combine(FixActivityFile.PicturesFolder(context.Folder), string.Create(CultureInfo.InvariantCulture, $"{turn}-{Interlocked.Increment(ref _pictures)}.png"));
        }
        while (File.Exists(path));
        frame.SavePng(path, PictureWidth);
        onActivity(new FixActivity(FixActivityKind.Picture, string.Empty, Picture: Path.GetFileName(path)));
        return path;
    }

    /// <summary>Claude Code's permission question: <c>{tool_name, input}</c> → <c>{"behavior":"allow"|"deny"}</c>.</summary>
    private async Task<AgentToolReply> PermissionAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        var tool = arguments.TryGetProperty("tool_name", out var name) ? name.GetString() ?? string.Empty : string.Empty;
        var input = arguments.TryGetProperty("input", out var value) ? value : default;
        var ask = AskOf(tool, input);
        if (ask.Kind == AgentPermissionKind.File && Path.IsPathFullyQualified(ask.Detail)
            && GameProcessMatcher.IsInside(Path.GetFullPath(ask.Detail), Path.GetFullPath(context.GameFolder), os))
        {
            return Deny("The game's files are never changed directly: the app rebuilds them. Work in your own folder.");
        }

        return await AllowAsync(ask, cancellationToken).ConfigureAwait(false)
            ? new AgentToolReply(JsonSerializer.Serialize(new { behavior = "allow", updatedInput = input.ValueKind == JsonValueKind.Object ? input : JsonSerializer.SerializeToElement(new { }) }, Json))
            : Deny("The player didn't allow this. Find another way, or say what you couldn't do.");

        static AgentToolReply Deny(string message) => new(JsonSerializer.Serialize(new { behavior = "deny", message }, Json));
    }

    /// <summary>What a tool of the agent asks for, in the player's terms.</summary>
    internal static AgentPermissionAsk AskOf(string tool, JsonElement input)
    {
        string Text(string property) => input.ValueKind == JsonValueKind.Object && input.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;
        return tool switch
        {
            "Bash" or "PowerShell" => new(AgentPermissionKind.Command, Text("command")),
            "WebSearch" => new(AgentPermissionKind.Web, Text("query")),
            "WebFetch" => new(AgentPermissionKind.Web, Text("url")),
            "Edit" or "Write" or "NotebookEdit" => new(AgentPermissionKind.File, Text("file_path") is { Length: > 0 } path ? path : Text("notebook_path")),
            _ => new(AgentPermissionKind.Other, tool + (input.ValueKind == JsonValueKind.Object ? " " + JsonSerializer.Serialize(input, Json) : string.Empty)),
        };
    }

    private async Task<bool> AllowAsync(AgentPermissionAsk ask, CancellationToken cancellationToken)
    {
        // One question at a time: the answer to the first may cover the next.
        await _asking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (AgentPermissionsFile.Read(context.Folder).Contains(ask.Kind) || (ask.Kind == AgentPermissionKind.Command && context.Job.Options.Unsandboxed))
            {
                return true;
            }

            context.Log($"Fix: asking the player to allow {ask.Kind.ToString().ToLowerInvariant()}" + (ask.Detail.Length > 0 ? $": {Short(ask.Detail)}" : "."));
            AgentPermissionAnswer answer;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(ask.Kind == AgentPermissionKind.MoreGame ? MoreGameAnswerTime : AnswerTime);
                try
                {
                    answer = await permissions.AskAsync(game.Id, context.Job.Id, ask, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    answer = AgentPermissionAnswer.Deny;
                }
            }

            if (answer == AgentPermissionAnswer.Conversation && ask.CanRemember)
            {
                AgentPermissionsFile.Allow(context.Folder, ask.Kind);
            }

            var allowed = answer != AgentPermissionAnswer.Deny;
            context.Log($"Fix: the player {(allowed ? "allowed" : "didn't allow")} it.");
            onActivity(new FixActivity(FixActivityKind.Permission, ask.Kind.ToString(), ask.Detail.Length > 0 ? Short(ask.Detail) : null, Refused: !allowed));
            return allowed;
        }
        finally
        {
            _asking.Release();
        }
    }

    /// <summary>Closes the game; <c>false</c> = its folder couldn't be put back.</summary>
    private async Task<bool> CloseAsync()
    {
        if (Interlocked.Exchange(ref _play, null) is not { } play)
        {
            return true;
        }

        try
        {
            await play.DisposeAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Log($"Playing: the game folder couldn't be put back yet ({e.Message}); the app tries again before it reads the game.");
            return false;
        }
    }

    private static AgentToolReply Error(string text) => new(text, IsError: true);

    private static string Short(string text)
    {
        var flat = text.ReplaceLineEndings(" ");
        return flat.Length <= 300 ? flat : flat[..300] + "…";
    }
}
