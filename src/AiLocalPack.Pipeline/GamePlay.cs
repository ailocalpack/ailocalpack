using System.Diagnostics;
using System.Globalization;
using System.Text;
using AiLocalPack.Agents.Processes;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Install;
using AiLocalPack.Core.Launch;
using AiLocalPack.Core.Storage;
using AiLocalPack.Toolkit.Generation;

namespace AiLocalPack.Pipeline;

/// <summary>What to open for the agent to play.</summary>
/// <param name="BuildFiles">The rebuilt files laid over the game; empty = the untranslated game.</param>
public sealed record GamePlayRequest(Game Game, string GameFolder, string BuildFolder, IReadOnlyList<string> BuildFiles, string JobFolder, GameStartAsk Ask, Action<string> Log);

/// <summary>Opens the game for the agent to play (_Playing the game_ in <c>docs/generation.md</c>).</summary>
public interface IGamePlayer
{
    /// <summary>
    /// Starts the game as a trial and waits for its first picture; the trial lasts until the session is disposed.
    /// <c>Problem</c> = why it can't be opened.
    /// </summary>
    /// <exception cref="IOException">The rebuilt files can't be laid over the game.</exception>
    Task<(IGamePlay? Play, string? Problem)> OpenAsync(GamePlayRequest request, CancellationToken cancellationToken);

    /// <summary>A picture of the player's screens, or <c>null</c>.</summary>
    GameFrame? CaptureScreen();
}

/// <summary>What a look at the played game shows.</summary>
/// <param name="Frame">Its window; <c>null</c> = no window or no picture.</param>
/// <param name="Running">Whether it still runs.</param>
/// <param name="Note">What went differently than asked, in English.</param>
/// <param name="CrashReport">What the OS recorded when it crashed.</param>
public sealed record GameView(GameFrame? Frame, bool Running, string? Note = null, int? ExitCode = null, IReadOnlyList<string>? Output = null, IReadOnlyList<string>? CrashReport = null);

/// <summary>A game the agent plays. Disposing it closes the game and puts its folder back.</summary>
public interface IGamePlay : IAsyncDisposable
{
    /// <summary>How it was started and how long it took to load, in English.</summary>
    string Started { get; }

    Task<GameView> LookAsync(TimeSpan wait, CancellationToken cancellationToken);

    /// <summary>Does <paramref name="actions"/> in order, then looks. Coordinates are pixels of a picture <paramref name="width"/> × <paramref name="height"/>.</summary>
    Task<GameView> ActAsync(IReadOnlyList<GameAction> actions, int width, int height, CancellationToken cancellationToken);
}

public sealed partial class GameTestRunner
{
    public GameFrame? CaptureScreen() => _probe.CaptureScreen();

    /// <summary>Why the agent can't press anything here, or <c>null</c>.</summary>
    private string? InputProblem => input is null ? "Keys and mouse can't be sent to a game on this system." : input.Problem;

    private IGameInput? GameInput => input;

    private OsEnvironment? CrashEnvironment => environment;

    public async Task<(IGamePlay? Play, string? Problem)> OpenAsync(GamePlayRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IsRunning(request.GameFolder))
        {
            return (null, "The player has the game open. Ask them to close it, then start it again.");
        }

        var (starts, problem) = StartsFor(request);
        if (problem is not null)
        {
            return (null, problem);
        }

        var dataRoots = environment is null ? [] : DataFolders(request.Game, request.GameFolder, environment);
        var trial = (trials ?? new GameTrials(AppPaths.UnderHome(Path.Combine(request.JobFolder, "trial-home"))))
            .TryOpen(request.GameFolder, dataRoots, baselines?.Writes(request.Game.Id) ?? [], request.Log);
        if (trial is null)
        {
            return (null, "Another change of the game's files is running (an install or a test run). Try again in a minute.");
        }

        IRunningProcess? process = null;
        var stop = new CancellationTokenSource();
        try
        {
            string? failure = null;
            for (var i = 0; i < starts.Count; i++)
            {
                var start = starts[i];
                trial.Lay(request.BuildFolder, request.BuildFiles, start.Added);
                await WriteAddedAsync(request.Game, request.GameFolder, start.Added, cancellationToken).ConfigureAwait(false);
                request.Log($"Playing: {start}, {(request.BuildFiles.Count > 0 ? "with the translation" : "untranslated")}.");
                try
                {
                    using var cancelled = cancellationToken.Register(stop.Cancel);
                    process = await LaunchAsync(start, stop.Token).ConfigureAwait(false);
                    var play = new Play(this, request, trial, process, stop, start, new Queue<string>());
                    await play.LoadAsync(request.Ask.WaitSeconds is { } seconds ? TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 180)) : null, cancellationToken).ConfigureAwait(false);
                    if (!process.Exit.IsCompleted || i == starts.Count - 1)
                    {
                        return (play, null);
                    }

                    failure = $"It closed by itself after {start} started it.";
                    await process.DisposeAsync().ConfigureAwait(false);
                    process = null;
                    await StoreGameProcess.EndAllAsync(processes!, foreign!, request.GameFolder, os, _options.StoreRestart, _time, cancellationToken).ConfigureAwait(false);
                }
                catch (ProcessStartException e)
                {
                    failure = $"The game couldn't be started ({start}): {e.Message}.";
                }

                Undo(trial, request.Game);
                if (i < starts.Count - 1)
                {
                    request.Log($"Playing: {failure} Trying it through its store.");
                }
            }

            trial.Dispose();
            stop.Dispose();
            return (null, failure);
        }
        catch
        {
            await stop.CancelAsync().ConfigureAwait(false);
            if (process is not null)
            {
                await process.DisposeAsync().ConfigureAwait(false);
            }

            Undo(trial, request.Game);
            trial.Dispose();
            stop.Dispose();
            throw;
        }
    }

    /// <summary>The ways to start the game in the order to try them, or why there are none.</summary>
    private (IReadOnlyList<GameStart> Starts, string? Problem) StartsFor(GamePlayRequest request)
    {
        var ask = request.Ask;
        var via = ask.Via?.Trim().ToLowerInvariant() is { Length: > 0 } text ? text : "auto";
        if (via is not ("auto" or "direct" or "store"))
        {
            return ([], $"`via` is auto, direct or store, not '{ask.Via}'.");
        }

        var store = StoreOf(request.Game);
        if (via == "store")
        {
            return store is null
                ? ([], "This game has no store the app can start it through.")
                : ([StoreStart(request.Game, request.GameFolder, store)], null);
        }

        if (ask.Program is { Length: > 0 } program)
        {
            var folder = PathNames.RealPath(request.GameFolder);
            var full = Path.GetFullPath(Path.Combine(folder, program.Replace('\\', '/')));
            if (Path.IsPathRooted(program) || !File.Exists(full) || !GameProcessMatcher.IsInside(PathNames.RealPath(full), folder, os))
            {
                return ([], $"'{program}' isn't a program inside the game folder (give its relative path).");
            }

            var relative = Path.GetRelativePath(folder, full).Replace('\\', '/');
            return GameLaunchPlanner.PlanProgram(request.GameFolder, os, [new LaunchCandidate(relative, ExecutableFormats.Detect(full))], watchable: true) is ProcessLaunch own
                ? ([With(Direct(request.Game, request.GameFolder, own), ask.Arguments)], null)
                : ([], $"'{program}' isn't a program this computer runs.");
        }

        var (launch, skip) = Plan(request.Game, request.GameFolder, os);
        if (via == "direct" || ask.Arguments is { Count: > 0 })
        {
            // Asked for: tried even when it looks like only the store starts it.
            return launch is not null
                ? ([With(Direct(request.Game, request.GameFolder, launch), ask.Arguments)], null)
                : ([], $"The game can't be started directly: {skip!.Detail} Leave out `via` and `arguments` to start it through its store.");
        }

        var (start, none) = StartFor(request.Game, request.GameFolder);
        if (start is null)
        {
            return ([], none!.Detail);
        }

        return store is null || start.Store is not null ? ([start], null)
            : baselines?.Find(request.Game) is { ViaStore: true } ? ([StoreStart(request.Game, request.GameFolder, store)], null)
            : ([start, StoreStart(request.Game, request.GameFolder, store)], null);
    }

    private static GameStart StoreStart(Game game, string gameFolder, Uri store) => new(null, store, Path.Combine(gameFolder, game.MainExecutable ?? game.Name), null, gameFolder);

    private static GameStart With(GameStart start, IReadOnlyList<string>? arguments) =>
        arguments is { Count: > 0 } ? start with { Spec = new ProcessSpec(start.Spec!.FileName, [.. start.Spec.Arguments, .. arguments]) { WorkingDirectory = start.Spec.WorkingDirectory, Environment = start.Spec.Environment } } : start;

    /// <summary>One game the agent plays.</summary>
    private sealed class Play(GameTestRunner owner, GamePlayRequest request, GameTrial trial, IRunningProcess process, CancellationTokenSource stop, GameStart start, Queue<string> output) : IGamePlay
    {
        private const int MaxText = 500;
        private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan Press = TimeSpan.FromMilliseconds(60);
        private static readonly TimeSpan Between = TimeSpan.FromMilliseconds(120);

        private readonly Task _reading = ReadOutputAsync(process, output);
        private readonly DateTimeOffset _opened = DateTimeOffset.UtcNow;
        private TimeSpan? _ready;
        private bool _disposed;

        public string Started => $"Started with {start}. " + (_ready is { } ready ? $"It loaded in {Seconds(ready)}." : "It hasn't read as loaded yet.");

        /// <summary>Waits until the game has loaded, or for <paramref name="limit"/>.</summary>
        public async Task LoadAsync(TimeSpan? limit, CancellationToken cancellationToken)
        {
            var options = owner._options;
            var clock = Stopwatch.StartNew();
            var reads = new List<(TimeSpan At, long Bytes)>();
            var watched = process.Id;
            TimeSpan? firstPicture = null;
            while (clock.Elapsed < (limit ?? options.MaxReady))
            {
                var wait = Task.Delay(options.Sample, owner._time, cancellationToken);
                if (await Task.WhenAny(wait, process.Exit).ConfigureAwait(false) == process.Exit)
                {
                    return;
                }

                await wait.ConfigureAwait(false);
                var now = clock.Elapsed;
                if (process.Id != watched)
                {
                    watched = process.Id;
                    reads.Clear();
                }

                if (owner._probe.CanCapture && firstPicture is null && owner._probe.Capture(process.Id) is { HasContent: true })
                {
                    firstPicture = now;
                }

                if (owner._probe.ReadBytes(process.Id) is { } bytes)
                {
                    reads.Add((now, bytes));
                }

                if (now >= options.MinReady && owner.IsLoaded(now, firstPicture, reads))
                {
                    _ready = now;
                    return;
                }
            }
        }

        public async Task<GameView> LookAsync(TimeSpan wait, CancellationToken cancellationToken)
        {
            await PauseAsync(wait > MaxWait ? MaxWait : wait, cancellationToken).ConfigureAwait(false);
            return See(null);
        }

        public async Task<GameView> ActAsync(IReadOnlyList<GameAction> actions, int width, int height, CancellationToken cancellationToken)
        {
            if (owner.InputProblem is { } problem)
            {
                return See(problem);
            }

            var input = owner.GameInput!;
            if (!input.IsActive(process.Id))
            {
                input.Activate(process.Id);
                await PauseAsync(TimeSpan.FromMilliseconds(400), cancellationToken).ConfigureAwait(false);
            }

            for (var i = 0; i < actions.Count; i++)
            {
                if (process.Exit.IsCompleted)
                {
                    return See($"The game closed before action {Number(i)}.");
                }

                if (await DoAsync(input, actions[i], width, height, cancellationToken).ConfigureAwait(false) is { } note)
                {
                    return See($"Stopped at action {Number(i)}: {note}");
                }

                await PauseAsync(Between, cancellationToken).ConfigureAwait(false);
            }

            await PauseAsync(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            return See(null);

            static string Number(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await stop.CancelAsync().ConfigureAwait(false);
            await process.DisposeAsync().ConfigureAwait(false);
            await _reading.ConfigureAwait(false);
            try
            {
                owner.Undo(trial, request.Game);
            }
            finally
            {
                // Also when a file couldn't be put back: the trial's end tries once more and releases the install lock.
                trial.Dispose();
                stop.Dispose();
            }

            request.Log("Playing: the game is closed and its folder is as before.");
        }

        /// <summary>Does one action; what stopped it, or <c>null</c>.</summary>
        private async Task<string?> DoAsync(IGameInput input, GameAction action, int width, int height, CancellationToken cancellationToken)
        {
            const string left = "the game's window isn't in front (the player switched to another program, or a dialog covers it), and input never goes to another window.";
            var id = process.Id;
            var what = action.Do?.Trim().ToLowerInvariant();
            if (what == "wait")
            {
                await PauseAsync(TimeSpan.FromMilliseconds(Math.Clamp(action.Ms ?? 1000, 0, (int)MaxWait.TotalMilliseconds)), cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (!input.IsActive(id))
            {
                return left;
            }

            (double X, double Y)? Place(double? x, double? y) =>
                x is { } px && y is { } py && width > 0 && height > 0 && px >= 0 && py >= 0 && px <= width && py <= height ? (px / width, py / height) : null;

            var button = action.Button?.Trim().ToLowerInvariant() switch { "right" => GameButton.Right, "middle" => GameButton.Middle, _ => GameButton.Left };
            var times = Math.Clamp(action.Times ?? 1, 1, 50);
            var hold = action.HoldMs is { } ms ? TimeSpan.FromMilliseconds(Math.Clamp(ms, 1, 30_000)) : Press;
            switch (what)
            {
                case "key":
                    if (GameKeys.Parse(action.Key, out var bad) is not { } keys)
                    {
                        return bad;
                    }

                    for (var n = 0; n < times; n++)
                    {
                        if (!input.IsActive(id))
                        {
                            return left;
                        }

                        var pressed = new Stack<string>();
                        try
                        {
                            foreach (var key in keys)
                            {
                                if (!input.Key(id, key, down: true))
                                {
                                    return $"The key '{key}' can't be pressed here.";
                                }

                                pressed.Push(key);
                            }

                            await PauseAsync(hold, cancellationToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            // Always let go, whoever is in front by now: a key left down would stay down for the player.
                            while (pressed.TryPop(out var key))
                            {
                                input.Key(id, key, down: false);
                            }
                        }

                        await PauseAsync(Press, cancellationToken).ConfigureAwait(false);
                    }

                    return null;
                case "type":
                    if (action.Text is not { Length: > 0 and <= MaxText } text)
                    {
                        return $"`text` has 1 to {MaxText} characters.";
                    }

                    foreach (var character in text.EnumerateRunes())
                    {
                        if (!input.IsActive(id))
                        {
                            return left;
                        }

                        if (!input.Type(id, character))
                        {
                            return $"'{character}' can't be typed with this keyboard.";
                        }

                        await PauseAsync(TimeSpan.FromMilliseconds(25), cancellationToken).ConfigureAwait(false);
                    }

                    return null;
                case "move" or "click" or "drag" or "scroll":
                    var middle = what == "scroll" && action.X is null && action.Y is null;
                    if ((middle ? (0.5, 0.5) : Place(action.X, action.Y)) is not { } at)
                    {
                        return $"x and y must lie inside the last picture ({width} × {height}).";
                    }

                    if (!input.Move(id, at.Item1, at.Item2))
                    {
                        return "the game has no window.";
                    }

                    await PauseAsync(Press, cancellationToken).ConfigureAwait(false);
                    if (what == "scroll")
                    {
                        input.Wheel(id, Math.Clamp(action.Amount ?? 1, -50, 50));
                    }
                    else if (what == "click")
                    {
                        for (var n = 0; n < times; n++)
                        {
                            if (!input.IsActive(id))
                            {
                                return left;
                            }

                            await HoldButtonAsync(input, id, button, () => PauseAsync(hold, cancellationToken)).ConfigureAwait(false);
                            await PauseAsync(Press, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    else if (what == "drag")
                    {
                        if (Place(action.ToX, action.ToY) is not { } to)
                        {
                            return $"toX and toY must lie inside the last picture ({width} × {height}).";
                        }

                        await HoldButtonAsync(input, id, button, async () =>
                        {
                            for (var step = 1; step <= 10; step++)
                            {
                                input.Move(id, at.Item1 + (to.X - at.Item1) * step / 10, at.Item2 + (to.Y - at.Item2) * step / 10);
                                await PauseAsync(TimeSpan.FromMilliseconds(30), cancellationToken).ConfigureAwait(false);
                            }
                        }).ConfigureAwait(false);
                    }

                    return null;
                default:
                    return $"`do` is key, type, click, move, drag, scroll or wait, not '{action.Do}'.";
            }
        }

        private static async Task HoldButtonAsync(IGameInput input, int id, GameButton button, Func<Task> meanwhile)
        {
            input.Button(id, button, down: true);
            try
            {
                await meanwhile().ConfigureAwait(false);
            }
            finally
            {
                input.Button(id, button, down: false);
            }
        }

        private async Task PauseAsync(TimeSpan time, CancellationToken cancellationToken)
        {
            if (time > TimeSpan.Zero)
            {
                await Task.WhenAny(Task.Delay(time, owner._time, cancellationToken), process.Exit).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        private GameView See(string? note)
        {
            if (process.Exit.IsCompletedSuccessfully)
            {
                var code = process.Exit.Result.ExitCode;
                var crash = code == 0 || owner.CrashEnvironment is not { } system ? null : CrashReports.Find(system, start.Program, _opened);
                return new GameView(null, false, note, code, Tail(), crash?.Lines);
            }

            return new GameView(owner._probe.CanCapture ? owner._probe.Capture(process.Id) : null, true, note);
        }

        private List<string> Tail()
        {
            lock (output)
            {
                return [.. output];
            }
        }

        private static async Task ReadOutputAsync(IRunningProcess process, Queue<string> output)
        {
            await foreach (var line in process.ReadLinesAsync(CancellationToken.None).ConfigureAwait(false))
            {
                if (line.Text.Trim() is { Length: > 0 } text)
                {
                    lock (output)
                    {
                        output.Enqueue(text.Length > 500 ? text[..500] : text);
                        if (output.Count > 40)
                        {
                            output.Dequeue();
                        }
                    }
                }
            }
        }
    }
}
