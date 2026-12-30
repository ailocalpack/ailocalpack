using AiLocalPack.Agents.Processes;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Install;
using AiLocalPack.Core.Launch;
using AiLocalPack.Core.Steam;
using AiLocalPack.Core.Storage;
using AiLocalPack.Core.Stores;
using AiLocalPack.Toolkit.Engines;
using AiLocalPack.Toolkit.Generation;

namespace AiLocalPack.Pipeline;

/// <summary>How a run starts the game: its program directly, or its store.</summary>
/// <param name="Spec">The direct start; <c>null</c> = only the store starts it.</param>
/// <param name="Store">The store's address when it starts the game.</param>
/// <param name="Program">The game's program (for crash reports and messages).</param>
/// <param name="Folder">The game folder.</param>
/// <param name="AppIdFile"><c>steam_appid.txt</c> to put beside the program for a direct start, else <c>null</c>.</param>
internal sealed record GameStart(ProcessSpec? Spec, Uri? Store, string Program, string? AppIdFile, string Folder)
{
    /// <summary>Files the run adds to the game folder (taken off again).</summary>
    public IReadOnlyList<string> Added => Store is null && AppIdFile is not null ? [AppIdFile] : [];

    public override string ToString() => Store?.AbsoluteUri
        ?? string.Join(' ', new[] { Program }.Concat(Spec!.Arguments).Select(a => a.Contains(' ', StringComparison.Ordinal) ? $"\"{a}\"" : a)) + $" (in {Spec.WorkingDirectory})";
}

public sealed partial class GameTestRunner
{
    private bool IsRunning(string gameFolder) =>
        processes is not null && GameProcessMatcher.Find(processes.Snapshot(), PathNames.RealPath(gameFolder), os).Count > 0;

    private static IReadOnlyList<GameWriteRoot> DataFolders(Game game, string gameFolder, OsEnvironment environment) =>
        GameDataFolders.For(gameFolder, new EngineDetector().Detect(gameFolder).Kind.Engine, game.Name, environment);

    /// <summary>The store that can start the game here and be followed, or <c>null</c>.</summary>
    private Uri? StoreOf(Game game) =>
        starter is not null && foreign is not null && processes is not null && !IsStoreReplaced(game) ? GameLaunchPlanner.StoreUrl(game) : null;

    /// <summary>
    /// The library comes from a stand-in folder (dev, tests), so this machine's store doesn't have the game: asking it
    /// would open the player's own store for nothing and wait <see cref="TestRunOptions.StoreStart"/>.
    /// </summary>
    private bool IsStoreReplaced(Game game) =>
        environment?.GetVariable(game.Id.SteamAppId is not null ? SteamLocator.RootVariable : StoreLocations.RootVariable) is not null;

    /// <summary>The start of a run: directly when the OS can, through the store for a game only the store runs, else why there is none.</summary>
    private (GameStart? Start, TestRunResult? Skip) StartFor(Game game, string gameFolder)
    {
        var (launch, skip) = Plan(game, gameFolder, os);
        if (launch is not null)
        {
            return (Direct(game, gameFolder, launch), null);
        }

        // Steam's DRM; a Windows game on Linux (Proton, Heroic's Wine). Nothing runs a Windows game on macOS.
        var storeRuns = skip!.Skip == TestRunSkip.SteamDrm || (skip.Skip == TestRunSkip.OtherPlatform && os == OsKind.Linux && game.Platform is OsKind.Windows or null);
        return storeRuns && StoreOf(game) is { } store
            ? (new GameStart(null, store, Path.Combine(gameFolder, game.MainExecutable ?? game.Name), null, gameFolder), null)
            : (null, skip);
    }

    private static GameStart Direct(Game game, string gameFolder, ProcessLaunch launch)
    {
        string? appId = null;
        if (game.Id.SteamAppId is not null)
        {
            var file = Path.GetRelativePath(gameFolder, Path.Combine(launch.WorkingDirectory, "steam_appid.txt")).Replace('\\', '/');
            appId = !file.StartsWith("..", StringComparison.Ordinal) && !File.Exists(Path.Combine(gameFolder, file)) ? file : null;
        }

        return new GameStart(Spec(launch, game), null, launch.FileName, appId, gameFolder);
    }

    /// <exception cref="ProcessStartException">It can't be started.</exception>
    private async Task<IRunningProcess> LaunchAsync(GameStart start, CancellationToken stop) =>
        start.Store is { } store
            ? await StoreGameProcess.StartAsync(store, starter!, processes!, foreign!, start.Folder, os, _options.StoreStart, _time, stop).ConfigureAwait(false)
            : runner.Start(start.Spec!, stop);
}
