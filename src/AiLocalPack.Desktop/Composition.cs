using System.Net;
using System.Net.Http.Headers;
using AiLocalPack.Core.AntiCheat;
using AiLocalPack.Core.Activity;
using AiLocalPack.Core.Dependencies;
using AiLocalPack.Core.Fonts;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.GitHub;
using AiLocalPack.Core.Secrets;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Install;
using AiLocalPack.Core.Launch;
using AiLocalPack.Core.Packs;
using AiLocalPack.Core.Registry;
using AiLocalPack.Core.Settings;
using AiLocalPack.Core.Steam;
using AiLocalPack.Core.Stores;
using AiLocalPack.Core.Storage;
using AiLocalPack.Desktop.Activity;
using AiLocalPack.Core.Background;
using AiLocalPack.Desktop.AddGame;
using AiLocalPack.Desktop.Background;
using AiLocalPack.Desktop.Covers;
using AiLocalPack.Desktop.Generation;
using AiLocalPack.Desktop.GitHub;
using AiLocalPack.Desktop.Dialogs;
using AiLocalPack.Desktop.Install;
using AiLocalPack.Desktop.Library;
using AiLocalPack.Desktop.Localization;
using AiLocalPack.Desktop.Navigation;
using AiLocalPack.Desktop.Publishing;
using AiLocalPack.Desktop.Welcome;
using AiLocalPack.Desktop.Ratings;
using AiLocalPack.Desktop.Requests;
using AiLocalPack.Core.Requests;
using AiLocalPack.Core.Ratings;
using AiLocalPack.Core.Publishing;
using AiLocalPack.Desktop.Registry;
using AiLocalPack.Desktop.Resources;
using AiLocalPack.Desktop.Services;
using AiLocalPack.Desktop.Startup;
using AiLocalPack.Desktop.ViewModels;
using AiLocalPack.Desktop.ViewModels.Settings;
using AiLocalPack.Desktop.ViewModels.GitHub;
using AiLocalPack.Desktop.Updates;
using AiLocalPack.Desktop.ViewModels.Settings.About;
using AiLocalPack.Desktop.ViewModels.Settings.Agents;
using AiLocalPack.Desktop.ViewModels.Settings.GitHub;
using AiLocalPack.Desktop.ViewModels.Settings.Libraries;
using AiLocalPack.Desktop.ViewModels.Settings.Storage;
using AiLocalPack.Toolkit.AntiCheat;
using AiLocalPack.Toolkit.Dependencies;
using AiLocalPack.Toolkit.Engines;
using AiLocalPack.Toolkit.Folders;
using AiLocalPack.Toolkit.Fonts;
using AiLocalPack.Toolkit.Generation;
using AiLocalPack.Toolkit.Recipes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using AiLocalPack.Agents.Install;
using AiLocalPack.Agents.Processes;
using AiLocalPack.Pipeline;
using AiLocalPack.Desktop.Agents;

namespace AiLocalPack.Desktop;

/// <summary>The app's service graph. Tests build it too, with their own logger factory.</summary>
internal static class Composition
{
    /// <param name="configure">Runs last, so tests can replace services (a later registration wins).</param>
    public static ServiceProvider BuildServices(
        ILoggerFactory loggerFactory, AppPaths paths, OsEnvironment env, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton(env);
        services.AddSingleton(loggerFactory);
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<SettingsStore>();
        services.AddSingleton(Localizer.Current);
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<IPageFactory, PageFactory>();
        services.AddSingleton<IAppTheming, AvaloniaAppTheming>();
        services.AddSingleton<SettingsApplier>();
        services.AddSingleton<IUiDispatcher, AvaloniaUiDispatcher>();
        services.AddSingleton<ISystemShell, SystemShell>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<WelcomeTour>();
        services.AddSingleton<IFilePicker, AvaloniaFilePicker>();
        AddGames(services);
        services.AddSingleton(sp => new RegistryIndexClient(
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<AppPaths>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<RegistryIndexClient>>()));
        services.AddSingleton<PackIndex>();
        services.AddSingleton(sp => new PackManifestClient(sp.GetRequiredService<HttpClient>(), logger: sp.GetRequiredService<ILogger<PackManifestClient>>()));
        services.AddSingleton(RecipeTools.Create(env));
        services.AddSingleton<IRecipeTools>(sp => sp.GetRequiredService<RecipeTools>());
        services.AddSingleton(sp => new PackCompatibilityChecker(sp.GetRequiredService<FileHashCache>(), sp.GetRequiredService<IRecipeTools>()));
        services.AddSingleton<PackManifests>();
        services.AddSingleton(sp => new PackCache(sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<ILogger<PackCache>>()));
        services.AddSingleton(sp => new PackFetcher(
            sp.GetRequiredService<PackManifestClient>(),
            PackFetcher.CreateHttpClient(new ProductInfoHeaderValue("ailocalpack", typeof(Composition).Assembly.GetName().Version?.ToString(3) ?? "0.0.0")),
            sp.GetRequiredService<PackCache>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PackFetcher>>()));
        services.AddSingleton(FontWhitelist.Bundled);
        services.AddSingleton(sp => new FontStore(
            sp.GetRequiredService<AppPaths>(),
            PackFetcher.CreateHttpClient(new ProductInfoHeaderValue("ailocalpack", typeof(Composition).Assembly.GetName().Version?.ToString(3) ?? "0.0.0")),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<FontStore>>()));
        services.AddSingleton(sp => new FontFixer(sp.GetRequiredService<FontWhitelist>(), sp.GetRequiredService<FontStore>(), sp.GetRequiredService<ILogger<FontFixer>>()));
        services.AddSingleton(sp => new DependencyStore(
            sp.GetRequiredService<AppPaths>(),
            PackFetcher.CreateHttpClient(new ProductInfoHeaderValue("ailocalpack", typeof(Composition).Assembly.GetName().Version?.ToString(3) ?? "0.0.0")),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<DependencyStore>>()));
        services.AddSingleton(sp => new DependencyPreparer(sp.GetRequiredService<DependencyStore>(), sp.GetRequiredService<EngineDetector>()));
        services.AddSingleton(sp => new InstalledPackStore(
            sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<ILogger<InstalledPackStore>>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new PackInstaller(
            sp.GetRequiredService<AppPaths>(),
            sp.GetRequiredService<InstalledPackStore>(),
            sp.GetRequiredService<AntiCheatPolicy>(),
            sp.GetRequiredService<IProcessList>(),
            sp.GetRequiredService<OsEnvironment>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PackInstaller>>()));
        services.AddSingleton<IInstalledPacks, StoreInstalledPacks>();
        services.AddSingleton<IDiskSpace, SystemDiskSpace>();
        services.AddSingleton(sp => new BackupLocation(
            sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<IDiskSpace>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<BackupLocation>>()));
        services.AddSingleton(sp => new AppCache(sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<ILogger<AppCache>>()));
        services.AddSingleton<PackInstallService>();
        services.AddSingleton<InstalledPackMonitor>();
        services.AddSingleton<ToastService>();
        services.AddSingleton(sp => new ActivityStore(sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<ActivityStore>>()));
        services.AddSingleton<ActivityRecorder>();
        services.AddSingleton<GenerationActivityRecorder>();
        services.AddSingleton<InstallFlow>();
        services.AddSingleton<ActivityPanelViewModel>();
        services.AddSingleton<GameStatuses>();
        // App updates (task 67): Velopack over GitHub Releases (AILOCALPACK_UPDATE_URL: a dev feed).
        services.AddSingleton<IAppUpdateSource, VelopackUpdateSource>();
        services.AddSingleton<IAppQuit, DesktopAppQuit>();
        services.AddSingleton<AppUpdater>();
        services.AddSingleton<AppUpdateRestart>();
        AddBackground(services, env, paths, loggerFactory);
        AddAgents(services);
        AddGitHub(services);
        AddGeneration(services);
        services.AddSingleton<AppStartup>();
        services.AddSingleton(sp => sp.GetRequiredService<AppStartup>().Progress);
        services.AddTransient<SplashViewModel>();
        services.AddSingleton<MainWindowViewModel>();
        AddSettingsSections(services);
        services.AddSingleton<SettingsPreloader>();
        configure?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    /// <summary>Tray, start with the system, background re-checks, OS notifications (task 39).</summary>
    private static void AddBackground(IServiceCollection services, OsEnvironment env, AppPaths paths, ILoggerFactory loggerFactory)
    {
        services.AddSingleton<IWindowsRegistryWriter>(WindowsRegistry.Instance);
        services.AddSingleton(sp => Autostart.For(env, sp.GetRequiredService<IWindowsRegistryWriter>()));
        // A throwaway or portable home (AILOCALPACK_HOME: dev, tests) never registers itself at sign-in.
        services.AddSingleton(_ => new AutostartTarget(env.GetVariable(AppPaths.HomeVariable) is null
            ? AutostartCommand.ForCurrentProcess(env, Environment.ProcessPath, System.Reflection.Assembly.GetEntryAssembly()?.Location)
            : null));
        services.AddSingleton(sp => new SteamManifestWatcher(sp.GetRequiredService<ILogger<SteamManifestWatcher>>()));
        services.AddSingleton<BackgroundChecks>();
        services.AddSingleton<AppWindowHost>();
        services.AddSingleton<IAppWindow>(sp => sp.GetRequiredService<AppWindowHost>());
        services.AddSingleton(_ => SystemNotifications.Create(env, paths, loggerFactory));
        services.AddSingleton<ActivityNotifier>();
        services.AddSingleton<TrayHost>();
    }

    /// <summary>AI agents: their programs, the app's own copies, sign-in (tasks 40–44).</summary>
    private static void AddAgents(IServiceCollection services)
    {
        services.AddSingleton<IProcessRunner>(_ => new ProcessRunner());
        services.AddSingleton(sp =>
        {
            // Downloads keep the stored bytes (hashes are of them) and have their own timeouts.
            var http = AgentInstaller.CreateHttpClient();
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ailocalpack", typeof(Composition).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"));
            return AgentInstaller.Create(sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<OsEnvironment>(), http, sp.GetRequiredService<ILogger<AgentInstaller>>());
        });
        services.AddSingleton<IAgentHost, AgentHost>();

        // The player's own models: keys in the OS keychain (the same store as the GitHub token), one HTTP client for all runs.
        services.AddSingleton<ISecretStore>(sp => SecretStores.Create(sp.GetRequiredService<OsEnvironment>()));
        services.AddSingleton<ILlmHost, LlmHost>();
        services.AddSingleton<AgentUpdates>();
    }

    private static ProductInfoHeaderValue UserAgent => new("ailocalpack", typeof(Composition).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");

    /// <summary>GitHub sign-in: the session (token in the OS keychain), the Device Flow panel (tasks 58–59), publishing (tasks 60–61), PR tracking (task 62).</summary>
    private static void AddGitHub(IServiceCollection services)
    {
        // One session for sign-in and publishing; the publish client has its own client (uploads take longer than 30 s).
        services.AddSingleton(sp =>
        {
            var env = sp.GetRequiredService<OsEnvironment>();
            var app = GitHubOAuthApp.Resolve(env);
            var http = GitHubOAuthApp.CreateHttpClient(UserAgent);
            var time = sp.GetRequiredService<TimeProvider>();
            return new GitHubSession(
                SecretStores.Create(env),
                new GitHubDeviceFlow(http, app, time, logger: sp.GetRequiredService<ILogger<GitHubDeviceFlow>>()),
                new GitHubUserClient(http, app),
                sp.GetRequiredService<AppPaths>(),
                app,
                time,
                sp.GetRequiredService<ILogger<GitHubSession>>());
        });
        services.AddSingleton<IGitHubHost>(sp => new GitHubHost(
            sp.GetRequiredService<GitHubSession>(), GitHubOAuthApp.CreateHttpClient(UserAgent), sp.GetRequiredService<ILogger<GitHubHost>>()));
        services.AddTransient<GitHubSignInViewModel>();

        // Publishing (tasks 60–61): the registry is ailocalpack/registry, or AILOCALPACK_REGISTRY in dev.
        services.AddSingleton<IPackPublishing>(sp =>
        {
            var http = GitHubOAuthApp.CreateHttpClient(UserAgent);
            http.Timeout = TimeSpan.FromMinutes(10);
            return new PackPublishing(
                new PackPublisher(
                    sp.GetRequiredService<GitHubSession>(),
                    http,
                    sp.GetRequiredService<LocalPackStore>(),
                    sp.GetRequiredService<AppPaths>(),
                    sp.GetRequiredService<TimeProvider>(),
                    logger: sp.GetRequiredService<ILogger<PackPublisher>>()),
                RegistryRepo.Resolve(sp.GetRequiredService<OsEnvironment>()));
        });
        services.AddSingleton<PublishFlow>();

        // PR tracking (task 62): conditional reads with the player's token when signed in, else anonymous.
        services.AddSingleton<IPullRequestStatus>(sp => new PullRequestStatusSource(
            new PullRequestStatusClient(GitHubOAuthApp.CreateHttpClient(UserAgent), sp.GetRequiredService<GitHubSession>().App, sp.GetRequiredService<TimeProvider>()),
            sp.GetRequiredService<GitHubSession>()));
        services.AddSingleton<PullRequestTracker>();

        // Ratings (task 63): likes and works / doesn't-work reports in the pack's Discussion, with the player's token.
        services.AddSingleton(sp => new PackRatingStore(sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<PackRatingStore>>()));
        services.AddSingleton<IPackDiscussions>(sp => new PackDiscussions(
            new PackDiscussionClient(GitHubOAuthApp.CreateHttpClient(UserAgent), sp.GetRequiredService<GitHubSession>().App, sp.GetRequiredService<TimeProvider>()),
            sp.GetRequiredService<GitHubSession>()));
        services.AddSingleton<PackRatings>();

        // Translation requests (task 74): asks, votes and claims in the registry's Requests Discussions, with the player's token.
        services.AddSingleton(sp => new TranslationRequestStore(sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<TranslationRequestStore>>()));
        services.AddSingleton<IRequestDiscussions>(sp => new RequestDiscussions(
            new TranslationRequestClient(GitHubOAuthApp.CreateHttpClient(UserAgent), sp.GetRequiredService<GitHubSession>().App, sp.GetRequiredService<TimeProvider>()),
            sp.GetRequiredService<GitHubSession>(),
            RegistryRepo.Resolve(sp.GetRequiredService<OsEnvironment>())));
        services.AddSingleton<TranslationRequests>();
    }

    /// <summary>Generation jobs: estimate, job folders, the pipeline's stages (tasks 46–52).</summary>
    private static void AddGeneration(IServiceCollection services)
    {
        services.AddSingleton<GenerationJobStore>();
        services.AddSingleton(sp => new GenerationJobFolders(sp.GetRequiredService<AppPaths>(), new SystemDiskSpace()));
        services.AddSingleton(sp => new GenerationEstimator(sp.GetRequiredService<RecipeTools>(), sp.GetRequiredService<GenerationJobFolders>(), sp.GetRequiredService<EngineDetector>()));
        services.AddSingleton<IGenerationEstimates, GenerationEstimates>();
        services.AddSingleton<IUpdateBases, UpdateBases>();
        services.AddSingleton(sp => new ReferenceFetcher(sp.GetRequiredService<PackManifestClient>(), sp.GetRequiredService<PackFetcher>(), sp.GetRequiredService<ILogger<ReferenceFetcher>>()));
        services.AddSingleton(sp => new LocalPackStore(sp.GetRequiredService<AppPaths>(), sp.GetRequiredService<ILogger<LocalPackStore>>()));
        services.AddSingleton(sp => new TestRunBaselines(sp.GetRequiredService<AppPaths>().TestRuns));
        services.AddSingleton<IGameTestRunner>(sp => new GameTestRunner(
            sp.GetRequiredService<IProcessRunner>(),
            sp.GetRequiredService<OsEnvironment>().Os,
            probe: GameProbes.For(sp.GetRequiredService<OsEnvironment>().Os),
            baselines: sp.GetRequiredService<TestRunBaselines>(),
            environment: sp.GetRequiredService<OsEnvironment>(),
            processes: sp.GetRequiredService<IProcessList>(),
            trials: new GameTrials(sp.GetRequiredService<AppPaths>(), FileCloner.Create(), sp.GetRequiredService<ILogger<GameTrials>>()),
            starter: sp.GetRequiredService<IProcessStarter>(),
            foreign: new SystemForeignProcesses(),
            input: GameInputs.For(sp.GetRequiredService<OsEnvironment>().Os)));
        services.AddSingleton<AgentPermissionDesk>();
        services.AddSingleton<AgentLimits>();
        services.AddSingleton(sp => new GameViews(sp.GetRequiredService<AppPaths>()));
        services.AddSingleton<PipelineStagesFactory>();
        services.AddSingleton<IGenerationStagesFactory>(sp => sp.GetRequiredService<PipelineStagesFactory>());
        services.AddSingleton<IFixRunnerFactory>(sp => sp.GetRequiredService<PipelineStagesFactory>());
        services.AddSingleton<FixService>();
        services.AddSingleton<LocalPacks>();
        services.AddSingleton<GenerationService>();
    }

    /// <summary>Game catalog, Steam scan, detection and covers.</summary>
    private static void AddGames(IServiceCollection services)
    {
        services.AddSingleton<GameCatalog>();
        services.AddSingleton(sp => new SteamLocator(sp.GetRequiredService<OsEnvironment>()));
        services.AddSingleton(sp => new SteamLibraryScanner(sp.GetRequiredService<SteamLocator>(), sp.GetService<ILogger<SteamLibraryScanner>>()));
        services.AddSingleton(sp => new StoreLocations(sp.GetRequiredService<OsEnvironment>()));
        services.AddSingleton<IGameStore, EpicStore>();
        services.AddSingleton<IGameStore, GogStore>();
        services.AddSingleton<IGameStore, EaAppStore>();
        services.AddSingleton(sp => new EngineDetector(sp.GetService<ILogger<EngineDetector>>()));
        services.AddSingleton(sp => AntiCheatPolicy.Bundled);
        services.AddSingleton<AntiCheatRules>();
        services.AddSingleton(sp =>
        {
            var rules = new Lazy<AntiCheatRules>(sp.GetRequiredService<AntiCheatRules>);
            return new AntiCheatDetector(() => rules.Value.Current, sp.GetService<ILogger<AntiCheatDetector>>());
        });
        services.AddSingleton<GameLibrary>();
        services.AddSingleton(sp => new OfficialLanguageStore(sp.GetRequiredService<AppPaths>(), sp.GetService<ILogger<OfficialLanguageStore>>()));
        services.AddSingleton<ISteamStoreLanguages>(sp => new SteamStoreLanguages(sp.GetRequiredService<HttpClient>()));
        services.AddSingleton<GameOfficialLanguages>();
        services.AddSingleton<IProcessList, SystemProcessList>();
        services.AddSingleton<IProcessStarter, SystemProcessStarter>();
        services.AddSingleton<GameSessions>();
        services.AddSingleton(_ =>
        {
            // GitHub Pages serves index.json compressed when asked.
            var http = new HttpClient(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
            {
                Timeout = TimeSpan.FromSeconds(20),
            };
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ailocalpack", typeof(Composition).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"));
            return http;
        });
        services.AddSingleton(sp => new CoverResolver(
            sp.GetRequiredService<SteamLocator>().FindRoots,
            sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<AppPaths>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<CoverResolver>>()));
        services.AddSingleton<ManualCoverStore>();
        services.AddSingleton<ICoverLoader, CoverLoader>();

        // Adding a game folder (design §2)
        services.AddSingleton(sp => FileHashCache.Load(sp.GetRequiredService<AppPaths>().FileHashes, sp.GetService<ILogger<FileHashCache>>()));
        services.AddSingleton(sp => new FolderRecognizer(sp.GetRequiredService<EngineDetector>(), sp.GetService<ILogger<FolderRecognizer>>()));
        services.AddSingleton(sp => new GameFingerprinter(sp.GetRequiredService<FileHashCache>(), sp.GetService<ILogger<GameFingerprinter>>()));
        services.AddSingleton(sp => new GameIconExtractor(sp.GetService<ILogger<GameIconExtractor>>()));
        services.AddSingleton<GameFolderAnalyzer>();
    }

    /// <summary>Settings sections, in the order of the section list. A section without rows yet shows "coming in a later version".</summary>
    private static void AddSettingsSections(IServiceCollection services)
    {
        services.AddSingleton<GeneralSettingsSection>();
        services.AddSingleton<SettingsSection>(sp => sp.GetRequiredService<GeneralSettingsSection>());
        services.AddSingleton<LibrariesSettingsSection>();
        services.AddSingleton<SettingsSection>(sp => sp.GetRequiredService<LibrariesSettingsSection>());
        services.AddSingleton<AgentsSettingsSection>();
        services.AddSingleton<SettingsSection>(sp => sp.GetRequiredService<AgentsSettingsSection>());
        services.AddSingleton<GitHubSettingsSection>();
        services.AddSingleton<SettingsSection>(sp => sp.GetRequiredService<GitHubSettingsSection>());
        services.AddSingleton<StorageSettingsSection>();
        services.AddSingleton<SettingsSection>(sp => sp.GetRequiredService<StorageSettingsSection>());
        services.AddSingleton<AboutSettingsSection>();
        services.AddSingleton<SettingsSection>(sp => sp.GetRequiredService<AboutSettingsSection>());
    }
}
