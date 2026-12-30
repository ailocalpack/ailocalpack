using AiLocalPack.Core.Activity;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Launch;
using AiLocalPack.Core.Library;
using AiLocalPack.Core.Packs;
using AiLocalPack.Core.Storage;
using AiLocalPack.Desktop.Activity;
using AiLocalPack.Desktop.Dialogs;
using AiLocalPack.Desktop.Generation;
using AiLocalPack.Desktop.Library;
using AiLocalPack.Desktop.Localization;
using AiLocalPack.Desktop.Navigation;
using AiLocalPack.Desktop.Tests.Install;
using AiLocalPack.Desktop.ViewModels;
using AiLocalPack.Desktop.ViewModels.GamePage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiLocalPack.Desktop.Tests.Generation;

/// <summary>
/// Fix with AI (task 75, design §6e) over a real RPG Maker game: a session with the installed draft counts as
/// played however short it was, and the conversation under the result sends requests
/// and shows the agent's steps, answers, new drafts and plans.
/// </summary>
public sealed partial class FixWithAiTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 20, 0, 0, TimeSpan.Zero);

    private static Task<InstallBed> BedAsync(FakeClock clock) => InstallBed.CreateAsync(configure: services =>
    {
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(sp => new GameSessions(
            sp.GetRequiredService<GameLibrary>().Catalog,
            sp.GetRequiredService<IProcessList>(),
            sp.GetRequiredService<IProcessStarter>(),
            sp.GetRequiredService<OsEnvironment>(),
            clock,
            NullLogger<GameSessions>.Instance) { PollInterval = TimeSpan.FromMilliseconds(10) });
    });

    private static GamePageViewModel Page(InstallBed bed) =>
        bed.Services.GetRequiredService<IPageFactory>().Create<GamePageViewModel>(bed.Game, GamePageTab.Generation);

    private const string Request = "The game crashes right after the first loading screen.";

    private static Task Until(Func<bool> condition) => Wait.UntilAsync(condition);

    private static FakeFixRunners Fixes(InstallBed bed) => bed.Services.GetRequiredService<FakeFixRunners>();

    /// <summary>Install &amp; play, then the player closes the game after a few seconds.</summary>
    private static async Task PlayAsync(InstallBed bed, GenerationTabViewModel tab, FakeClock clock)
    {
        var processes = bed.Services.GetRequiredService<FakeProcesses>();
        await tab.Result!.PlayCommand.ExecuteAsync(null);
        await Until(() => processes.OpenedUrls.Count > 0);
        processes.Run(Path.Combine(PathNames.RealPath(bed.GameDir), "Game.exe"));
        var sessions = bed.Services.GetRequiredService<GameSessions>();
        await Until(() => sessions.Find(InstallBed.Alpha)?.Phase == GameSessionPhase.Running);
        processes.ExitAll();
        clock.Advance(TimeSpan.FromSeconds(11));
        await Until(() => sessions.Find(InstallBed.Alpha) is null);
    }

    private static async Task<(InstallBed Bed, GamePageViewModel Page, FakeClock Clock)> PlayedAsync()
    {
        var clock = new FakeClock(Now);
        var bed = await BedAsync(clock);
        bed.LocalPack();
        var page = Page(bed);
        await PlayAsync(bed, page.Generation, clock);
        await Until(() => page.Generation.Fix?.Items.ToArray().OfType<FixSystemItem>().Any(i => i.Text == "You played Draft 1") == true);
        page.Generation.Fix!.Text = Request;
        return (bed, page, clock);
    }

    [Fact]
    public async Task A_short_session_counts_as_played_and_asks_nothing()
    {
        // Act
        var (bed, page, _) = await PlayedAsync();
        using var _bed = bed;

        // Assert
        var report = bed.Services.GetRequiredService<LocalPackStore>().Find(InstallBed.Alpha, "ru", "claude-code")!.Report;
        await Until(() => page.Action.Kind == GamePrimaryActionKind.Play);
        (report.IsTried, page.Generation.Fix!.Attachments.Count, bed.Services.GetRequiredService<ActivityStore>().Decisions.Count).Should().Be((true, 0, 0));
    }

    [Fact]
    public async Task Sending_a_request_shows_it_and_the_agents_answer()
    {
        // Arrange
        var (bed, page, _) = await PlayedAsync();
        using var _bed = bed;
        var fix = page.Generation.Fix!;

        // Act
        await fix.SendCommand.ExecuteAsync(null);

        // Assert
        await Until(() => fix.Items.ToArray().OfType<FixAgentItem>().Any(a => a.Text == "Done."));
        (fix.Items.ToArray().OfType<FixPlayerItem>().Single().Text, fix.Text, Fixes(bed).Requests.Single().Attachments.Count)
            .Should().Be((Request, string.Empty, 1));
    }

    [Fact]
    public async Task While_the_agent_works_the_thread_shows_its_steps_and_stop()
    {
        // Arrange
        var (bed, page, _) = await PlayedAsync();
        using var _bed = bed;
        Fixes(bed).Hold = true;
        var fix = page.Generation.Fix!;

        // Act
        _ = fix.SendCommand.ExecuteAsync(null);

        // Assert
        await Until(() => fix.IsRunning && fix.Items.ToArray().OfType<FixAgentItem>().Any(a => a.IsWorking && a.Feed!.Entries.ToArray().OfType<FixFeedStep>().Any(s => s.Text == "Looked through the strings")));
        (fix.StopCommand.CanExecute(null), fix.ShowSend).Should().Be((true, false));
        fix.StopCommand.Execute(null);
        await Until(() => !fix.IsRunning);
    }

    [Fact]
    public async Task A_new_draft_shows_its_change_card_with_install_and_play()
    {
        // Arrange
        var (bed, page, clock) = await PlayedAsync();
        using var _bed = bed;
        var store = bed.Services.GetRequiredService<LocalPackStore>();
        Fixes(bed).Answer = (id, _) =>
        {
            store.UpdateReport(InstallBed.Alpha, "ru", "claude-code", r => r with { Draft = 2, Created = clock.GetUtcNow().AddMinutes(1) });
            return new FixTurn(id, FixTurnKind.Agent, clock.GetUtcNow(), "Fixed the separators.", [], ["put_translations", "app:build"], [], FixTurnOutcome.Changed,
                Change: new FixChange(2, 3, 0, false, TestRunOutcome.Passed, [new FixStringChange("a", "Fire | Ice", "Огонь | Лёд", "Огонь и лёд")]));
        };
        var fix = page.Generation.Fix!;

        // Act
        await fix.SendCommand.ExecuteAsync(null);

        // Assert
        await Until(() => fix.Items.ToArray().OfType<FixAgentItem>().Any(a => a.Change is not null));
        var card = fix.Items.ToArray().OfType<FixAgentItem>().Single(a => a.Change is not null).Change!;
        (card.Title, card.InstallText, card.CanInstall, card.Samples.Single().After).Should().Be(("Draft 2 is ready", "Install & play Draft 2", true, "Огонь и лёд"));
    }

    [Fact]
    public async Task A_plan_waits_with_apply_and_change_the_request()
    {
        // Arrange
        var (bed, page, clock) = await PlayedAsync();
        using var _bed = bed;
        Fixes(bed).Answer = (id, _) => new FixTurn(id, FixTurnKind.Agent, clock.GetUtcNow(), "That touches 60 strings.", [], [], [], FixTurnOutcome.Planned,
            Plan: new FixPlan(60, 2, false, []));
        var fix = page.Generation.Fix!;
        await fix.SendCommand.ExecuteAsync(null);
        await Until(() => fix.Items.ToArray().OfType<FixAgentItem>().Any(a => a.Plan is not null));
        var plan = fix.Items.ToArray().OfType<FixAgentItem>().Single(a => a.Plan is not null).Plan!;

        // Act
        plan.ApplyCommand.Execute(null);

        // Assert
        await Until(() => Fixes(bed).Applied.Count == 1);
        (plan.IsWaiting, plan.Lines[0], plan.Lines[1]).Should().Be((true, "Translations to change: 60", "Glossary entries to change: 2"));
    }

    [Fact]
    public async Task The_result_card_folds_once_the_game_was_played()
    {
        // Act
        var (bed, page, _) = await PlayedAsync();
        using var _bed = bed;

        // Assert
        await Until(() => page.Generation.IsResultFolded && page.Generation.Result?.ShowDetails == false);
    }

    [Fact]
    public async Task A_rebuilt_draft_of_the_installed_pack_installs_without_asking()
    {
        // Arrange
        var (bed, page, clock) = await PlayedAsync();
        using var _bed = bed;
        var store = bed.Services.GetRequiredService<LocalPackStore>();
        var draft = store.UpdateReport(InstallBed.Alpha, "ru", "claude-code", r => r with { Draft = 2, Created = clock.GetUtcNow().AddMinutes(1) })!;
        clock.Advance(TimeSpan.FromMinutes(2));

        // Act
        await bed.Services.GetRequiredService<Desktop.Install.InstallFlow>().InstallLocalAsync(bed.Game, draft, play: false);

        // Assert
        await Until(() => bed.Services.GetRequiredService<LocalPacks>().IsInstalled(store.Find(InstallBed.Alpha, "ru", "claude-code")!));
        bed.Services.GetRequiredService<IDialogService>().Current.Should().BeNull();
    }

    [Fact]
    public async Task An_uninstall_rebuilds_the_conversation_when_it_starts_and_ends_not_at_every_file()
    {
        // Arrange
        using var bed = await BedAsync(new FakeClock(Now));
        var service = bed.Services.GetRequiredService<Desktop.Install.PackInstallService>();
        await service.InstallLocalAsync(bed.Game, bed.LocalPack(), TestContext.Current.CancellationToken);
        var fix = Page(bed).Generation.Fix!;
        var reports = 0;
        service.Changed += (_, _) => Interlocked.Increment(ref reports);
        var rebuilds = 0;
        fix.Items.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                Interlocked.Increment(ref rebuilds);
            }
        };

        // Act
        await service.UninstallAsync(bed.Game, TestContext.Current.CancellationToken);

        // Assert
        (reports > 3, rebuilds).Should().Be((true, 3), "the start, the record removed and the end; not the files restored");
    }

    [Fact]
    public async Task A_request_the_agent_cant_take_stays_in_the_composer_with_the_reason()
    {
        // Arrange
        var (bed, page, _) = await PlayedAsync();
        using var _bed = bed;
        Fixes(bed).Refuse = new InvalidOperationException("The agent \"fake\" is unknown to this version.");
        var fix = page.Generation.Fix!;

        // Act
        await fix.SendCommand.ExecuteAsync(null);

        // Assert
        await Until(() => fix.HasProblem);
        (fix.Text, fix.ProblemText)
            .Should().Be((Request, "The agent can't be started: The agent \"fake\" is unknown to this version."));
    }
}
