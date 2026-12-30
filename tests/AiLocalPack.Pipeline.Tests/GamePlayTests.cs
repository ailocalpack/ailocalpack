using System.Text;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Launch;
using AiLocalPack.Core.Steam;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Pipeline.Tests;

/// <summary>Playing the game for the agent: input only while the game is in front, the folder as before afterwards; the start through a store.</summary>
public sealed class GamePlayTests : IDisposable
{
    private static readonly OsKind Host = OperatingSystem.IsWindows() ? OsKind.Windows : OperatingSystem.IsMacOS() ? OsKind.MacOS : OsKind.Linux;

    private static readonly TestRunOptions Short = new()
    {
        MinWatch = TimeSpan.FromMilliseconds(100),
        MaxWatch = TimeSpan.FromMilliseconds(150),
        MaxReady = TimeSpan.FromMilliseconds(120),
        Sample = TimeSpan.FromMilliseconds(10),
        QuietSpan = TimeSpan.FromMilliseconds(20),
        MinReady = TimeSpan.Zero,
        NoPictureAfter = TimeSpan.FromMilliseconds(50),
        Margin = TimeSpan.Zero,
        Factor = 1,
        StoreStart = TimeSpan.FromSeconds(3),
        StoreRestart = TimeSpan.FromMilliseconds(100),
    };

    private readonly TempDir _dir = new();
    private readonly FakeInput _input = new();

    public GamePlayTests() => _dir.File("job/game/Game.sh", "#!/bin/sh\nexec ./game\n").File("job/game/data/a.json", "original").File("job/build/data/a.json", "translated");

    public void Dispose() => _dir.Dispose();

    private string Folder => _dir.Combine("job/game");

    private static Game Manual => new(GameId.Fingerprint(new string('a', 64)), "Lantern", GameSource.Manual, "/games/lantern", null, null, null, "none", null, true);

    private GamePlayRequest Request => new(Manual, Folder, _dir.Combine("job/build"), ["data/a.json"], _dir.Combine("job"), new GameStartAsk(), _ => { });

    private async Task<IGamePlay> OpenAsync() =>
        (await new GameTestRunner(new FakeGameProcesses(FakeGame.KeepsRunning), OsKind.Linux, Short, input: _input).OpenAsync(Request, TestContext.Current.CancellationToken)).Play!;

    [Fact]
    public async Task The_translation_lies_over_the_game_only_while_it_is_played()
    {
        // Arrange
        string Text() => File.ReadAllText(_dir.Combine("job/game/data/a.json"));
        var play = await OpenAsync();
        var during = Text();

        // Act
        await play.DisposeAsync();

        // Assert
        (during, Text()).Should().Be(("translated", "original"));
    }

    [Fact]
    public async Task Keys_and_clicks_go_to_the_game_in_order()
    {
        // Arrange
        await using var play = await OpenAsync();

        // Act
        await play.ActAsync([new GameAction("key", Key: "shift+a"), new GameAction("click", X: 320, Y: 90)], 640, 360, TestContext.Current.CancellationToken);

        // Assert
        _input.Done.Should().Equal("+shift", "+a", "-a", "-shift", "move 0.5 0.25", "+Left", "-Left");
    }

    [Fact]
    public async Task Nothing_is_pressed_while_another_window_is_in_front()
    {
        // Arrange
        _input.Active = false;
        await using var play = await OpenAsync();

        // Act
        var view = await play.ActAsync([new GameAction("key", Key: "enter")], 640, 360, TestContext.Current.CancellationToken);

        // Assert
        (_input.Done.Count, view.Note!.Contains("isn't in front", StringComparison.Ordinal)).Should().Be((0, true));
    }

    [Fact]
    public async Task A_place_outside_the_picture_isnt_clicked()
    {
        // Arrange
        await using var play = await OpenAsync();

        // Act
        await play.ActAsync([new GameAction("click", X: 700, Y: 90)], 640, 360, TestContext.Current.CancellationToken);

        // Assert
        _input.Done.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Return", "enter")]
    [InlineData("ctrl+S", "ctrl,s")]
    [InlineData("+", null)]
    [InlineData("alt+tab", null)]
    [InlineData("ctrl+esc", null)]
    [InlineData("a+b", null)]
    public void Keys_are_read_by_name_and_combinations_that_leave_the_game_refused(string text, string? keys)
    {
        // Act
        var parsed = GameKeys.Parse(text, out var problem);

        // Assert
        (parsed is null ? null : string.Join(",", parsed), problem is null).Should().Be((keys, keys is not null));
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(SkipUnless = nameof(IsWindows), Skip = "Steam's DRM is on Windows programs, and the process paths are this machine's.")]
    public async Task A_game_wrapped_in_steams_drm_is_test_run_through_steam()
    {
        // Arrange
        _dir.File("job/game/Game.exe", SteamStubPe());
        var store = new FakeStore(Path.Combine(PathNames.RealPath(Folder), "Game.exe"));
        var runner = new GameTestRunner(new FakeGameProcesses(), Host, Short, processes: store, starter: store, foreign: store);
        var request = new TestRunRequest(Manual with { Id = GameId.Steam(620), Source = GameSource.Steam }, Folder, _dir.Combine("job/build"), ["data/a.json"], _dir.Combine("job"), _ => { }) { ShotsFolder = _dir.Combine("shots"), Quick = true };

        // Act
        var result = await runner.RunAsync(request, TestContext.Current.CancellationToken);

        // Assert
        (result.Outcome, store.Opened.Distinct().Single(), store.Running, File.ReadAllText(_dir.Combine("job/game/data/a.json")))
            .Should().Be((TestRunOutcome.Passed, "steam://rungameid/620", false, "original"));
    }

    [Theory]
    [InlineData(null, "steam://rungameid/620", TestRunSkip.StartFailed)]
    [InlineData("/stand-in", "", TestRunSkip.OtherPlatform)]
    public async Task This_machines_steam_is_asked_only_for_games_of_its_own_library(string? steamRoot, string opened, TestRunSkip skip)
    {
        // Arrange
        _dir.File("windows/Game.exe", "MZ");
        var store = new FakeStore(null);
        var environment = new OsEnvironment(OsKind.Linux, _dir.Combine("home"), name => name == SteamLocator.RootVariable ? steamRoot : null);
        var runner = new GameTestRunner(new FakeGameProcesses(), OsKind.Linux, Short with { StoreStart = TimeSpan.Zero }, environment: environment, processes: store, starter: store, foreign: store);
        var request = new TestRunRequest(Manual with { Id = GameId.Steam(620), Source = GameSource.Steam }, _dir.Combine("windows"), _dir.Combine("job/build"), [], _dir.Combine("job"), _ => { });

        // Act
        var result = await runner.RunAsync(request, TestContext.Current.CancellationToken);

        // Assert
        (string.Join(",", store.Opened), result.Skip).Should().Be((opened, skip));
    }

    [Fact]
    public async Task A_store_that_starts_nothing_is_reported()
    {
        // Arrange
        var store = new FakeStore(null);

        // Act
        var act = () => StoreGameProcess.StartAsync(new Uri("steam://rungameid/620"), store, store, store, Folder, Host, TimeSpan.Zero, TimeProvider.System, TestContext.Current.CancellationToken);

        // Assert
        (await act.Should().ThrowAsync<Agents.Processes.ProcessStartException>()).WithMessage("no program of the game showed up*");
    }

    private static byte[] SteamStubPe()
    {
        var data = new byte[0x80 + 24 + 0xF0 + 40];
        "MZ"u8.CopyTo(data);
        BitConverter.GetBytes(0x80).CopyTo(data, 0x3C);
        "PE\0\0"u8.CopyTo(data.AsSpan(0x80));
        BitConverter.GetBytes((ushort)1).CopyTo(data, 0x80 + 6);
        BitConverter.GetBytes((ushort)0xF0).CopyTo(data, 0x80 + 20);
        ".bind"u8.CopyTo(data.AsSpan(0x80 + 24 + 0xF0));
        return data;
    }

    /// <summary>A store that starts <paramref name="program"/> when its address is opened; the program runs until it is killed.</summary>
    private sealed class FakeStore(string? program) : IProcessStarter, IProcessList, IForeignProcesses
    {
        private volatile bool _running;

        public bool Running => _running;

        public List<string> Opened { get; } = [];

        public void OpenUrl(Uri url)
        {
            Opened.Add(url.OriginalString);
            _running = program is not null;
        }

        public void Start(string fileName, IReadOnlyList<string> arguments, string workingDirectory) => throw new InvalidOperationException();

        public IReadOnlyList<RunningProcess> Snapshot() => _running ? [new RunningProcess(77, program!)] : [];

        public void Kill(int processId) => _running = false;

        public Func<int?> Watch(int processId) => () => null;
    }

    private sealed class FakeInput : IGameInput
    {
        public List<string> Done { get; } = [];

        public bool Active { get; set; } = true;

        public string? Problem => null;

        public bool IsActive(int processId) => Active;

        public void Activate(int processId)
        {
        }

        public bool Key(int processId, string key, bool down) => Add((down ? "+" : "-") + key);

        public bool Type(int processId, Rune character) => Add(character.ToString());

        public bool Move(int processId, double x, double y) => Add(FormattableString.Invariant($"move {x} {y}"));

        public void Button(int processId, GameButton button, bool down) => Add((down ? "+" : "-") + button);

        public void Wheel(int processId, int steps) => Add("wheel " + steps);

        private bool Add(string what)
        {
            Done.Add(what);
            return true;
        }
    }
}
