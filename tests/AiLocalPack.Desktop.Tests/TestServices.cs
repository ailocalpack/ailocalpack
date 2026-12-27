using AiLocalPack.Core.Dependencies;
using AiLocalPack.Core.Fonts;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Launch;
using AiLocalPack.Core.Library;
using AiLocalPack.Core.Registry;
using AiLocalPack.Core.Secrets;
using AiLocalPack.Core.Steam;
using AiLocalPack.Core.Storage;
using AiLocalPack.Core.Background;
using AiLocalPack.Desktop.Agents;
using AiLocalPack.Desktop.Background;
using AiLocalPack.Desktop.Tests.Settings;
using AiLocalPack.Desktop.Covers;
using AiLocalPack.Desktop.Generation;
using AiLocalPack.Desktop.GitHub;
using AiLocalPack.Desktop.Tests.GitHub;
using AiLocalPack.Desktop.Tests.Publishing;
using AiLocalPack.Desktop.Publishing;
using AiLocalPack.Desktop.Ratings;
using AiLocalPack.Desktop.Tests.Ratings;
using AiLocalPack.Desktop.Tests.Requests;
using AiLocalPack.Desktop.Requests;
using AiLocalPack.Desktop.Tests.Generation;
using AiLocalPack.Desktop.Library;
using AiLocalPack.Desktop.Services;
using AiLocalPack.Desktop.Tests.Updates;
using AiLocalPack.Desktop.Updates;
using AiLocalPack.Toolkit.Recipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiLocalPack.Desktop.Tests;

/// <summary>
/// The app's service graph for UI tests: no file logging, app folders and a fake home in a fresh temp folder per graph
/// (never the player's real ones), deleted when the provider is disposed. Steam is never the player's: by default it
/// is "not found" (an empty folder), or the <see cref="SteamFixture"/> a test builds. The registry is never the real
/// one: by default a local folder without an index (unavailable), or the address a test passes. No covers are loaded (no
/// network), UI updates run at once on the calling thread, folders are "opened" into <see cref="FakeShell"/>, the
/// OS pickers are <see cref="FakeFilePicker"/>, games are "started" into <see cref="FakeProcesses"/> and agents are
/// <see cref="FakeAgentHost"/>, GitHub is <see cref="FakeGitHubHost"/>, publishing <see cref="FakePackPublishing"/>, PR reads <see cref="FakePullRequestStatus"/>, ratings <see cref="FakePackDiscussions"/>, translation requests <see cref="FakeRequestDiscussions"/> and app updates <see cref="FakeUpdateSource"/> (quits into <see cref="FakeAppQuit"/>). Generation jobs run <see cref="FakeGenerationStages"/> and the start form's estimate is
/// <see cref="FakeEstimates"/>.
/// </summary>
internal static class TestServices
{
    /// <param name="configure">Replaces services (a later registration wins), e.g. a fake <see cref="IAppTheming"/>.</param>
    /// <param name="steam">Builds Steam games; the library is refreshed once before the graph is returned.</param>
    /// <param name="registry">The registry index address (<c>AILOCALPACK_INDEX_URL</c>): a local folder or an https URL.</param>
    public static ServiceProvider Build(Action<IServiceCollection>? configure = null, Action<SteamFixture>? steam = null, string? registry = null)
    {
        var home = new TempDir();
        string steamRoot;
        if (steam is null)
        {
            steamRoot = home.Dir("no-steam").Combine("no-steam");
        }
        else
        {
            var fixture = new SteamFixture(home, "Steam");
            steam(fixture);
            steamRoot = fixture.Root;
        }

        var env = new OsEnvironment(
            OsEnvironment.Current.Os,
            home.Dir("user").Combine("user"),
            name => name switch
            {
                SteamLocator.RootVariable => steamRoot,

                // Other stores read only <home>/stores (empty unless a test writes a fixture there), never this machine's.
                Core.Stores.StoreLocations.RootVariable => home.Combine("stores"),
                RegistryLocation.IndexUrlVariable => registry ?? home.Combine("no-registry"),

                // Every toolkit engine on, whatever the OS the tests run on (RPG Maker is off on macOS).
                RecipeTools.AllEnginesVariable => "1",
                _ => null,
            });
        var provider = Composition.BuildServices(NullLoggerFactory.Instance, AppPaths.UnderHome(home.Path), env, services =>
        {
            // Created by a factory, so the provider disposes it.
            services.AddSingleton(_ => home);
            services.AddSingleton<ICoverLoader>(NoCoverLoader.Instance);
            services.AddSingleton<IUiDispatcher, ImmediateUiDispatcher>();
            services.AddSingleton<FakeShell>();
            services.AddSingleton<ISystemShell>(sp => sp.GetRequiredService<FakeShell>());
            services.AddSingleton<FakeFilePicker>();
            services.AddSingleton<IFilePicker>(sp => sp.GetRequiredService<FakeFilePicker>());
            services.AddSingleton<FakeProcesses>();
            services.AddSingleton<IProcessList>(sp => sp.GetRequiredService<FakeProcesses>());
            services.AddSingleton<IProcessStarter>(sp => sp.GetRequiredService<FakeProcesses>());

            // Whitelisted fonts that aren't bundled come from a fake server (no route = the test fails loudly).
            services.AddSingleton<FontDownloads>();
            services.AddSingleton(sp => new FontStore(
                sp.GetRequiredService<AppPaths>().Fonts,
                sp.GetRequiredService<FontDownloads>().Http.CreateClient(),
                options: new PackFetchOptions(TimeSpan.FromSeconds(5), Attempts: 1)));

            // Whitelisted dependencies' release files come from a fake server too.
            // The OS never sees tests: no autostart entry, no notification, no window.
            services.AddSingleton<FakeAutostart>();
            services.AddSingleton<IAutostart>(sp => sp.GetRequiredService<FakeAutostart>());
            services.AddSingleton<FakeNotifications>();
            services.AddSingleton<ISystemNotifications>(sp => sp.GetRequiredService<FakeNotifications>());
            services.AddSingleton<FakeAppWindow>();
            services.AddSingleton<IAppWindow>(sp => sp.GetRequiredService<FakeAppWindow>());

            // Agents are never the player's: none installed unless the test says so, nothing downloaded or started.
            services.AddSingleton<FakeAgentHost>();
            services.AddSingleton<IAgentHost>(sp => sp.GetRequiredService<FakeAgentHost>());

            // The player's own models never reach a server or the keychain.
            services.AddSingleton<FakeLlmHost>();
            services.AddSingleton<ILlmHost>(sp => sp.GetRequiredService<FakeLlmHost>());
            services.AddSingleton<ISecretStore>(new FakeSecretStore());

            // GitHub is never the player's: no network, no keychain; signed out unless the test says so.
            services.AddSingleton<FakeGitHubHost>();
            services.AddSingleton<IGitHubHost>(sp => sp.GetRequiredService<FakeGitHubHost>());
            services.AddSingleton<FakePackPublishing>();
            services.AddSingleton<IPackPublishing>(sp => sp.GetRequiredService<FakePackPublishing>());
            services.AddSingleton<FakePullRequestStatus>();
            services.AddSingleton<IPullRequestStatus>(sp => sp.GetRequiredService<FakePullRequestStatus>());
            services.AddSingleton<FakePackDiscussions>();
            services.AddSingleton<IPackDiscussions>(sp => sp.GetRequiredService<FakePackDiscussions>());
            services.AddSingleton<FakeRequestDiscussions>();
            services.AddSingleton<IRequestDiscussions>(sp => sp.GetRequiredService<FakeRequestDiscussions>());

            // The Steam store is never asked: "too many requests" unless the test gives answers (task 80).
            services.AddSingleton<FakeSteamStore>();
            services.AddSingleton<ISteamStoreLanguages>(sp => sp.GetRequiredService<FakeSteamStore>());

            // App updates never touch Velopack or GitHub, and nothing quits the test host.
            services.AddSingleton<FakeUpdateSource>();
            services.AddSingleton<IAppUpdateSource>(sp => sp.GetRequiredService<FakeUpdateSource>());
            services.AddSingleton<FakeAppQuit>();
            services.AddSingleton<IAppQuit>(sp => sp.GetRequiredService<FakeAppQuit>());

            // Generation never runs the real pipeline, and the start form's estimate is the test's.
            services.AddSingleton<FakeGenerationStages>();
            services.AddSingleton<IGenerationStagesFactory>(sp => sp.GetRequiredService<FakeGenerationStages>());
            services.AddSingleton(sp => new FakeFixRunners(sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton<IFixRunnerFactory>(sp => sp.GetRequiredService<FakeFixRunners>());
            services.AddSingleton<FakeEstimates>();
            services.AddSingleton<IGenerationEstimates>(sp => sp.GetRequiredService<FakeEstimates>());
            services.AddSingleton<FakeUpdateBases>();
            services.AddSingleton<IUpdateBases>(sp => sp.GetRequiredService<FakeUpdateBases>());

            services.AddSingleton<DependencyDownloads>();
            services.AddSingleton(sp => new DependencyStore(
                sp.GetRequiredService<AppPaths>().Dependencies,
                sp.GetRequiredService<DependencyDownloads>().Http.CreateClient(),
                options: new PackFetchOptions(TimeSpan.FromSeconds(5), Attempts: 1)));
            configure?.Invoke(services);
        });
        provider.GetRequiredService<TempDir>();
        if (steam is not null)
        {
            // Subscribed before the scan, so the games' own languages (task 80) are read by the time the graph is returned.
            var official = provider.GetRequiredService<GameOfficialLanguages>();
            provider.GetRequiredService<GameLibrary>().Refresh();
            official.WhenIdle.GetAwaiter().GetResult();
        }

        return provider;
    }
}

/// <summary>The Steam store's app details in tests: answers by app ID, "too many requests" for the rest; records what was asked.</summary>
internal sealed class FakeSteamStore : ISteamStoreLanguages
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<uint> _asked = new();

    public Dictionary<uint, SteamStoreLanguagesResult> Answers { get; } = [];

    public IReadOnlyList<uint> Asked => [.. _asked];

    public Task<SteamStoreLanguagesResult> GetAsync(uint appId, CancellationToken cancellationToken = default)
    {
        _asked.Enqueue(appId);
        return Task.FromResult(Answers.TryGetValue(appId, out var answer) ? answer : new SteamStoreLanguagesResult(SteamStoreLookup.RateLimited));
    }
}

/// <summary>The fake server whitelisted fonts are downloaded from in tests.</summary>
internal sealed class FontDownloads : IDisposable
{
    public FakeHttpHandler Http { get; } = new();

    public void Dispose() => Http.Dispose();
}

/// <summary>The fake server whitelisted dependencies are downloaded from in tests.</summary>
internal sealed class DependencyDownloads : IDisposable
{
    public FakeHttpHandler Http { get; } = new();

    public void Dispose() => Http.Dispose();
}

/// <summary>Runs UI updates right away on the calling thread.</summary>
internal sealed class ImmediateUiDispatcher : IUiDispatcher
{
    private readonly Lock _gate = new();

    public void Post(Action action)
    {
        lock (_gate)
        {
            action();
        }
    }
}

/// <summary>Records the folders the app asked the OS to open.</summary>
internal sealed class FakeShell : ISystemShell
{
    public List<string> OpenedFolders { get; } = [];

    public List<Uri> OpenedUrls { get; } = [];

    public bool OpenFolder(string path)
    {
        OpenedFolders.Add(path);
        return true;
    }

    public bool OpenUrl(Uri url)
    {
        OpenedUrls.Add(url);
        return true;
    }

    public List<string> Copied { get; } = [];

    public Task<bool> CopyTextAsync(string text)
    {
        Copied.Add(text);
        return Task.FromResult(true);
    }
}

/// <summary>Answers the OS pickers with what the test set (<c>null</c> = the player cancelled).</summary>
internal sealed class FakeFilePicker : IFilePicker
{
    public string? Folder { get; set; }

    public string? Image { get; set; }

    public Task<string?> PickFolderAsync(string title) => Task.FromResult(Folder);

    public Task<string?> PickImageAsync(string title) => Task.FromResult(Image);

    /// <summary>What the clipboard holds (<c>null</c> = no image).</summary>
    public ClipboardImage? Clipboard { get; set; }

    public Task<ClipboardImage?> ReadClipboardImageAsync() => Task.FromResult(Clipboard);
}

/// <summary>A process list the test fills, recording what the app started instead of starting it.</summary>
internal sealed class FakeProcesses : IProcessList, IProcessStarter
{
    private readonly Lock _lock = new();
    private readonly List<RunningProcess> _running = [];

    public List<Uri> OpenedUrls { get; } = [];

    public List<(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory)> Started { get; } = [];

    /// <summary>Thrown by the next start, as the OS refusing it.</summary>
    public Exception? Refuse { get; set; }

    public void Run(string path)
    {
        lock (_lock)
        {
            _running.Add(new RunningProcess(_running.Count + 100, path));
        }
    }

    public void ExitAll()
    {
        lock (_lock)
        {
            _running.Clear();
        }
    }

    public IReadOnlyList<RunningProcess> Snapshot()
    {
        lock (_lock)
        {
            return [.. _running];
        }
    }

    public void OpenUrl(Uri url)
    {
        ThrowIfRefused();
        OpenedUrls.Add(url);
    }

    public void Start(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        ThrowIfRefused();
        Started.Add((fileName, arguments, workingDirectory));
    }

    private void ThrowIfRefused()
    {
        if (Refuse is { } e)
        {
            Refuse = null;
            throw e;
        }
    }
}

/// <summary>Installed packs the test sets (a broken pack, which the real store can't say until task 33).</summary>
internal sealed class FakeInstalledPacks : IInstalledPacks
{
    public event EventHandler<GameId>? Changed;

    public Dictionary<(GameId Game, string Language), InstalledPackState> Packs { get; } = [];

    /// <summary>Tells the statuses a pack changed, as the store does after an install.</summary>
    public void Raise(GameId game) => Changed?.Invoke(this, game);

    public InstalledPackState? Find(GameId game, string language) =>
        Packs.GetValueOrDefault((game, language));
}

/// <summary>Waits for work the app runs in the background (fire-and-forget commands).</summary>
internal static class Wait
{
    /// <summary>Polls <paramref name="condition"/> until it holds; fails the test after <paramref name="timeout"/> (10 s).</summary>
    public static async Task UntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition didn't hold in time.");
            }

            await Task.Delay(10);
        }
    }
}

/// <summary>An autostart entry kept in memory.</summary>
internal sealed class FakeAutostart : IAutostart
{
    public string? Content { get; private set; }

    public int Writes { get; private set; }

    public string Location => "fake";

    public string? Read() => Content;

    public string Render(AutostartCommand command) => string.Join(' ', [command.Executable, .. command.Arguments]);

    public void Write(string content)
    {
        Content = content;
        Writes++;
    }

    public void Remove() => Content = null;
}

/// <summary>Records the OS notifications the app sent; <see cref="Click"/> plays the player clicking one.</summary>
internal sealed class FakeNotifications : ISystemNotifications
{
    public List<SystemNotification> Shown { get; } = [];

    public event EventHandler<string>? Activated;

    public Task ShowAsync(SystemNotification notification)
    {
        Shown.Add(notification);
        return Task.CompletedTask;
    }

    public void Click(string id) => Activated?.Invoke(this, id);

    public void Dispose()
    {
    }
}

/// <summary>The main window as the test sets it (in front or not), counting the times the app brought it back.</summary>
internal sealed class FakeAppWindow : IAppWindow
{
    public bool IsActive { get; set; }

    public int Shows { get; private set; }

    public void Show()
    {
        Shows++;
        IsActive = true;
    }
}
