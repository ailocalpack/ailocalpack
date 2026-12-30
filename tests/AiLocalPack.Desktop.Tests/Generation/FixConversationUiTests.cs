using AiLocalPack.Agents;
using AiLocalPack.Core.Activity;
using AiLocalPack.Core.Generation;
using AiLocalPack.Desktop.Generation;
using AiLocalPack.Desktop.Localization;
using AiLocalPack.Desktop.Navigation;
using AiLocalPack.Desktop.Tests.Install;
using AiLocalPack.Desktop.ViewModels;
using AiLocalPack.Desktop.ViewModels.GamePage;
using AiLocalPack.Pipeline;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;

namespace AiLocalPack.Desktop.Tests.Generation;

/// <summary>Fix with AI as one conversation: the running turn's feed, the agent's questions, what is written while it works.</summary>
public sealed partial class FixWithAiTests
{
    private static async Task<(InstallBed Bed, FixViewModel Fix)> WorkingAsync(params FixActivity[] activity)
    {
        var (bed, page, _) = await PlayedAsync();
        Fixes(bed).Hold = true;
        Fixes(bed).Activity = activity;
        var fix = page.Generation.Fix!;
        _ = fix.SendCommand.ExecuteAsync(null);
        await Until(() => fix.IsRunning && Fixes(bed).Requests.Count == 1);
        return (bed, fix);
    }

    [Fact]
    public async Task The_running_turn_shows_the_agents_words_and_steps_in_order()
    {
        // Act
        var (bed, fix) = await WorkingAsync(new FixActivity(FixActivityKind.Message, "Let me look."), new FixActivity(FixActivityKind.Step, "game_act", "enter"));
        using var _bed = bed;

        // Assert
        FixFeedEntry[] Feed() => fix.Items.ToArray().OfType<FixAgentItem>().SingleOrDefault(a => a.IsWorking)?.Feed?.Entries.ToArray() ?? [];
        await Until(() => Feed().Length == 2);
        (((FixFeedMessage)Feed()[0]).Text, ((FixFeedStep)Feed()[1]).Text, ((FixFeedStep)Feed()[1]).Detail, ((FixFeedStep)Feed()[1]).IsRunning)
            .Should().Be(("Let me look.", "Played the game", "enter", true));
        Fixes(bed).Release();
    }

    [Fact]
    public async Task The_agents_question_shows_over_the_composer_and_takes_the_answer()
    {
        // Arrange
        var (bed, fix) = await WorkingAsync();
        using var _bed = bed;
        var desk = bed.Services.GetRequiredService<AgentPermissionDesk>();
        var job = Fixes(bed).Entries[0].Job.Id;
        var asked = desk.AskAsync(InstallBed.Alpha, job, new AgentPermissionAsk(AgentPermissionKind.Screen, "a dialog"), TestContext.Current.CancellationToken);
        await Until(() => fix.HasPermission);
        var card = fix.Permission!;

        // Act
        card.ConversationCommand.Execute(null);

        // Assert
        (card.Detail, card.CanRemember, await asked, fix.HasPermission).Should().Be(("a dialog", true, AgentPermissionAnswer.Conversation, false));
        Fixes(bed).Release();
    }

    [Fact]
    public async Task Words_sent_while_the_agent_asks_are_the_answer_and_no_new_request()
    {
        // Arrange
        var (bed, fix) = await WorkingAsync();
        using var _bed = bed;
        var job = Fixes(bed).Entries[0].Job.Id;
        var asked = bed.Services.GetRequiredService<AgentPermissionDesk>()
            .QuestionAsync(InstallBed.Alpha, job, new AgentQuestion("Which key skips cutscenes?", ["Escape"]), TestContext.Current.CancellationToken);
        await Until(() => fix.HasQuestion);
        fix.Text = "Backspace";

        // Act
        await fix.SendCommand.ExecuteAsync(null);

        // Assert
        (await asked, fix.HasQuestion, fix.HasPermission, fix.Text, Fixes(bed).Requests.Count).Should().Be(("Backspace", false, false, string.Empty, 1));
        Fixes(bed).Release();
    }

    [Fact]
    public async Task The_agents_question_is_drawn_with_its_choices()
    {
        // Arrange
        var (bed, fix) = await WorkingAsync();
        using var _bed = bed;
        var job = Fixes(bed).Entries[0].Job.Id;
        var asked = bed.Services.GetRequiredService<AgentPermissionDesk>()
            .QuestionAsync(InstallBed.Alpha, job, new AgentQuestion("Which key skips cutscenes?", ["Escape", "Backspace"]), TestContext.Current.CancellationToken);
        await Until(() => fix.HasQuestion);
        (string? Text, int Choices) drawn = default;

        // Act
        await HeadlessUi.RunAsync(() =>
        {
            var (window, _) = GenerationResultViewTests.Open(bed, GamePageTab.Generation);
            T Named<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().First(c => c.Name == name && c.IsEffectivelyVisible);
            drawn = (Named<SelectableTextBlock>("FixQuestionText").Text, Named<ItemsControl>("FixQuestionChoices").ItemCount);
            window.Close();
        });

        // Assert
        drawn.Should().Be(("Which key skips cutscenes?", 2));
        fix.Question!.Choices[1].PickCommand.Execute(null);
        (await asked).Should().Be("Backspace");
        Fixes(bed).Release();
    }

    [Fact]
    public async Task The_agents_question_is_a_decision_until_it_is_answered()
    {
        // Arrange
        var (bed, _) = await WorkingAsync();
        using var _bed = bed;
        var desk = bed.Services.GetRequiredService<AgentPermissionDesk>();
        var activity = bed.Services.GetRequiredService<ActivityStore>();
        bool Waits() => activity.Decisions.Any(e => e.Kind == ActivityEventKind.AgentAsks);
        var job = Fixes(bed).Entries[0].Job.Id;
        var asked = desk.AskAsync(InstallBed.Alpha, job, new AgentPermissionAsk(AgentPermissionKind.Game, string.Empty), TestContext.Current.CancellationToken);
        var before = Waits();

        // Act
        desk.Answer(desk.Of(InstallBed.Alpha, job)!.Id, AgentPermissionAnswer.Deny);

        // Assert
        (before, await asked, Waits()).Should().Be((true, AgentPermissionAnswer.Deny, false));
        Fixes(bed).Release();
    }

    [Fact]
    public async Task A_message_written_while_the_agent_works_is_sent_when_it_ends()
    {
        // Arrange
        var (bed, fix) = await WorkingAsync();
        using var _bed = bed;
        fix.Text = "And the menu too.";
        await fix.SendCommand.ExecuteAsync(null);
        await Until(() => fix.Items.ToArray().OfType<FixPlayerItem>().Any(p => p.IsQueued && p.Text == "And the menu too."));
        Fixes(bed).Hold = false;

        // Act
        Fixes(bed).Release();

        // Assert
        await Until(() => Fixes(bed).Requests.Count == 2 && !fix.IsRunning);
        Fixes(bed).Requests[1].Text.Should().Be("And the menu too.");
    }

    [Fact]
    public async Task A_message_written_before_a_stop_goes_back_to_the_composer()
    {
        // Arrange
        var (bed, fix) = await WorkingAsync();
        using var _bed = bed;
        fix.Text = "And the menu too.";
        await fix.SendCommand.ExecuteAsync(null);

        // Act
        fix.StopCommand.Execute(null);

        // Assert
        await Until(() => !fix.IsRunning && fix.Text == "And the menu too.");
        Fixes(bed).Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task The_running_turn_its_question_and_the_message_waiting_are_drawn()
    {
        // Arrange
        var (bed, fix) = await WorkingAsync(
            new FixActivity(FixActivityKind.Message, "I'll open the menu and look at the item names."),
            new FixActivity(FixActivityKind.Permission, nameof(AgentPermissionKind.Game)),
            new FixActivity(FixActivityKind.Step, "game_start"),
            new FixActivity(FixActivityKind.Step, "game_act", "enter, down, enter"));
        using var _bed = bed;
        fix.Text = "And the menu too.";
        await fix.SendCommand.ExecuteAsync(null);
        var job = Fixes(bed).Entries[0].Job.Id;
        _ = bed.Services.GetRequiredService<AgentPermissionDesk>().AskAsync(InstallBed.Alpha, job, new AgentPermissionAsk(AgentPermissionKind.Screen, "a dialog covers the game"), TestContext.Current.CancellationToken);
        await Until(() => fix.HasPermission);
        (bool Card, int Entries, bool Unqueue) drawn = default;

        // Act
        await HeadlessUi.RunAsync(() =>
        {
            var (window, _) = GenerationResultViewTests.Open(bed, GamePageTab.Generation);
            T Named<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>().First(c => c.Name == name && c.IsEffectivelyVisible);
            drawn = (Named<Border>("FixPermission").IsEffectivelyVisible, Named<ItemsControl>("FixFeed").ItemCount, Named<Button>("FixUnqueue").IsEffectivelyEnabled);
            window.Close();
        });

        // Assert
        drawn.Should().Be((true, 4, true));
        Fixes(bed).Release();
    }

    /// <summary>Presses Enter at the end of "Fix the menu." in the drawn composer; the text left in it.</summary>
    private static async Task<string> PressEnterAsync(InstallBed bed, RawInputModifiers modifiers)
    {
        var left = string.Empty;
        await HeadlessUi.RunAsync(() =>
        {
            var (window, _) = GenerationResultViewTests.Open(bed, GamePageTab.Generation);
            var box = window.GetVisualDescendants().OfType<TextBox>().First(c => c.Name == "FixRequest" && c.IsEffectivelyVisible);
            box.Focus();
            window.KeyTextInput("Fix the menu.");
            window.KeyPress(Key.Enter, modifiers, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            left = box.Text ?? string.Empty;
            window.Close();
        });
        return left.ReplaceLineEndings("\n");
    }

    [Fact]
    public async Task Enter_sends_the_request()
    {
        // Arrange: the agent works, so the request waits in the thread and nothing changes the open window from another thread.
        var (bed, fix) = await WorkingAsync();
        using var _bed = bed;

        // Act
        var left = await PressEnterAsync(bed, RawInputModifiers.None);

        // Assert
        await Until(() => fix.Items.ToArray().OfType<FixPlayerItem>().Any(p => p.IsQueued && p.Text == "Fix the menu."));
        left.Should().BeEmpty();
        Fixes(bed).Release();
    }

    [Fact]
    public async Task Shift_enter_starts_a_new_line()
    {
        // Arrange
        var (bed, _, _) = await PlayedAsync();
        using var _bed = bed;

        // Act
        var left = await PressEnterAsync(bed, RawInputModifiers.Shift);

        // Assert
        (left, Fixes(bed).Requests.Count).Should().Be(("Fix the menu.\n", 0));
    }

    [Fact]
    public async Task Send_stays_available_while_its_own_request_runs()
    {
        // Arrange
        var (bed, fix) = await WorkingAsync();
        using var _bed = bed;

        // Act
        fix.Text = "And the menu too.";

        // Assert
        fix.SendCommand.CanExecute(null).Should().BeTrue();
        Fixes(bed).Release();
    }

    [Fact]
    public async Task What_is_left_of_the_agents_limits_shows_under_the_composer()
    {
        // Arrange
        var (bed, page, clock) = await PlayedAsync();
        using var _bed = bed;
        var fix = page.Generation.Fix!;
        var limits = bed.Services.GetRequiredService<AgentLimits>();
        var agent = bed.Services.GetRequiredService<GenerationService>().ResultOf(InstallBed.Alpha)!.Job.Agent;

        // Act
        limits.Report(agent, new AgentLimitStatus(0.13, "seven_day", clock.GetUtcNow().AddDays(3)));
        limits.Report(agent, new AgentLimitStatus(0.92, "five_hour", clock.GetUtcNow().AddHours(2)));

        // Assert
        fix.Limits.Select(l => (l.Text, l.Left, l.IsLow)).Should().Equal(("5 h: 8% left", 8, true), ("7 days: 87% left", 87, false));
        fix.Limits[0].Tip.Should().StartWith("Resets at ~");
    }

    [Fact]
    public async Task The_limits_are_drawn_under_the_composer()
    {
        // Arrange
        var (bed, _, clock) = await PlayedAsync();
        using var _bed = bed;
        var agent = bed.Services.GetRequiredService<GenerationService>().ResultOf(InstallBed.Alpha)!.Job.Agent;
        bed.Services.GetRequiredService<AgentLimits>().Report(agent, new AgentLimitStatus(0.42, "five_hour", clock.GetUtcNow().AddHours(2)));
        (int Count, double Bar) drawn = default;

        // Act
        await HeadlessUi.RunAsync(() =>
        {
            var (window, _) = GenerationResultViewTests.Open(bed, GamePageTab.Generation);
            var list = window.GetVisualDescendants().OfType<ItemsControl>().First(c => c.Name == "FixLimits" && c.IsEffectivelyVisible);
            drawn = (list.ItemCount, list.GetVisualDescendants().OfType<ProgressBar>().Single().Value);
            window.Close();
        });

        // Assert
        drawn.Should().Be((1, 58));
    }

    [Fact]
    public void A_finished_turns_feed_is_read_when_it_is_opened()
    {
        // Arrange
        var reads = 0;
        var feed = new FixFeed(Localizer.Current, s => s, "/pictures", (_, _) => { }).Folded(() =>
        {
            reads++;
            return [new FixActivity(FixActivityKind.Step, "search")];
        });
        var before = reads;

        // Act
        feed.IsOpen = true;

        // Assert
        (before, reads, feed.Entries.Count).Should().Be((0, 1, 1));
    }
}
