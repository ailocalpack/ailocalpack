using System.ComponentModel;
using System.Text.Json;
using AiLocalPack.Core.Generation;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AiLocalPack.Mcp;

/// <summary>
/// The tools the app itself carries out while the agent works in a conversation (<c>--app-tools</c>): playing the game,
/// looking at the screen and relaying the agent's permission questions to the player. The server only passes each call
/// on through <see cref="AgentToolMailbox"/> and hands back the app's answer, pictures included, so everything that
/// touches the game or the screen happens in the app, which asks the player first.
/// </summary>
[McpServerToolType]
public sealed class AppTools(ToolkitSession session)
{
    /// <summary>The tool an agent's permission questions go to (Claude Code's <c>--permission-prompt-tool</c>).</summary>
    public const string PermissionTool = "ask_player";

    public const string GameStartTool = "game_start";
    public const string GameLookTool = "game_look";
    public const string GameActTool = "game_act";
    public const string GameStopTool = "game_stop";
    public const string ScreenTool = "screen_look";

    /// <summary>The tool the agent asks the player a question with.</summary>
    public const string QuestionTool = "ask_question";

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(150);

    internal static bool IsOffered(string tool, AgentAppToolsOffer offer) => tool switch
    {
        PermissionTool => offer.Permissions,
        ScreenTool => offer.Screen,
        QuestionTool => offer.Questions,
        _ => offer.Game,
    };

    [McpServerTool(Name = GameStartTool, Destructive = false, Idempotent = false)]
    [Description("Starts the game so you can play it yourself: it stays open, and you get a picture of its window once it has loaded. Then use game_act to press keys and click "
        + "(skip intros, open menus, start a scene) and game_look to look again; end with game_stop. By default the current translation is laid over the game first "
        + "(store and rebuild it before, as for test_run); the game folder is put back as it was afterwards. The player is asked for permission the first time. "
        + "Each opening takes over the player's screen: a request has only a few, then the player is asked whether you may go on. Know beforehand what you want to find out and which keys "
        + "take you there (ask_question when you don't), and look at everything you need in one opening. "
        + "A game that only runs from its store (Steam's DRM, Proton) is started through the store by itself; `via`, `program` and `arguments` are for when that isn't enough "
        + "(a launcher in the way, a windowed-mode or skip-intro switch).")]
    public Task<CallToolResult> GameStart(
        [Description("What this opening is to find out, in one short sentence in the player's language; the player reads it.")] string goal,
        [Description("false = start the untranslated game, to compare.")] bool translated = true,
        [Description("auto (default), direct (start the program yourself) or store (through Steam, Epic, Heroic).")] string? via = null,
        [Description("Another program in the game folder than its main one, e.g. bin/Game.exe instead of Launcher.exe (relative path). Only with a direct start.")] string? program = null,
        [Description("Command-line arguments, e.g. [\"-windowed\"]. Only with a direct start.")] string[]? arguments = null,
        [Description("Give the first picture after at most this many seconds (1 to 180) instead of waiting for the game to load.")] int? waitSeconds = null,
        CancellationToken cancellationToken = default) =>
        CallAsync(GameStartTool, new GameStartAsk(translated, via, program, arguments, waitSeconds, goal), cancellationToken);

    [McpServerTool(Name = GameLookTool, Destructive = false, ReadOnly = true)]
    [Description("A picture of the window of the game you started, now or after some seconds (a cutscene, a loading screen), and whether it still runs.")]
    public Task<CallToolResult> GameLook(
        [Description("Wait this long first (0 to 120).")] double? waitSeconds = null,
        CancellationToken cancellationToken = default) =>
        CallAsync(GameLookTool, new { waitSeconds }, cancellationToken);

    [McpServerTool(Name = GameActTool, Destructive = false, Idempotent = false)]
    [Description("Does things in the window of the game you started, in order, then gives you a picture. Each action is an object with `do`: "
        + "key {key: \"enter\", times?, holdMs?} (names: enter, escape, space, tab, up, down, left, right, backspace, delete, home, end, pageup, pagedown, f1-f12, letters, digits, shift, ctrl, alt; "
        + "together: \"shift+tab\"), type {text}, click {x, y, button?: left|right|middle, times?}, move {x, y}, drag {x, y, toX, toY}, scroll {x, y, amount: steps, down positive}, wait {ms}. "
        + "x and y are pixels of the last picture you got. Input only goes to the game's window: it stops when the player switches to another program. "
        + "Most games need a moment to react: put a wait after what changes the screen. Never overwrite or delete the player's saves.")]
    public Task<CallToolResult> GameAct(
        [Description("At most 40 actions.")] GameAction[] actions,
        CancellationToken cancellationToken = default)
    {
        if (actions is not { Length: > 0 and <= 40 })
        {
            throw new McpException("Give 1 to 40 actions.");
        }

        return CallAsync(GameActTool, new { actions }, cancellationToken);
    }

    [McpServerTool(Name = GameStopTool, Destructive = false, Idempotent = true)]
    [Description("Closes the game you started and puts the game folder back as it was. Always do this when you are done with it.")]
    public Task<CallToolResult> GameStop(CancellationToken cancellationToken = default) => CallAsync(GameStopTool, new { }, cancellationToken);

    [McpServerTool(Name = ScreenTool, Destructive = false, ReadOnly = true)]
    [Description("A picture of the player's whole screen: for a window that isn't the game's (a store's dialog, an error message, a launcher). It shows the player's other programs too, "
        + "so the player is asked first; use game_look for the game itself.")]
    public Task<CallToolResult> ScreenLook(
        [Description("What you want to see and why, in the player's language; the player reads it before allowing it.")] string reason,
        CancellationToken cancellationToken = default) =>
        CallAsync(ScreenTool, new { reason }, cancellationToken);

    [McpServerTool(Name = QuestionTool, Destructive = false)]
    [Description("Asks the player one question while you work and waits for the answer: which key skips this game's cutscenes, how to reach a scene quickly, which save to load, what they see on their screen. "
        + "They know the game; ask instead of trying keys one after another. A game you opened stays open meanwhile. Not for permissions (tools ask for those by themselves) and not for what the files can tell you.")]
    public Task<CallToolResult> AskQuestion(
        [Description("One short question in the player's language.")] string question,
        [Description("Two to four short answers to pick from, when they are likely; the player can always write another.")] string[]? choices = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(question) || question.Length > 600)
        {
            throw new McpException("question has 1 to 600 characters.");
        }

        return CallAsync(QuestionTool, new { question, choices }, cancellationToken);
    }

    [McpServerTool(Name = PermissionTool, Destructive = false)]
    [Description("Used by the agent program itself to ask the player before a tool runs. Don't call it: tools that need permission ask by themselves.")]
    public Task<CallToolResult> AskPlayer(
        [Description("The tool.")] string tool_name,
        [Description("Its input.")] JsonElement input,
        [Description("The call's ID.")] string? tool_use_id = null,
        CancellationToken cancellationToken = default) =>
        CallAsync(PermissionTool, new { tool_name, input, tool_use_id }, cancellationToken);

    private async Task<CallToolResult> CallAsync(string tool, object arguments, CancellationToken cancellationToken)
    {
        var mailbox = new AgentToolMailbox(session.Files.Folder);
        int number;
        lock (session.Gate)
        {
            try
            {
                number = mailbox.Ask(tool, JsonSerializer.SerializeToElement(arguments, ToolkitMcpServer.SerializerOptions));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new McpException($"The app can't be asked: {e.Message}", e);
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TestRunTools.AnswerTimeout);
        try
        {
            while (true)
            {
                if (mailbox.Answer(number) is { } reply)
                {
                    return Result(reply);
                }

                await Task.Delay(Poll, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new McpException("The app didn't answer in time.");
        }
    }

    private static CallToolResult Result(AgentToolReply reply)
    {
        var content = new List<ContentBlock> { new TextContentBlock { Text = reply.Text } };
        foreach (var picture in reply.Pictures ?? [])
        {
            try
            {
                content.Add(ImageContentBlock.FromBytes(File.ReadAllBytes(picture), "image/png"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                content.Add(new TextContentBlock { Text = $"(The picture can't be read: {e.Message})" });
            }
        }

        return new CallToolResult { Content = content, IsError = reply.IsError };
    }
}
