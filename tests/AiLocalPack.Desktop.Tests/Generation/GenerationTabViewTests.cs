using AiLocalPack.Core.Games;
using AiLocalPack.Core.Settings;
using AiLocalPack.Desktop.Library;
using AiLocalPack.Desktop.Navigation;
using AiLocalPack.Desktop.Tests.Settings;
using AiLocalPack.Desktop.ViewModels;
using AiLocalPack.Desktop.ViewModels.GamePage;
using AiLocalPack.Desktop.Views;
using AiLocalPack.Toolkit.Generation;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;

namespace AiLocalPack.Desktop.Tests.Generation;

/// <summary>The Generation tab's start form rendered headless at 1280×800 (task 52).</summary>
public sealed class GenerationTabViewTests
{
    private static ServiceProvider Build(Action<FakeAgentHost, FakeEstimates>? arrange = null)
    {
        var services = TestServices.Build(steam: s => s.AddGame(10, "Alpha"));
        services.GetRequiredService<SettingsStore>().Update(s => s with { GameLanguage = "ru" });
        services.GetRequiredService<FakeAgentHost>().Probes["claude"] = FakeAgentHost.SignedIn("claude");
        arrange?.Invoke(services.GetRequiredService<FakeAgentHost>(), services.GetRequiredService<FakeEstimates>());
        return services;
    }

    private static (MainWindow Window, GamePageViewModel Page) Open(ServiceProvider services)
    {
        var window = new MainWindow { DataContext = services.GetRequiredService<MainWindowViewModel>(), Width = 1280, Height = 800 };
        window.Show();
        var game = services.GetRequiredService<GameLibrary>().Catalog.Games.Single(g => g.Id == GameId.Steam(10));
        var page = services.GetRequiredService<IPageFactory>().Create<GamePageViewModel>(game, GamePageTab.Generation);
        services.GetRequiredService<INavigationService>().NavigateTo(page);
        Dispatcher.UIThread.RunJobs();
        return (window, page);
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    /// <summary>The control is built and shown; a card the tab never showed isn't built at all (its template is deferred).</summary>
    private static bool IsShown(Window window, string name) =>
        window.GetVisualDescendants().OfType<Control>().Any(c => c.Name == name && c.IsEffectivelyVisible);

    [Fact]
    public Task Start_form_shows_steps_tiles_agents_and_checks() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build();

        // Act
        var (window, _) = Open(services);

        // Assert
        (Find<ItemsControl>(window, "GenerationSteps").ItemCount,
            Find<TextBlock>(window, "StringsValue").Text,
            Find<ItemsControl>(window, "AgentCards").ItemCount,
            Find<ItemsControl>(window, "GenerationChecks").ItemCount,
            Find<Button>(window, "StartGeneration").IsEffectivelyEnabled)
            .Should().Be((5, "1,200", 3, 4, true)); // two agents + "Your own model"
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_title_shows_the_quality_button_and_its_model() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build();

        // Act
        var (window, _) = Open(services);

        // Assert
        (Find<TextBlock>(window, "GenQualityName").Text, Find<TextBlock>(window, "GenQualityModel").Text, Find<Border>(window, "GenWebLookup").IsEffectivelyVisible)
            .Should().Be(("Balanced", "Translates with Sonnet", false));
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Thorough_shows_six_steps_and_the_web_lookup() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build();
        var (window, page) = Open(services);

        // Act
        page.Generation.Quality = AiLocalPack.Core.Generation.GenerationQuality.Thorough;
        Dispatcher.UIThread.RunJobs();

        // Assert
        (Find<ItemsControl>(window, "GenerationSteps").ItemCount, Find<Border>(window, "GenWebLookup").IsEffectivelyVisible).Should().Be((6, true));
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_compare_dialog_renders_a_column_per_quality() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build();
        var (window, page) = Open(services);

        // Act
        page.Generation.CompareQualitiesCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        // Assert
        (Find<TextBlock>(window, "QualityCompareTitle").Text, Find<Button>(window, "QualityChoose0").IsEffectivelyVisible, Find<Button>(window, "QualityChoose1").IsEffectivelyVisible)
            .Should().Be(("Compare translation modes", true, false));
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Start_off_shows_the_reason_under_it() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build((_, estimates) => estimates.Estimate = (_, _) => new TaskCompletionSource<GenerationSizeEstimate>().Task);

        // Act
        var (window, _) = Open(services);

        // Assert
        (Find<Button>(window, "StartGeneration").IsEffectivelyEnabled, Find<TextBlock>(window, "StartBlockText").Text, Find<TextBlock>(window, "StartBlockText").IsEffectivelyVisible)
            .Should().Be((false, "Estimating the size…", true));
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Start_switches_the_tab_to_the_progress_card() => HeadlessUi.RunAsync(async () =>
    {
        // Arrange
        using var services = Build();
        var (window, page) = Open(services);

        // Act
        await page.Generation.StartCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        // Assert
        (Find<Border>(window, "StartForm").IsVisible, Find<Border>(window, "ProgressCard").IsVisible).Should().Be((false, true));
        window.Close();
    });

    [Fact]
    public Task Start_form_fits_the_steam_deck_width() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build();

        // Act
        var (window, _) = Open(services);

        // Assert
        Find<Border>(window, "StartForm").Bounds.Width.Should().BeLessThanOrEqualTo(1280 - 48);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Tap_on_an_agent_card_chooses_it() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build((agents, _) => agents.Probes["codex"] = FakeAgentHost.SignedIn("codex"));
        var (window, page) = Open(services);
        var codex = Find<ItemsControl>(window, "AgentCards").GetVisualDescendants().OfType<Border>()
            .First(b => b.Classes.Contains("genAgent") && b.DataContext is GenerationAgentCard { AgentId: "codex" });

        // Act
        codex.RaiseEvent(new Avalonia.Input.TappedEventArgs(Avalonia.Input.InputElement.TappedEvent, null!) { Source = codex });

        // Assert
        page.Generation.SelectedAgent!.AgentId.Should().Be("codex");
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Failed_job_shows_the_red_banner_and_retry_over_the_progress_card() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build();
        var game = services.GetRequiredService<GameLibrary>().Catalog.Games.Single(g => g.Id == GameId.Steam(10));
        var (entry, jobLock) = services.GetRequiredService<AiLocalPack.Core.Generation.GenerationJobStore>().Create(game, "ru", "claude", AiLocalPack.Core.Generation.GenerationOptions.Default);
        jobLock.Dispose();
        AiLocalPack.Core.Generation.GenerationJobStore.Write(entry.Folder, entry.Job with
        {
            Stage = AiLocalPack.Core.Generation.GenerationStage.Build,
            Status = AiLocalPack.Core.Generation.GenerationJobStatus.Failed,
            Failure = new AiLocalPack.Core.Generation.GenerationFailure(AiLocalPack.Core.Generation.GenerationStage.Build, AiLocalPack.Core.Generation.GenerationFailureKind.TestRun, "crashed"),
        });

        // Act
        var (window, _) = Open(services);

        // Assert
        (Find<Border>(window, "GenBanner").IsEffectivelyVisible,
            Find<TextBlock>(window, "GenBannerTitle").Text,
            Find<Button>(window, "GenBannerAction").IsEffectivelyVisible,
            Find<Button>(window, "GenPause").IsEffectivelyVisible,
            Find<Border>(window, "ProgressCard").IsEffectivelyVisible)
            .Should().Be((true, "Stage Build & test failed.", true, false, true));
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Progress_card_text_wraps_before_the_buttons() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build();
        var game = services.GetRequiredService<GameLibrary>().Catalog.Games.Single(g => g.Id == GameId.Steam(10));
        var (entry, jobLock) = services.GetRequiredService<AiLocalPack.Core.Generation.GenerationJobStore>().Create(game, "ru", "claude", AiLocalPack.Core.Generation.GenerationOptions.Default);
        jobLock.Dispose();
        AiLocalPack.Core.Generation.GenerationJobStore.Write(entry.Folder, entry.Job with
        {
            Stage = AiLocalPack.Core.Generation.GenerationStage.Build,
            Status = AiLocalPack.Core.Generation.GenerationJobStatus.Failed,
            Failure = new AiLocalPack.Core.Generation.GenerationFailure(AiLocalPack.Core.Generation.GenerationStage.Build, AiLocalPack.Core.Generation.GenerationFailureKind.TestRun, "crashed"),
        });

        // Act
        var (window, _) = Open(services);

        // Assert
        var detail = Find<TextBlock>(window, "ProgressDetail");
        var cancel = Find<Button>(window, "GenCancel");
        var detailRight = detail.TranslatePoint(new Point(detail.Bounds.Width, 0), window)!.Value.X;
        var cancelLeft = cancel.TranslatePoint(default, window)!.Value.X;
        detailRight.Should().BeLessThanOrEqualTo(cancelLeft);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Running_job_shows_pause_and_no_banner() => HeadlessUi.RunAsync(async () =>
    {
        // Arrange
        using var services = Build();
        var (window, page) = Open(services);

        // Act
        await page.Generation.StartCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        // Assert
        (Find<Border>(window, "GenBanner").IsEffectivelyVisible, Find<Button>(window, "GenPause").IsEffectivelyVisible, Find<TextBlock>(window, "ProgressTitle").Text)
            .Should().Be((false, true, "Getting ready"));
        window.Close();
    });

    [Fact]
    public Task Glossary_review_shows_its_rows_tone_and_continue() => HeadlessUi.RunAsync(async () =>
    {
        // Arrange
        using var services = Build();
        var game = services.GetRequiredService<GameLibrary>().Catalog.Games.Single(g => g.Id == GameId.Steam(10));
        var (entry, jobLock) = services.GetRequiredService<Core.Generation.GenerationJobStore>().Create(game, "ru", "claude", new Core.Generation.GenerationOptions(true));
        jobLock.Dispose();
        Core.Generation.GenerationJobStore.Write(entry.Folder, entry.Job with
        {
            Stage = Core.Generation.GenerationStage.Glossary,
            Status = Core.Generation.GenerationJobStatus.WaitingForReview,
            RunningSince = null,
        });
        new Core.Generation.GenerationFiles(entry.Folder).WriteGlossary(new Core.Generation.Glossary("ru", "на ты", [
            new Core.Generation.GlossaryEntry("Harold", "Гарольд"),
            new Core.Generation.GlossaryEntry("Potion", "Зелье"),
        ]));

        // Act
        var (window, page) = Open(services);
        for (var i = 0; i < 200 && page.Generation.Review?.IsLoaded != true; i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }

        Dispatcher.UIThread.RunJobs();

        // Assert
        (Find<Border>(window, "ReviewCard").IsEffectivelyVisible,
            IsShown(window, "ProgressCard"),
            Find<ItemsControl>(window, "ReviewRows").ItemCount,
            Find<ComboBox>(window, "ReviewTone").ItemCount,
            Find<Button>(window, "ReviewContinue").IsEffectivelyEnabled,
            Find<Button>(window, "GenBannerAction").IsVisible)
            .Should().Be((true, false, 2, 3, true, false));
        window.Close();
    });

    [Fact]
    public Task The_start_form_has_no_docked_composer() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build();

        // Act
        var (window, _) = Open(services);

        // Assert
        (Find<Border>(window, "ComposerDock").IsEffectivelyVisible, Find<TextBlock>(window, "GenFormHint").IsEffectivelyVisible).Should().Be((false, true));
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_running_job_is_the_start_of_the_conversation() => HeadlessUi.RunAsync(async () =>
    {
        // Arrange
        using var services = Build();
        var (window, page) = Open(services);

        // Act
        await page.Generation.StartCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        // Assert
        (Find<ItemsControl>(window, "GenerationSteps").IsEffectivelyVisible,
            Find<ItemsControl>(window, "GenerationStepsMini").ItemCount,
            Find<ItemsControl>(window, "GenStory").ItemCount,
            Find<Border>(window, "ComposerStub").IsEffectivelyVisible,
            Find<TextBox>(window, "ComposerStubBox").IsEnabled)
            .Should().Be((false, 5, 1, true, false));
        window.Close();
    });

    [Fact]
    public Task A_click_on_a_language_in_the_popover_picks_it_and_closes_the_popover() => HeadlessUi.RunAsync(() =>
    {
        // Arrange
        using var services = Build();
        var (window, page) = Open(services);
        var button = Find<Button>(window, "GenLanguageButton");

        // Act
        PopoverPicks.Pick(button, "Polski");

        // Assert
        (page.Generation.Language, Find<TextBlock>(window, "GenLanguageName").Text, button.Flyout!.IsOpen).Should().Be(("pl", "Polski", false));
        window.Close();
        return Task.CompletedTask;
    });
}
