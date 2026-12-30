using System.Globalization;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Library;
using AiLocalPack.Desktop.Dialogs;
using AiLocalPack.Desktop.Generation;
using AiLocalPack.Desktop.Localization;
using AiLocalPack.Desktop.Navigation;
using AiLocalPack.Desktop.Tests.Install;
using AiLocalPack.Desktop.ViewModels;
using AiLocalPack.Desktop.ViewModels.GamePage;
using AiLocalPack.Desktop.Views;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;

namespace AiLocalPack.Desktop.Tests.Generation;

/// <summary>The conversations of a game, listed left of the Create with AI thread: kept on disk, told apart by day, opened and deleted.</summary>
public sealed class GenerationConversationsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private static Task<InstallBed> BedAsync() =>
        InstallBed.CreateAsync(configure: services => services.AddSingleton<TimeProvider>(new FakeClock(Now)));

    private static GamePageViewModel Page(InstallBed bed, GamePageTab tab = GamePageTab.Generation) =>
        bed.Services.GetRequiredService<IPageFactory>().Create<GamePageViewModel>(bed.Game, tab);

    /// <summary>A finished conversation with its local pack, last touched at <paramref name="at"/>.</summary>
    private static GenerationConversation Finished(InstallBed bed, string pack, DateTimeOffset at, string language = "ru")
    {
        var job = bed.LocalPack(pack, language).Report.Job;
        return Rewrite(bed, job, j => j with { Created = at, Updated = at });
    }

    private static GenerationConversation Rewrite(InstallBed bed, string job, Func<GenerationJob, GenerationJob> change)
    {
        var service = bed.Services.GetRequiredService<GenerationService>();
        var found = service.Conversations(InstallBed.Alpha).Single(c => c.Id == job);
        GenerationJobStore.Write(found.Folder, change(found.Job));
        service.Recover();
        return service.Conversations(InstallBed.Alpha).Single(c => c.Id == job);
    }

    /// <summary>The game's open job, paused at the translation.</summary>
    private static GenerationConversation Paused(InstallBed bed)
    {
        var (entry, jobLock) = bed.Services.GetRequiredService<GenerationJobStore>().Create(bed.Game, "ru", "claude", GenerationOptions.Default);
        jobLock.Dispose();
        return Rewrite(bed, entry, j => j with { Stage = GenerationStage.Translate, Status = GenerationJobStatus.Paused, PauseReason = GenerationPauseReason.Player });
    }

    private static GenerationConversation Rewrite(InstallBed bed, GenerationJobEntry entry, Func<GenerationJob, GenerationJob> change)
    {
        GenerationJobStore.Write(entry.Folder, change(entry.Job));
        var service = bed.Services.GetRequiredService<GenerationService>();
        service.Recover();
        return service.Conversations(InstallBed.Alpha).Single(c => c.Id == entry.Job.Id);
    }

    /// <summary>The culture's short time as ICU writes it (a narrow no-break space before "AM" on newer ICU).</summary>
    private static string Time(int hour) => new DateTime(2026, 11, 20, hour, 0, 0).ToString("t", CultureInfo.GetCultureInfo("en"));

    private static List<ConversationRowViewModel> Rows(GenerationTabViewModel tab) => [.. tab.Conversations.OfType<ConversationRowViewModel>()];

    [Fact]
    public async Task The_list_is_hidden_without_conversations()
    {
        // Arrange
        using var bed = await BedAsync();

        // Act
        var tab = Page(bed).Generation;

        // Assert
        (tab.ShowConversations, tab.ShowForm).Should().Be((false, true));
    }

    [Fact]
    public async Task Conversations_are_listed_by_day_the_most_recent_first()
    {
        // Arrange
        using var bed = await BedAsync();
        Finished(bed, "old", Now.AddDays(-9));
        Finished(bed, "week", Now.AddDays(-3).AddHours(8));
        Finished(bed, "today", Now.AddHours(-2));

        // Act
        var items = Page(bed).Generation.Conversations;

        // Assert
        items.Select(i => i is ConversationDayViewModel day ? day.Title : ((ConversationRowViewModel)i).Time)
            .Should().Equal("Today", Time(10), "Previous 7 days", "Nov 17", "Earlier", "Nov 11");
    }

    [Fact]
    public async Task A_row_shows_the_last_request_and_the_draft()
    {
        // Arrange
        using var bed = await BedAsync();
        var conversation = Finished(bed, "one", Now.AddHours(-3));
        new FixFiles(conversation.Folder).Write(new FixState([FixTurn.FromPlayer(1, Now.AddHours(-1), "Use «вы».", [])], [], 1));
        bed.Services.GetRequiredService<GenerationService>().Recover();

        // Act
        var row = Rows(Page(bed).Generation).Single();

        // Assert
        (row.Title, row.Time, row.Status, row.Detail, row.IsSelected).Should().Be(("Русский", Time(11), "Draft 1 · not tried yet", "Use «вы».", true));
    }

    [Fact]
    public async Task Picking_a_row_opens_its_conversation()
    {
        // Arrange
        using var bed = await BedAsync();
        var older = Finished(bed, "older", Now.AddDays(-1));
        Finished(bed, "newer", Now);
        var tab = Page(bed).Generation;

        // Act
        Rows(tab).Single(r => r.Id == older.Id).SelectCommand.Execute(null);

        // Assert
        (tab.Result!.Pack.Manifest.Id, tab.Fix is not null, Rows(tab).Single(r => r.IsSelected).Id).Should().Be(("older", true, older.Id));
    }

    [Fact]
    public async Task A_request_typed_in_one_conversation_waits_there_while_another_is_open()
    {
        // Arrange
        using var bed = await BedAsync();
        var older = Finished(bed, "older", Now.AddDays(-1));
        var newer = Finished(bed, "newer", Now);
        var tab = Page(bed).Generation;
        tab.Fix!.Text = "The font is too small";

        // Act
        tab.Show(older.Id);
        var other = tab.Fix!.Text;
        tab.Show(newer.Id);

        // Assert
        (other, tab.Fix!.Text).Should().Be((string.Empty, "The font is too small"));
    }

    [Fact]
    public async Task A_fix_is_sent_to_the_open_conversation()
    {
        // Arrange
        using var bed = await BedAsync();
        var older = Finished(bed, "older", Now.AddDays(-1));
        Finished(bed, "newer", Now);
        var tab = Page(bed).Generation;
        tab.Show(older.Id);

        // Act
        tab.Fix!.Text = "Use «вы».";
        await tab.Fix.SendCommand.ExecuteAsync(null);

        // Assert
        bed.Services.GetRequiredService<FakeFixRunners>().Entries.Select(e => e.Job.Id).Should().Equal(older.Id);
    }

    [Fact]
    public async Task Deleting_asks_first()
    {
        // Arrange
        using var bed = await BedAsync();
        var conversation = Finished(bed, "one", Now);
        var tab = Page(bed).Generation;

        // Act
        await Rows(tab).Single().DeleteCommand.ExecuteAsync(null);

        // Assert
        (bed.Services.GetRequiredService<IDialogService>().Current is ConfirmDialogViewModel, Directory.Exists(conversation.Folder)).Should().Be((true, true));
    }

    [Fact]
    public async Task Deleting_the_open_conversation_frees_its_files_keeps_the_pack_and_shows_the_form()
    {
        // Arrange
        using var bed = await BedAsync();
        Finished(bed, "older", Now.AddDays(-1));
        var newer = Finished(bed, "newer", Now);
        var tab = Page(bed).Generation;

        // Act
        await tab.DeleteConversationAsync(newer.Id);

        // Assert
        (Directory.Exists(newer.Folder), Directory.Exists(newer.Pack!.Folder), tab.ShowForm, Rows(tab).Count).Should().Be((false, true, true, 1));
    }

    [Fact]
    public async Task Deleting_another_conversation_keeps_the_open_one()
    {
        // Arrange
        using var bed = await BedAsync();
        var older = Finished(bed, "older", Now.AddDays(-1));
        Finished(bed, "newer", Now);
        var tab = Page(bed).Generation;

        // Act
        await tab.DeleteConversationAsync(older.Id);

        // Assert
        (Directory.Exists(older.Folder), tab.Result?.Pack.Manifest.Id).Should().Be((false, "newer"));
    }

    [Fact]
    public async Task Deleting_the_last_conversation_hides_the_list()
    {
        // Arrange
        using var bed = await BedAsync();
        var only = Finished(bed, "one", Now);
        var tab = Page(bed).Generation;

        // Act
        await tab.DeleteConversationAsync(only.Id);

        // Assert
        (tab.ShowConversations, tab.ShowForm).Should().Be((false, true));
    }

    [Fact]
    public async Task Deleting_an_unfinished_conversation_cancels_its_job()
    {
        // Arrange
        using var bed = await BedAsync();
        var open = Paused(bed);
        var tab = Page(bed).Generation;

        // Act
        await tab.DeleteConversationAsync(open.Id);

        // Assert
        (Directory.Exists(open.Folder), bed.Services.GetRequiredService<GenerationService>().FindOpen(InstallBed.Alpha), tab.ShowConversations).Should().Be((false, null, false));
    }

    [Fact]
    public async Task A_new_translation_waits_until_the_open_one_is_finished()
    {
        // Arrange
        using var bed = await BedAsync();
        Paused(bed);
        var tab = Page(bed).Generation;

        // Act
        tab.ShowNew();

        // Assert
        (tab.ShowForm, tab.StartBlock).Should().Be((true, GenerationStartBlock.JobOpen));
    }

    [Fact]
    public async Task The_header_opens_the_unfinished_conversation_from_another_one()
    {
        // Arrange
        using var bed = await BedAsync();
        var finished = Finished(bed, "one", Now);
        var open = Paused(bed);
        var page = Page(bed);
        page.Generation.Show(finished.Id);

        // Act
        page.OpenGenerationCommand.Execute(null);

        // Assert
        page.Generation.Job?.Id.Should().Be(open.Id);
    }

    [Fact]
    public async Task A_conversation_whose_translation_is_gone_can_only_be_read()
    {
        // Arrange: another job's revision took the pack over.
        using var bed = await BedAsync();
        var conversation = Finished(bed, "one", Now);
        new FixFiles(conversation.Folder).Write(new FixState([FixTurn.FromPlayer(1, Now, "Use «вы».", [])], [], 1));
        bed.Services.GetRequiredService<Core.Packs.LocalPackStore>().Delete(InstallBed.Alpha, "ru", "one");
        bed.Services.GetRequiredService<GenerationService>().Recover();
        var tab = Page(bed).Generation;

        // Act
        tab.Show(conversation.Id);

        // Assert
        (tab.IsArchived, tab.ShowFix, tab.Fix!.CanSend, tab.ShowComposer, tab.Story.Count > 0).Should().Be((true, true, false, false, true));
    }

    [Fact]
    public async Task Installing_an_older_translation_makes_it_the_games_result()
    {
        // Arrange
        using var bed = await BedAsync();
        var older = Finished(bed, "older", Now.AddDays(-2));
        Finished(bed, "newer", Now.AddDays(-1));

        // Act
        await bed.Services.GetRequiredService<Desktop.Install.PackInstallService>().InstallLocalAsync(bed.Game, older.Pack!, TestContext.Current.CancellationToken);

        // Assert
        bed.Services.GetRequiredService<GenerationService>().ResultOf(InstallBed.Alpha)!.Job.Id.Should().Be(older.Id);
    }

    [Fact]
    public Task The_list_stands_left_of_the_thread_and_the_composer() => HeadlessUi.RunAsync(async () =>
    {
        // Arrange
        using var bed = await BedAsync();
        Finished(bed, "older", Now.AddDays(-1));
        Finished(bed, "newer", Now);
        var window = new MainWindow { DataContext = bed.Services.GetRequiredService<MainWindowViewModel>(), Width = 1280, Height = 800 };
        window.Show();

        // Act
        bed.Services.GetRequiredService<INavigationService>().NavigateTo(Page(bed));
        Dispatcher.UIThread.RunJobs();

        // Assert
        T Find<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);
        double Left(Visual control) => control.TranslatePoint(default, window)!.Value.X;
        var dock = Find<Border>("ConversationsDock");
        var right = Left(dock) + dock.Bounds.Width;
        (dock.IsEffectivelyVisible, Find<ItemsControl>("ConversationList").ItemCount, Left(Find<Border>("ResultCard")) >= right, Left(Find<Border>("ComposerDock")) >= right)
            .Should().Be((true, 4, true, true));
        window.Close();
    });
}
