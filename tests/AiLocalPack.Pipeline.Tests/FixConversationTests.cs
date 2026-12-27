using System.Text.Json;
using AiLocalPack.Agents;
using AiLocalPack.Core.Fonts;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Packs;
using AiLocalPack.Core.Registry;
using AiLocalPack.Core.Storage;
using AiLocalPack.Mcp;
using AiLocalPack.Toolkit.Fonts;
using AiLocalPack.Toolkit.Recipes;

namespace AiLocalPack.Pipeline.Tests;

/// <summary>A fix conversation as one agent session, and what the app does for the agent in it: permissions, playing the game, the screen.</summary>
public sealed class FixConversationTests : IDisposable
{
    private readonly StageHarness _h = new();
    private readonly LocalPackStore _packs;
    private readonly FakeHttpHandler _http = new();
    private readonly FakePlayer _player = new();
    private readonly FakePermissions _permissions = new();

    public FixConversationTests()
    {
        _packs = new LocalPackStore(AppPaths.UnderHome(_h.Dir.Combine("home")));
        _h.Files.WriteStrings(new StringTable("ru", new Dictionary<string, string> { ["t1"] = "Привет" }));
        SourceStringsFile.Write(_h.Files, new SourceStrings(new Toolkit.Engines.EngineKind(Toolkit.Engines.GameEngine.RpgMaker, null), "rpgmaker", new Version(1, 0, 0), ["data/text.txt"], [new ExtractedString("t1", "Hello", null, null, [])]));
        _packs.Save(Manifest, new StringTable("ru", new Dictionary<string, string> { ["t1"] = "Привет" }),
            new LocalPackReport("job", StageHarness.T0, TestRunResult.Skipped(TestRunSkip.OtherPlatform, "Windows program"), LocalPackFonts.NotChecked, [], [], 0));
    }

    public void Dispose()
    {
        _http.Dispose();
        _h.Dispose();
    }

    private static PackManifest Manifest => new(
        "claude-code", StageHarness.Game.Id, "ru", "Claude Code translation", [new PackAuthor(LocalPackStore.PlaceholderAuthor)],
        [new PackRevision(1, StageHarness.T0, LocalPackStore.PlaceholderAuthor)], PackStatus.Alpha, new PackAgent("claude-code", "2.1.319", "sonnet"),
        [new PackBuild("1000", new Dictionary<string, string> { ["data/text.txt"] = new('a', 64) })],
        new PackRecipe("rpgmaker", "1.0.0"), null, null, [], [], new PackCoverage(1, 1), StageHarness.T0, StageHarness.T0);

    private GenerationJobEntry Entry => new(_h.Folder, _h.Context(GenerationStage.Done).Job with { Status = GenerationJobStatus.Completed });

    private FixRunner Runner(ScriptedAgent agent, bool asks = true) => new(
        StageHarness.Game, new PipelineAgent(agent, StageHarness.Server), new NoBuild(), _packs, _h.Clock,
        (RecipeTools.Builtin, new BuildServices(new FontFixer(FontWhitelist.Bundled, new FontStore(_h.Dir.Combine("cache"), _http.CreateClient())), _packs, _player)),
        asks ? _permissions : null);

    private static AgentEvent[] Answered(string session, string reply) => [new AgentSessionStarted(session, "sonnet"), new AgentDone(AgentOutcome.Succeeded, reply)];

    private static ScriptedAgent Talking() => new((_, n, _) => Task.FromResult<IReadOnlyList<AgentEvent>>(Answered("s1", $"Answer {n}.")));

    /// <summary>An agent that calls the app's tools as the toolkit server would and keeps the replies.</summary>
    private static ScriptedAgent Calling(List<AgentToolReply> replies, params (string Tool, object Arguments)[] calls) => new(async (run, _, token) =>
    {
        var mailbox = new AgentToolMailbox(run.Files.Folder);
        foreach (var (tool, arguments) in calls)
        {
            var number = mailbox.Ask(tool, JsonSerializer.SerializeToElement(arguments));
            AgentToolReply? reply;
            while ((reply = mailbox.Answer(number)) is null)
            {
                await Task.Delay(20, token);
            }

            replies.Add(reply);
        }

        return Answered("s1", "Looked.");
    })
    {
        Abilities = new AgentAbilities(BuiltinTools: true, RelaysPermissions: true),
    };

    private Task<FixTurn> SendAsync(FixRunner runner, string text, IProgress<FixProgress>? progress = null) =>
        runner.SendAsync(Entry, new FixRequest(text, []), progress, TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_second_request_goes_on_in_the_agents_session_with_only_what_is_new()
    {
        // Arrange
        var agent = Talking();
        var runner = Runner(agent);
        await SendAsync(runner, "The names are too long.");

        // Act
        await SendAsync(runner, "And the menu?");

        // Assert
        var (first, second) = (agent.Runs[0], agent.Runs[1]);
        (first.Request!.ResumeSessionId, second.Request!.ResumeSessionId, second.Prompt.Contains("And the menu?", StringComparison.Ordinal),
            second.Prompt.Contains("too long", StringComparison.Ordinal), second.Prompt.Length < first.Prompt.Length)
            .Should().Be((null, "s1", true, false, true));
    }

    [Fact]
    public async Task A_conversation_asks_the_agent_to_compact_itself()
    {
        // Arrange
        var agent = Talking();

        // Act
        await SendAsync(Runner(agent), "The names are too long.");

        // Assert
        agent.Runs.Single().Request!.CompactAt.Should().Be(AgentConversationRun.CompactAt);
    }

    [Fact]
    public async Task A_lost_session_starts_anew_with_what_was_said_before()
    {
        // Arrange
        var agent = new ScriptedAgent((_, n, _) => Task.FromResult<IReadOnlyList<AgentEvent>>(n == 2
            ? [new AgentError(AgentErrorKind.SessionLost, "No conversation found"), new AgentDone(AgentOutcome.Failed, Message: "No conversation found")]
            : Answered("s" + n, "Answer.")));
        var runner = Runner(agent);
        await SendAsync(runner, "The names are too long.");

        // Act
        var turn = await SendAsync(runner, "And the menu?");

        // Assert
        (turn.Outcome, agent.Runs.Count, agent.Runs[2].Request!.ResumeSessionId, agent.Runs[2].Prompt.Contains("The names are too long.", StringComparison.Ordinal), AgentSessionFile.Read(_h.Folder, "scripted")?.Id)
            .Should().Be((FixTurnOutcome.Answered, 3, null, true, "s3"));
    }

    [Fact]
    public async Task What_the_agent_did_is_kept_apart_from_the_conversation()
    {
        // Arrange
        var agent = new ScriptedAgent((_, _, _) => Task.FromResult<IReadOnlyList<AgentEvent>>(
        [
            new AgentSessionStarted("s1", "sonnet"), new AgentMessage("Let me look."), new AgentToolCall("1", "mcp__ailocalpack__search", """{"query":"Fire"}"""),
            new AgentCompacted(100, 10), new AgentMessage("Nothing to fix."), new AgentDone(AgentOutcome.Succeeded, "Nothing to fix."),
        ]));

        // Act
        var turn = await SendAsync(Runner(agent), "Check it.");

        // Assert
        FixActivityFile.Read(_h.Folder, turn.Id).Should().Equal(
            new FixActivity(FixActivityKind.Message, "Let me look."),
            new FixActivity(FixActivityKind.Step, "search", "Fire"),
            new FixActivity(FixActivityKind.Compacted, string.Empty));
    }

    [Fact]
    public async Task The_agent_plays_the_game_once_the_player_allowed_it()
    {
        // Arrange
        var replies = new List<AgentToolReply>();
        var agent = Calling(replies,
            (AppTools.GameStartTool, new { translated = false }),
            (AppTools.GameActTool, new { actions = new[] { new { @do = "key", key = "enter" } } }),
            (AppTools.GameStopTool, new { }));

        // Act
        await SendAsync(Runner(agent), "Check the menu.");

        // Assert
        (string.Join(",", _permissions.Asked.Select(a => a.Kind)), string.Join(",", replies.Select(r => r.IsError)), replies[0].Pictures!.Count, _player.Acted.Single().Key, _player.Closed)
            .Should().Be(("Game", "False,False,False", 1, "enter", 1));
    }

    [Fact]
    public async Task A_game_left_open_is_closed_when_the_agent_ends()
    {
        // Arrange
        var agent = Calling([], (AppTools.GameStartTool, new { translated = false }));

        // Act
        await SendAsync(Runner(agent), "Check the menu.");

        // Assert
        _player.Closed.Should().Be(1);
    }

    /// <summary>The game opened and closed <paramref name="times"/> times.</summary>
    private static (string Tool, object Arguments)[] Openings(int times) =>
        [.. Enumerable.Range(1, times).SelectMany(i => new (string, object)[] { (AppTools.GameStartTool, new { translated = false, goal = $"try {i}" }), (AppTools.GameStopTool, new { }) })];

    [Fact]
    public async Task After_a_few_openings_the_player_is_asked_whether_the_game_opens_again()
    {
        // Arrange
        AgentPermissionsFile.Allow(_h.Folder, AgentPermissionKind.Game);
        var agent = Calling([], Openings(GameOpenings.Free + GameOpenings.More + 1));

        // Act
        await SendAsync(Runner(agent), "Check the menu.");

        // Assert
        (string.Join(",", _permissions.Asked.Select(a => $"{a.Kind}:{a.Detail}")), _player.Opened)
            .Should().Be(("MoreGame:try 4,MoreGame:try 6", GameOpenings.Free + GameOpenings.More + 1));
    }

    [Fact]
    public async Task A_no_to_more_openings_holds_for_the_request()
    {
        // Arrange
        AgentPermissionsFile.Allow(_h.Folder, AgentPermissionKind.Game);
        _permissions.Answer = AgentPermissionAnswer.Deny;
        var agent = Calling([], Openings(GameOpenings.Free + 2));

        // Act
        await SendAsync(Runner(agent), "Check the menu.");

        // Assert
        (_permissions.Asked.Count, _player.Opened).Should().Be((1, GameOpenings.Free));
    }

    [Fact]
    public async Task What_the_player_answered_comes_back_when_the_game_is_opened()
    {
        // Arrange
        _permissions.Words = "Backspace";
        var replies = new List<AgentToolReply>();
        var agent = Calling(replies,
            (AppTools.QuestionTool, new { question = "Which key skips cutscenes?", choices = new[] { "Escape", "Backspace" } }),
            (AppTools.GameStartTool, new { translated = false, goal = "the first talk" }));

        // Act
        var turn = await SendAsync(Runner(agent), "The talks are English.");

        // Assert
        (string.Join("|", _permissions.Questions.Single().Choices), replies[0].Text, replies[1].Text.Contains("Which key skips cutscenes? → Backspace", StringComparison.Ordinal),
            FixActivityFile.Read(_h.Folder, turn.Id).Contains(new FixActivity(FixActivityKind.Question, "Which key skips cutscenes?", "Backspace")))
            .Should().Be(("Escape|Backspace", "The player answered: Backspace", true, true));
    }

    [Fact]
    public async Task Without_an_answer_the_agent_is_told_to_go_on()
    {
        // Arrange
        var replies = new List<AgentToolReply>();
        var agent = Calling(replies, (AppTools.QuestionTool, new { question = "Which key skips cutscenes?" }));

        // Act
        await SendAsync(Runner(agent), "The talks are English.");

        // Assert
        (replies.Single().IsError, replies.Single().Text.Contains("didn't answer", StringComparison.Ordinal), PlayerAnswersFile.Read(_h.Folder).Count).Should().Be((false, true, 0));
    }

    [Fact]
    public async Task The_scripts_of_a_stopped_run_are_kept_for_the_next_request()
    {
        // Arrange
        SourceStringsFile.Write(_h.Files, new SourceStrings(new Toolkit.Engines.EngineKind(Toolkit.Engines.GameEngine.Unknown, null), Toolkit.Recipes.Agent.AgentScriptTool.ToolId, new Version(1, 0, 0), ["data/text.txt"], [new ExtractedString("t1", "Hello", null, null, [])]));
        var script = Path.Combine(_h.Files.AgentScriptsFolder, "rebuild.py");
        Directory.CreateDirectory(_h.Files.AgentScriptsFolder);
        File.WriteAllText(script, "old");
        var agent = new ScriptedAgent((_, n, _) =>
        {
            if (n > 1)
            {
                return Task.FromResult<IReadOnlyList<AgentEvent>>(Answered("s1", "Done."));
            }

            File.WriteAllText(script, "new");
            throw new OperationCanceledException();
        });
        var runner = Runner(agent);
        var stopped = () => SendAsync(runner, "The talks are English.");
        await stopped.Should().ThrowAsync<OperationCanceledException>();
        var kept = (File.ReadAllText(script), File.ReadAllText(Path.Combine(_h.Files.AgentUnfinishedFolder, "rebuild.py")));

        // Act
        await SendAsync(runner, "Go on.");

        // Assert
        (kept, agent.Runs[1].Prompt.Contains("unfinished/", StringComparison.Ordinal) || agent.Runs[1].Request!.ResumeSessionId is null, Directory.Exists(_h.Files.AgentUnfinishedFolder))
            .Should().Be((("old", "new"), true, false));
    }

    [Fact]
    public async Task Without_the_players_yes_the_game_isnt_started()
    {
        // Arrange
        _permissions.Answer = AgentPermissionAnswer.Deny;
        var replies = new List<AgentToolReply>();

        // Act
        var turn = await SendAsync(Runner(Calling(replies, (AppTools.GameStartTool, new { translated = false }))), "Check the menu.");

        // Assert
        (replies.Single().IsError, _player.Opened, FixActivityFile.Read(_h.Folder, turn.Id).Single(a => a.Kind == FixActivityKind.Permission).Refused).Should().Be((true, 0, true));
    }

    [Fact]
    public async Task The_screen_is_asked_about_every_time_it_was_allowed_once()
    {
        // Arrange
        var agent = Calling([], (AppTools.ScreenTool, new { reason = "a dialog" }), (AppTools.ScreenTool, new { reason = "again" }));

        // Act
        await SendAsync(Runner(agent), "Look.");

        // Assert
        _permissions.Asked.Select(a => a.Detail).Should().Equal("a dialog", "again");
    }

    [Fact]
    public async Task Allowed_for_the_conversation_isnt_asked_again_in_the_next_request()
    {
        // Arrange
        _permissions.Answer = AgentPermissionAnswer.Conversation;
        var runner = Runner(Calling([], (AppTools.ScreenTool, new { reason = "a dialog" })));
        await SendAsync(runner, "Look.");

        // Act
        await SendAsync(runner, "Look again.");

        // Assert
        _permissions.Asked.Should().HaveCount(1);
    }

    [Theory]
    [InlineData(AgentPermissionAnswer.Once, "allow")]
    [InlineData(AgentPermissionAnswer.Deny, "deny")]
    public async Task The_agents_own_permission_question_gets_the_players_answer(AgentPermissionAnswer answer, string behavior)
    {
        // Arrange
        _permissions.Answer = answer;
        var replies = new List<AgentToolReply>();
        var agent = Calling(replies, (AppTools.PermissionTool, new { tool_name = "Bash", input = new { command = "dir" }, tool_use_id = "t" }));

        // Act
        await SendAsync(Runner(agent), "Look.");

        // Assert
        (_permissions.Asked.Single(), JsonDocument.Parse(replies.Single().Text).RootElement.GetProperty("behavior").GetString())
            .Should().Be((new AgentPermissionAsk(AgentPermissionKind.Command, "dir"), behavior));
    }

    [Fact]
    public async Task Changing_a_file_of_the_game_is_refused_without_asking()
    {
        // Arrange
        var replies = new List<AgentToolReply>();
        var agent = Calling(replies, (AppTools.PermissionTool, new { tool_name = "Write", input = new { file_path = Path.Combine(_h.Copy, "data", "text.txt") }, tool_use_id = "t" }));

        // Act
        await SendAsync(Runner(agent), "Look.");

        // Assert
        (_permissions.Asked.Count, replies.Single().Text.Contains("\"deny\"", StringComparison.Ordinal)).Should().Be((0, true));
    }

    [Fact]
    public async Task With_nobody_to_ask_the_agent_gets_no_commands_and_no_game()
    {
        // Arrange
        var agent = Calling([]);

        // Act
        await SendAsync(Runner(agent, asks: false), "Look.");

        // Assert
        var request = agent.Runs.Single().Request!;
        (request.PermissionTool, request.BuiltinTools.Contains(AgentBuiltinTool.RunCommands), request.McpServers.Single().Arguments.Contains("--app-tools")).Should().Be((null, false, false));
    }

    private sealed class NoBuild : IGenerationStage
    {
        public GenerationStage Stage => GenerationStage.Build;

        public Task<GenerationStepResult> RunStepAsync(GenerationStepContext context, CancellationToken cancellationToken) => throw new InvalidOperationException("Nothing changed, so nothing is built.");
    }

    private sealed class FakePermissions : IAgentPermissions
    {
        public AgentPermissionAnswer Answer { get; set; } = AgentPermissionAnswer.Once;

        public List<AgentPermissionAsk> Asked { get; } = [];

        public string? Words { get; set; }

        public List<AgentQuestion> Questions { get; } = [];

        public Task<string?> QuestionAsync(GameId game, string job, AgentQuestion question, CancellationToken cancellationToken)
        {
            Questions.Add(question);
            return Task.FromResult(Words);
        }

        public Task<AgentPermissionAnswer> AskAsync(GameId game, string job, AgentPermissionAsk ask, CancellationToken cancellationToken)
        {
            Asked.Add(ask);
            return Task.FromResult(Answer);
        }
    }

    private sealed class FakePlayer : IGameTestRunner, IGamePlayer, IGamePlay
    {
        private static GameFrame Frame { get; } = new(8, 8, [.. Enumerable.Range(0, 256).Select(i => (byte)i)]);

        public int Opened { get; private set; }

        public int Closed { get; private set; }

        public List<GameAction> Acted { get; } = [];

        public string Started => "Started.";

        public Task<TestRunResult> RunAsync(TestRunRequest request, CancellationToken cancellationToken) => throw new InvalidOperationException("No test run here.");

        public Task<(IGamePlay? Play, string? Problem)> OpenAsync(GamePlayRequest request, CancellationToken cancellationToken)
        {
            Opened++;
            return Task.FromResult<(IGamePlay?, string?)>((this, null));
        }

        public GameFrame? CaptureScreen() => Frame;

        public Task<GameView> LookAsync(TimeSpan wait, CancellationToken cancellationToken) => Task.FromResult(new GameView(Frame, true));

        public Task<GameView> ActAsync(IReadOnlyList<GameAction> actions, int width, int height, CancellationToken cancellationToken)
        {
            Acted.AddRange(actions);
            return LookAsync(TimeSpan.Zero, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            Closed++;
            return ValueTask.CompletedTask;
        }
    }
}
