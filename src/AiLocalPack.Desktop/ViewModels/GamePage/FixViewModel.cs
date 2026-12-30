using System.Collections.ObjectModel;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Packs;
using AiLocalPack.Desktop.Dialogs;
using AiLocalPack.Desktop.Generation;
using AiLocalPack.Desktop.Install;
using AiLocalPack.Desktop.Localization;
using AiLocalPack.Desktop.Resources;
using AiLocalPack.Desktop.Services;
using AiLocalPack.Pipeline;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiLocalPack.Desktop.ViewModels.GamePage;

/// <summary>A line of the thread between rules: a draft built, the player played it.</summary>
public sealed record FixSystemItem(string Text) : FixItem;

/// <summary>The player's request (right, accent tint): its screenshots as pictures, its other attachments as chips.</summary>
/// <param name="QueuedText">"Sent when Claude Code finishes" for a request written while the agent works.</param>
public sealed record FixPlayerItem(string Text, IReadOnlyList<FixAttachmentChip> Attachments, string QueuedText = "", IRelayCommand? UnqueueCommand = null) : FixItem
{
    public bool IsQueued => QueuedText.Length > 0;

    /// <summary>The screenshots whose file is still there: shown as thumbnails that open.</summary>
    public IReadOnlyList<FixAttachmentChip> Pictures { get; } = [.. Attachments.Where(a => a.HasPicture)];

    /// <summary>Everything else (a screenshot whose file is gone too).</summary>
    public IReadOnlyList<FixAttachmentChip> Chips { get; } = [.. Attachments.Where(a => !a.HasPicture)];

    public bool HasPictures => Pictures.Count > 0;

    public bool HasChips => Chips.Count > 0;
}

/// <summary>One item of the conversation thread.</summary>
public abstract record FixItem;

/// <summary>A line of the agent's ✓ list.</summary>
public sealed record FixStepRow(string Text, bool IsRunning);

/// <summary>A before / after row of a change or a plan.</summary>
public sealed record FixSampleRow(string Key, string Before, string After);

/// <summary>A tile of the change card.</summary>
public sealed record FixTile(string Title, string Value, bool IsOk, bool IsBad);

/// <summary>An answer the agent offers to its question; a click sends it.</summary>
public sealed record FixChoice(string Text, IRelayCommand Command);

/// <summary>
/// An attachment chip: kind icon (a screenshot: its thumbnail, a click opens it full size), name, small detail; ✕ while
/// it can still be removed (the composer's).
/// </summary>
public sealed class FixAttachmentChip
{
    public FixAttachmentChip(FixAttachment attachment, string name, string detail, Action<FixAttachmentChip>? remove, string removeName = "",
        Action<FixAttachmentChip>? open = null, string openName = "")
    {
        Attachment = attachment;
        Name = name;
        Detail = detail;
        CanRemove = remove is not null;
        RemoveName = removeName;
        RemoveCommand = new RelayCommand(() => remove?.Invoke(this), () => remove is not null);
        PicturePath = attachment is { Kind: FixAttachmentKind.Screenshot, Path: { Length: > 0 } path } && File.Exists(path) ? path : null;
        OpenName = openName;
        OpenCommand = new RelayCommand(() => open?.Invoke(this), () => open is not null && HasPicture);
    }

    public FixAttachment Attachment { get; }

    public string Name { get; }

    public string Detail { get; }

    public bool HasDetail => Detail.Length > 0;

    public bool IsBad => Attachment.Kind == FixAttachmentKind.Session;

    public string Icon => Attachment.Kind switch
    {
        FixAttachmentKind.Session => "IconXCircle",
        FixAttachmentKind.GameLog => "IconFile",
        FixAttachmentKind.Screenshot => "IconImage",
        FixAttachmentKind.Strings => "IconType",
        _ => "IconBox",
    };

    /// <summary>The screenshot's file in the job's attachments; <c>null</c> for another kind or when the file is gone.</summary>
    public string? PicturePath { get; }

    public bool HasPicture => PicturePath is not null;

    /// <summary>"Open menu.png", the thumbnail's tooltip and its name for screen readers.</summary>
    public string OpenName { get; }

    /// <summary>Shows the screenshot full size (<see cref="ScreenshotDialogViewModel"/>).</summary>
    public IRelayCommand OpenCommand { get; }

    public bool CanRemove { get; }

    /// <summary>"Remove log.txt", the ✕ button's name for screen readers.</summary>
    public string RemoveName { get; }

    public IRelayCommand RemoveCommand { get; }
}

/// <summary>The change card of an agent turn: a new draft.</summary>
public sealed record FixChangeCard(
    string Title,
    string Pill,
    bool PillIsNew,
    bool PillIsOk,
    IReadOnlyList<FixTile> Tiles,
    IReadOnlyList<FixSampleRow> Samples,
    string InstallText,
    bool CanInstall,
    IRelayCommand InstallCommand,
    bool CanUndo,
    IRelayCommand UndoCommand)
{
    public bool HasSamples => Samples.Count > 0;

    public bool PillIsMuted => !PillIsNew && !PillIsOk;
}

/// <summary>
/// The plan card of an agent turn: a large change that waits for the player. Once it became a draft only its title and
/// pill stay (no lines, no samples): the change card under it shows the rest.
/// </summary>
public sealed record FixPlanCard(
    string Title,
    string Pill,
    bool IsWaiting,
    IReadOnlyList<string> Lines,
    IReadOnlyList<FixSampleRow> Samples,
    IRelayCommand ApplyCommand,
    IRelayCommand ChangeCommand)
{
    public bool HasLines => Lines.Count > 0;

    public bool HasSamples => Samples.Count > 0;
}

/// <summary>
/// The agent's turn (left, teal bot): who, the steps (a running turn's feed, a finished one's folded), its words, its
/// question's choices, a change, a plan, or why it failed.
/// </summary>
public sealed record FixAgentItem(
    string Who,
    IReadOnlyList<FixStepRow> Steps,
    string Text,
    IReadOnlyList<FixChoice> Choices,
    FixChangeCard? Change,
    FixPlanCard? Plan,
    string Failure,
    string FailureDetail,
    bool IsWorking) : FixItem
{
    /// <summary>A finished turn shows its first 4 steps and folds the rest behind "More steps: N" (more than 5 in all).</summary>
    public const int ShownSteps = 4;

    public bool HasSteps => Steps.Count > 0;

    public bool FoldsSteps => !IsWorking && Steps.Count > ShownSteps + 1;

    public IReadOnlyList<FixStepRow> HeadSteps => FoldsSteps ? [.. Steps.Take(ShownSteps)] : Steps;

    public IReadOnlyList<FixStepRow> MoreSteps => FoldsSteps ? [.. Steps.Skip(ShownSteps)] : [];

    /// <summary>What the agent did, in order; <c>null</c> for a turn that kept none (its steps are listed instead).</summary>
    public FixFeed? Feed { get; init; }

    public bool HasFeed => Feed is not null;

    /// <summary>A finished turn's feed opens from its line.</summary>
    public bool FoldsFeed => HasFeed && !IsWorking;

    /// <summary>"More steps: 5".</summary>
    public string MoreStepsText { get; init; } = string.Empty;

    public bool HasText => Text.Length > 0;

    public bool HasChoices => Choices.Count > 0;

    public bool HasChange => Change is not null;

    public bool HasPlan => Plan is not null;

    public bool HasFailure => Failure.Length > 0;

    public bool HasFailureDetail => FailureDetail.Length > 0;
}

/// <summary>A pill of the card's head: one per draft (crashed red, works / installed green, newest teal).</summary>
public sealed record FixDraftPill(string Text, bool IsOk, bool IsNew)
{
    public bool IsMuted => !IsOk && !IsNew;
}

/// <summary>What is left of one usage window of the agent's subscription, under the composer.</summary>
/// <param name="Text">"5 h: 58% left".</param>
/// <param name="Left">Percent left: the bar.</param>
/// <param name="Tip">When it resets and when the agent reported it.</param>
public sealed record FixLimit(string Text, int Left, string Tip)
{
    /// <summary>From here down the bar warns.</summary>
    public const int LowPercent = 10;

    public bool IsLow => Left <= LowPercent;
}

/// <summary>A row of the Drafts menu.</summary>
public sealed record FixDraftRow(
    string Name,
    string Status,
    string Pill,
    bool IsOk,
    bool IsCurrent,
    bool CanGoBack,
    IRelayCommand GoBackCommand,
    bool CanPublish,
    IRelayCommand PublishCommand)
{
    public bool IsMuted => !IsOk;
}

/// <summary>
/// The Generation tab's "Fix with AI" card (task 75, design §6e) under the result: the conversation with the job's agent
/// (system lines for the drafts built and played, the player's requests with their attachments, the agent's answers with
/// their steps, words, choices, change card or plan), the Drafts menu and the composer (request,
/// attachments, <c>Send</c> / <c>Stop</c>). Reads <see cref="FixService"/> again on every change.
/// </summary>
public sealed partial class FixViewModel : ObservableObject
{
    private readonly Game _game;
    private readonly FixService _fixes;
    private readonly InstallFlow _install;
    private readonly LocalPacks _localPacks;
    private readonly Localizer _localizer;
    private readonly IFilePicker? _picker;
    private readonly IDialogService _dialogs;
    private readonly Action<LocalPack> _publish;
    private readonly string _agentName;
    private readonly string _job;
    private readonly string _agent;
    private readonly TimeProvider _time;
    private FixView? _view;
    private FixFeed? _live;
    private int? _liveTurn;
    private AgentPermissionRequest? _asked;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private string _text = string.Empty;

    [ObservableProperty]
    private bool _isDraftsOpen;

    public FixViewModel(Game game, FixService fixes, InstallFlow install, LocalPacks localPacks, Localizer localizer, IFilePicker? picker, IDialogService dialogs, Action<LocalPack> publish, string agentName, string job, string agent, TimeProvider time)
    {
        _game = game;
        _fixes = fixes;
        _install = install;
        _localPacks = localPacks;
        _localizer = localizer;
        _picker = picker;
        _dialogs = dialogs;
        _publish = publish;
        _agentName = agentName;
        _job = job;
        _agent = agent;
        _time = time;
        // It runs until the turn ends; meanwhile the player can still send a message that waits, or answer the agent.
        SendCommand = new AsyncRelayCommand(SendAsync, () => CanSend, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        StopCommand = new RelayCommand(() => { if (IsRunning) { _fixes.Stop(_game.Id); } }, () => IsRunning);
        AddScreenshotCommand = new AsyncRelayCommand(AddScreenshotAsync, () => _picker is not null);
        AddGameLogCommand = new RelayCommand(AddGameLog);
        ToggleDraftsCommand = new RelayCommand(() => IsDraftsOpen = !IsDraftsOpen);
        ShowEarlierCommand = new RelayCommand(() =>
        {
            _showEarlier = true;
            Fold();
            OnPropertyChanged(nameof(ShownItems));
            OnPropertyChanged(nameof(EarlierCount));
            OnPropertyChanged(nameof(HasEarlier));
            OnPropertyChanged(nameof(EarlierText));
        });
        Refresh();
    }

    public ObservableCollection<FixItem> Items { get; } = [];

    /// <summary>
    /// The thread as shown: a long one keeps its last <see cref="ShownRounds"/> requests (with the lines just before them)
    /// and folds the earlier items behind <c>Show earlier messages</c> until the player opens them.
    /// </summary>
    public IReadOnlyList<FixItem> ShownItems { get; private set; } = [];

    /// <summary>Requests kept open in a long thread.</summary>
    public const int ShownRounds = 2;

    /// <summary>Items folded away at the top of the thread.</summary>
    public int EarlierCount { get; private set; }

    public bool HasEarlier => EarlierCount > 0;

    /// <summary>"Show earlier messages (12)".</summary>
    public string EarlierText => _localizer.Format(nameof(Strings.Fix_Earlier), EarlierCount);

    public IRelayCommand ShowEarlierCommand { get; }

    private bool _showEarlier;

    private void Fold()
    {
        var start = _showEarlier ? 0 : FoldStart(Items);
        EarlierCount = start;
        ShownItems = [.. Items.Skip(start)];
    }

    /// <summary>Where the shown part starts: the lines before the <see cref="ShownRounds"/>-th request from the end; 0 when little would fold.</summary>
    public static int FoldStart(IReadOnlyList<FixItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var players = items.Select((item, i) => (item, i)).Where(x => x.item is FixPlayerItem).Select(x => x.i).ToList();
        if (players.Count <= ShownRounds)
        {
            return 0;
        }

        var start = players[^ShownRounds];
        while (start > 0 && items[start - 1] is FixSystemItem)
        {
            start--;
        }

        return start < 3 ? 0 : start;
    }

    public ObservableCollection<FixAttachmentChip> Attachments { get; } = [];

    public IReadOnlyList<FixDraftPill> Pills { get; private set; } = [];

    public IReadOnlyList<FixDraftRow> Drafts { get; private set; } = [];

    /// <summary>"Tell Claude Code what's wrong, in your own words. …"</summary>
    public string Intro => _localizer.Format(nameof(Strings.Fix_Intro), _agentName);

    public bool HasItems => Items.Count > 0;

    /// <summary>The translation can still be changed; without its pack the conversation can only be read.</summary>
    public bool CanAsk => _view?.Pack is not null;

    public bool IsRunning => _view?.IsRunning == true;

    public bool CanSend => _view is { Pack: not null } && Text.Trim().Length is > 0 and <= FixRules.MaxRequestLength;

    /// <summary>While the agent works, <c>Send</c> comes back beside <c>Stop</c> once something is written: it waits for the turn's end.</summary>
    public bool ShowSend => !IsRunning || Text.Trim().Length > 0;

    partial void OnTextChanged(string value) => OnPropertyChanged(nameof(ShowSend));

    /// <summary>The agent's question that waits for the player, over the composer.</summary>
    public FixPermissionCard? Permission { get; private set; }

    public bool HasPermission => Permission is not null;

    /// <summary>A question only the player can answer; what they write in the composer is the answer while it waits.</summary>
    public FixQuestionCard? Question { get; private set; }

    public bool HasQuestion => Question is not null;

    /// <summary>"Claude Code · usually 2–5 % of a day's limit", or "Claude Code is working on it…".</summary>
    public string CostLine => _localizer.Format(IsRunning ? nameof(Strings.Fix_Working) : nameof(Strings.Fix_Cost), _agentName);

    /// <summary>What is left of the agent's subscription, whichever job it was last reported in; empty when the agent doesn't say.</summary>
    public IReadOnlyList<FixLimit> Limits { get; private set; } = [];

    public bool HasLimits => Limits.Count > 0;

    /// <summary>The agent reported its limits, or one was reset.</summary>
    public void RefreshLimits()
    {
        var next = BuildLimits();
        if (!next.SequenceEqual(Limits))
        {
            Limits = next;
            OnPropertyChanged(nameof(Limits));
            OnPropertyChanged(nameof(HasLimits));
        }
    }

    private List<FixLimit> BuildLimits()
    {
        var readings = _fixes.LimitsOf(_agent);
        var known = readings.Where(r => r.Window is "five_hour" or "seven_day").ToList();
        return [.. (known.Count > 0 ? known : readings.Take(1)).Select(r =>
        {
            var left = 100 - (int)Math.Round(r.Used * 100);
            var text = _localizer.Format(r.Window switch
            {
                "five_hour" => nameof(Strings.Fix_Limit_FiveHour),
                "seven_day" => nameof(Strings.Fix_Limit_SevenDay),
                _ => nameof(Strings.Fix_Limit_Window),
            }, left);
            var asOf = _localizer.Format(nameof(Strings.Fix_Limit_AsOf), GenerationTexts.ClockTime(r.At, _time, _localizer));
            return new FixLimit(text, left, r.ResetsAt is { } at
                ? _localizer.Format(nameof(Strings.Gen_Limit_Resets), GenerationTexts.ClockTime(at, _time, _localizer)) + Environment.NewLine + asOf
                : asOf);
        })];
    }

    /// <summary>The composer's hint: the first request, after a change, a question or a plan.</summary>
    public string Placeholder => HasQuestion ? _localizer[nameof(Strings.Fix_Placeholder_Answer)] : IsRunning ? _localizer.Format(nameof(Strings.Fix_Placeholder_Running), _agentName) : _localizer[_view?.State.Turns.LastOrDefault() switch
    {
        { Plan.State: FixPlanState.Waiting } => nameof(Strings.Fix_Placeholder_Plan),
        { Choices.Count: > 0 } => nameof(Strings.Fix_Placeholder_Answer),
        null => nameof(Strings.Fix_Placeholder),
        _ => nameof(Strings.Fix_Placeholder_More),
    }];

    public bool HasDrafts => Drafts.Count > 1;

    public string ProblemText => _view?.ProblemKind switch
    {
        FixProblem.Busy => _localizer[nameof(Strings.Fix_Problem_Busy)],
        FixProblem.NoPack => _localizer[nameof(Strings.Fix_Problem_NoPack)],
        FixProblem.Disk => _localizer.Format(nameof(Strings.Fix_Problem_Disk), _view.Problem ?? string.Empty),
        FixProblem.Agent => _localizer.Format(nameof(Strings.Fix_Problem_Agent), _view.Problem ?? string.Empty),
        { } => _localizer.Format(nameof(Strings.Fix_Problem_Unknown), _view.Problem ?? string.Empty),
        _ => string.Empty,
    };

    public bool HasProblem => ProblemText.Length > 0;

    public IAsyncRelayCommand SendCommand { get; }

    public IRelayCommand StopCommand { get; }

    public IAsyncRelayCommand AddScreenshotCommand { get; }

    public IRelayCommand AddGameLogCommand { get; }

    public IRelayCommand ToggleDraftsCommand { get; }

    /// <summary>Reads the conversation again (on the UI thread).</summary>
    public void Refresh()
    {
        _view = _fixes.Of(_game.Id, _job);
        Items.Clear();
        SyncLive();
        Limits = BuildLimits();
        if (_view is { } view)
        {
            foreach (var item in Thread(view))
            {
                Items.Add(item);
            }

            Fold();
            Pills = BuildPills(view);
            Drafts = BuildDrafts(view);
            TakeBackQueued(view);
        }
        else
        {
            Fold();
            Pills = [];
            Drafts = [];
        }

        OnPropertyChanged(string.Empty);
        SendCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        AddScreenshotCommand.NotifyCanExecuteChanged();
        AddGameLogCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The running turn went on: its feed grows and its question shows; nothing else is read or drawn again.</summary>
    public void RefreshLive()
    {
        if (SyncLive())
        {
            OnPropertyChanged(nameof(Permission));
            OnPropertyChanged(nameof(HasPermission));
            OnPropertyChanged(nameof(Question));
            OnPropertyChanged(nameof(HasQuestion));
            OnPropertyChanged(nameof(Placeholder));
        }
    }

    /// <returns>Whether the question changed.</returns>
    private bool SyncLive()
    {
        var live = _view is { IsRunning: true } ? _fixes.LiveOf(_game.Id, _job) : null;
        if (live is null)
        {
            _live = null;
            _liveTurn = null;
        }
        else
        {
            if (_live is null || _liveTurn != _view!.Running)
            {
                _live = Feed(string.Empty);
                _liveTurn = _view!.Running;
            }

            _live.Sync(live.Activity, running: true);
        }

        if (live?.Permission?.Id == _asked?.Id)
        {
            return false;
        }

        _asked = live?.Permission;
        Permission = _asked is { Ask: { } ask } ? Card(_asked, ask) : null;
        Question = _asked is { Question: { } question } ? Card(_asked, question) : null;
        return true;
    }

    private FixFeed Feed(string title) => new(_localizer, StepText, FixActivityFile.PicturesFolder(_view!.Entry.Folder),
        (name, path) => _dialogs.Show<ScreenshotDialogViewModel>(new ScreenshotRequest(name, path)))
    {
        Title = title,
    };

    private FixQuestionCard Card(AgentPermissionRequest request, AgentQuestion question) =>
        new(request.Id, _localizer.Format(nameof(Strings.Fix_Question_Title), _agentName), question.Text,
            [.. question.Choices.Select(c => new FixQuestionChoice(c, new RelayCommand(() => _fixes.Answer(request, c))))],
            new RelayCommand(() => _fixes.Answer(request, words: null)));

    private FixPermissionCard Card(AgentPermissionRequest request, AgentPermissionAsk ask)
    {
        var (title, note, icon) = ask.Kind switch
        {
            AgentPermissionKind.Game => (nameof(Strings.Fix_Permission_Game), nameof(Strings.Fix_Permission_Game_Note), "IconGamepad"),
            AgentPermissionKind.Screen => (nameof(Strings.Fix_Permission_Screen), nameof(Strings.Fix_Permission_Screen_Note), "IconEye"),
            AgentPermissionKind.Web => (nameof(Strings.Fix_Permission_Web), nameof(Strings.Fix_Permission_Web_Note), "IconGlobe"),
            AgentPermissionKind.Command => (nameof(Strings.Fix_Permission_Command), nameof(Strings.Fix_Permission_Command_Note), "IconTerminal"),
            AgentPermissionKind.File => (nameof(Strings.Fix_Permission_File), nameof(Strings.Fix_Permission_File_Note), "IconPencil"),
            AgentPermissionKind.MoreGame => (nameof(Strings.Fix_Permission_MoreGame), nameof(Strings.Fix_Permission_MoreGame_Note), "IconGamepad"),
            _ => (nameof(Strings.Fix_Permission_Tool), null, "IconShield"),
        };
        RelayCommand Say(AgentPermissionAnswer answer) => new(() => _fixes.Answer(request, answer));
        return new FixPermissionCard(request.Id, _localizer.Format(title, _agentName), ask.Detail, note is null ? string.Empty : _localizer.Format(note, _agentName), icon,
            ask.CanRemember, Say(AgentPermissionAnswer.Once), Say(AgentPermissionAnswer.Conversation), Say(AgentPermissionAnswer.Deny));
    }

    /// <summary>What was written while a turn ran that then stopped, failed or left a plan: back in the composer.</summary>
    private void TakeBackQueued(FixView view)
    {
        if (view.IsRunning || view.Queued.Count == 0 || _fixes.TakeQueued(_game.Id, _job) is not { } request)
        {
            return;
        }

        Text = Text.Trim().Length == 0 ? request.Text : request.Text + "\n\n" + Text;
        foreach (var attachment in request.Attachments.Where(a => a.Kind != FixAttachmentKind.DraftChanges))
        {
            AddChip(attachment);
        }
    }

    /// <summary>"Not translated" on the test run's screenshot: the request prefilled with that screenshot attached.</summary>
    internal void AskAboutMissingTranslation(string? screenshot)
    {
        if (IsRunning)
        {
            return;
        }

        if (Text.Trim().Length == 0)
        {
            Text = _localizer[nameof(Strings.Fix_Chip_NotTranslated_Text)];
        }

        if (screenshot is not null && _fixes.AddScreenshot(_game.Id, screenshot, _job) is { } attachment)
        {
            AddChip(attachment);
        }
    }

    private void AddChip(FixAttachment attachment)
    {
        if (Attachments.Any(a => a.Attachment.Kind == attachment.Kind && attachment.Kind != FixAttachmentKind.Screenshot))
        {
            return;
        }

        var (name, detail) = ChipTexts(attachment, _view?.Pack?.Report.DraftNumber ?? 1);
        Attachments.Add(Chip(attachment, name, detail, c => Attachments.Remove(c)));
    }

    private FixAttachmentChip Chip(FixAttachment attachment, string name, string detail, Action<FixAttachmentChip>? remove) =>
        new(attachment, name, detail, remove, _localizer.Format(nameof(Strings.Fix_Attach_Remove), name),
            OpenPicture, _localizer.Format(nameof(Strings.Fix_Attach_Open), attachment.Name));

    private void OpenPicture(FixAttachmentChip chip)
    {
        if (chip.PicturePath is { } path)
        {
            _dialogs.Show<ScreenshotDialogViewModel>(new ScreenshotRequest(chip.Attachment.Name, path));
        }
    }

    private (string Name, string Detail) ChipTexts(FixAttachment attachment, int draft) => attachment.Kind switch
    {
        FixAttachmentKind.Session => (_localizer[nameof(Strings.Fix_Attach_Session)], attachment.ExitCode is { } code
            ? _localizer.Format(nameof(Strings.Fix_Attach_SessionExit), Seconds(attachment.Seconds), code)
            : _localizer.Format(nameof(Strings.Fix_Attach_SessionDetail), Seconds(attachment.Seconds))),
        FixAttachmentKind.GameLog => (attachment.Name, _localizer[nameof(Strings.Fix_Attach_LogDetail)]),
        FixAttachmentKind.DraftChanges => (_localizer.Format(nameof(Strings.Fix_Attach_Changes), draft), string.Empty),
        FixAttachmentKind.Screenshot => (_localizer[nameof(Strings.Fix_Attach_Screenshot)], attachment.Name),
        _ => (_localizer[nameof(Strings.Fix_Attach_Strings)], (attachment.Keys?.Count ?? 0).ToString(_localizer.Culture)),
    };

    private string Seconds(double? seconds) => Math.Max(1, Math.Round(seconds ?? 0)).ToString(_localizer.Culture);

    private async Task SendAsync()
    {
        var text = Text.Trim();
        if (_asked is { Question: not null } asked)
        {
            // The attachments stay for the next request: an answer is only words.
            Text = string.Empty;
            _fixes.Answer(asked, text);
            return;
        }

        var attachments = Attachments.Select(a => a.Attachment).ToList();
        if (attachments.All(a => a.Kind != FixAttachmentKind.DraftChanges))
        {
            attachments.Add(FixAttachment.Changes());
        }

        var chips = Attachments.ToList();
        Text = string.Empty;
        Attachments.Clear();
        if (IsRunning && _fixes.Queue(_game.Id, _job, new FixRequest(text, attachments)))
        {
            return;
        }

        if (!await _fixes.SendAsync(_game, text, attachments, _job))
        {
            // Nothing was sent: the request stays for another try.
            Text = text;
            foreach (var chip in chips)
            {
                Attachments.Add(chip);
            }
        }
    }

    private void SendChoice(string choice)
    {
        if (IsRunning)
        {
            return;
        }

        _ = _fixes.SendAsync(_game, choice, [FixAttachment.Changes()], _job);
    }

    private async Task AddScreenshotAsync()
    {
        if (_picker is null || await _picker.PickImageAsync(_localizer[nameof(Strings.Fix_Attach_PickScreenshot)]) is not { } path)
        {
            return;
        }

        if (_fixes.AddScreenshot(_game.Id, path, _job) is { } attachment)
        {
            AddChip(attachment);
        }
    }

    /// <summary>
    /// A paste into the request (Ctrl+V / ⌘V, the context menu): an image on the clipboard (a file copied in the file
    /// manager, a screenshot taken to the clipboard, an image copied in a browser) becomes a screenshot chip, no file to
    /// save first. False when the clipboard holds no image, so the view pastes its text as usual.
    /// </summary>
    public async Task<bool> PasteImageAsync()
    {
        if (_picker is null || await _picker.ReadClipboardImageAsync() is not { } image)
        {
            return false;
        }

        var attachment = image.Path is { } path
            ? _fixes.AddScreenshot(_game.Id, path, _job)
            : _fixes.AddScreenshot(_game.Id, PastedName, image.Png ?? [], _job);
        if (attachment is not null)
        {
            AddChip(attachment);
        }

        return true;
    }

    /// <summary>The file name a pasted image gets in the job's attachments (a number added when taken).</summary>
    public const string PastedName = "pasted.png";

    /// <summary>The screenshot button's tooltip: pick a file, or paste an image into the request.</summary>
    public string AddScreenshotTip => _localizer.Format(nameof(Strings.Fix_Attach_AddScreenshotTip), OperatingSystem.IsMacOS() ? "⌘V" : "Ctrl+V");

    private void AddGameLog()
    {
        if (_fixes.AddGameLog(_game, DateTimeOffset.UtcNow.AddHours(-6), _job) is { } attachment)
        {
            AddChip(attachment);
        }
        else
        {
            NoLogText = _localizer[nameof(Strings.Fix_Attach_NoLog)];
            OnPropertyChanged(nameof(NoLogText));
            OnPropertyChanged(nameof(HasNoLog));
        }
    }

    /// <summary>"No game log written since the last session was found." after <c>Game log</c> found none.</summary>
    public string NoLogText { get; private set; } = string.Empty;

    public bool HasNoLog => NoLogText.Length > 0;

    // ---------- Thread ----------

    private List<FixItem> Thread(FixView view)
    {
        var timed = new List<(DateTimeOffset At, int Order, FixItem Item)>();
        var first = view.Drafts.FirstOrDefault();
        if (first?.Report is { } firstReport)
        {
            timed.Add((first.Created, 0, new FixSystemItem(_localizer.Format(
                firstReport.TestRun.Outcome == TestRunOutcome.Passed ? nameof(Strings.Fix_System_Built_Passed) : nameof(Strings.Fix_System_Built_Skipped), first.Number))));
        }

        foreach (var draft in view.Drafts)
        {
            if (draft.Report?.Tried is { } tried)
            {
                timed.Add((tried, 1, new FixSystemItem(_localizer.Format(nameof(Strings.Fix_System_Played), draft.Number))));
            }
        }

        foreach (var turn in view.State.Turns)
        {
            timed.Add((turn.At, 2, turn.Kind == FixTurnKind.Player
                ? new FixPlayerItem(turn.Text, [.. turn.Attachments.Select(a => { var (n, d) = ChipTexts(a, DraftAt(view, turn.At)); return Chip(a, n, d, null); })])
                : Agent(view, turn, working: false)));
        }

        var items = timed.OrderBy(t => t.At).ThenBy(t => t.Order).Select(t => t.Item).ToList();
        if (view.IsRunning)
        {
            items.Add(new FixAgentItem(_agentName, [], string.Empty, [], null, null, string.Empty, string.Empty, IsWorking: true) { Feed = _live });
            items.AddRange(view.Queued.Select(q => new FixPlayerItem(
                q.Text,
                [.. q.Attachments.Where(a => a.Kind != FixAttachmentKind.DraftChanges).Select(a => { var (n, d) = ChipTexts(a, view.Pack?.Report.DraftNumber ?? 1); return Chip(a, n, d, null); })],
                _localizer.Format(nameof(Strings.Fix_Queued), _agentName),
                new RelayCommand(() => Unqueue(q)))));
        }

        return items;
    }

    /// <summary><c>Take back</c> on a waiting request: it returns to the composer.</summary>
    private void Unqueue(FixRequest request)
    {
        if (!_fixes.Unqueue(_game.Id, _job, request))
        {
            return;
        }

        Text = Text.Trim().Length == 0 ? request.Text : request.Text + "\n\n" + Text;
        foreach (var attachment in request.Attachments.Where(a => a.Kind != FixAttachmentKind.DraftChanges))
        {
            AddChip(attachment);
        }
    }

    /// <summary>The draft that was current at <paramref name="at"/>: the last one built by then.</summary>
    private static int DraftAt(FixView view, DateTimeOffset at) =>
        view.State.Drafts.Where(d => d.Created <= at).Select(d => d.Number).DefaultIfEmpty(view.State.Drafts.Count == 0 ? view.Pack?.Report.DraftNumber ?? 1 : 1).Max();

    private FixAgentItem Agent(FixView view, FixTurn turn, bool working)
    {
        var who = turn.Model is { Length: > 0 } model ? $"{_agentName} · {model}" : _agentName;
        var kept = FixActivityFile.Exists(view.Entry.Folder, turn.Id);
        var steps = kept ? [] : turn.Steps.Select(s => new FixStepRow(StepText(s), false)).ToList();
        var choices = view.Pack is not null && turn == view.State.Turns.LastOrDefault() && !view.IsRunning
            ? turn.Choices.Select(c => new FixChoice(c, new RelayCommand(() => SendChoice(c)))).ToList()
            : [];
        var failure = turn.Outcome switch
        {
            FixTurnOutcome.Failed => _localizer[nameof(Strings.Fix_Failed)],
            FixTurnOutcome.Stopped => _localizer[nameof(Strings.Fix_Stopped)],
            _ => string.Empty,
        };
        return new FixAgentItem(who, steps, turn.Text, choices, Change(view, turn), Plan(view, turn), failure,
            turn.Outcome == FixTurnOutcome.Failed ? turn.Problem ?? string.Empty : string.Empty, working)
        {
            Feed = kept ? Feed(_localizer.Format(nameof(Strings.Fix_Feed_Show), turn.Steps.Count)).Folded(() => _fixes.ActivityOf(view, turn.Id)) : null,
            MoreStepsText = _localizer.Format(nameof(Strings.Fix_MoreSteps), Math.Max(0, steps.Count - FixAgentItem.ShownSteps)),
        };
    }

    private FixChangeCard? Change(FixView view, FixTurn turn)
    {
        if (turn.Change is not { } change)
        {
            return null;
        }

        var pack = view.Pack;
        var current = pack?.Report.DraftNumber == change.Draft;
        var installed = current && _localPacks.IsInstalled(pack!);
        var report = view.Drafts.FirstOrDefault(d => d.Number == change.Draft)?.Report;
        var pill = installed ? nameof(Strings.Fix_Pill_Installed)
            : report?.Tried is not null ? nameof(Strings.Fix_Pill_Works)
            : nameof(Strings.Fix_Pill_NotTried);
        var tiles = new List<FixTile> { new(_localizer[nameof(Strings.Fix_Tile_Strings)], change.Strings.ToString("N0", _localizer.Culture), false, false) };
        if (change.Terms > 0)
        {
            tiles.Add(new(_localizer[nameof(Strings.Fix_Tile_Glossary)], change.Terms.ToString("N0", _localizer.Culture), false, false));
        }

        if (change.Scripts)
        {
            tiles.Add(new(_localizer[nameof(Strings.Fix_Tile_Applied)], _localizer[nameof(Strings.Fix_Tile_Scripts)], false, false));
        }

        tiles.Add(new(_localizer[nameof(Strings.Fix_Tile_TestRun)], _localizer[change.TestRun switch
        {
            TestRunOutcome.Passed => nameof(Strings.Fix_TestRun_Passed),
            TestRunOutcome.Crashed => nameof(Strings.Fix_TestRun_Crashed),
            _ => nameof(Strings.Fix_TestRun_Skipped),
        }], change.TestRun == TestRunOutcome.Passed, change.TestRun == TestRunOutcome.Crashed));
        var previous = view.Drafts.Where(d => d.Number < change.Draft).Select(d => (int?)d.Number).Max();
        return new FixChangeCard(
            _localizer.Format(nameof(Strings.Fix_Change_Title), change.Draft),
            _localizer[pill],
            pill == nameof(Strings.Fix_Pill_NotTried),
            pill is nameof(Strings.Fix_Pill_Installed) or nameof(Strings.Fix_Pill_Works),
            tiles,
            Samples(change.Samples),
            _localizer.Format(nameof(Strings.Fix_InstallPlay), change.Draft),
            current && !installed && !_install.IsBusy,
            new AsyncRelayCommand(() => pack is null ? Task.CompletedTask : _install.InstallLocalAsync(_game, pack, play: true)),
            current && previous is not null && !view.IsRunning,
            new RelayCommand(() => _fixes.GoBack(_game.Id, previous ?? 1, _job)));
    }

    private FixPlanCard? Plan(FixView view, FixTurn turn)
    {
        if (turn.Plan is not { } plan)
        {
            return null;
        }

        var lines = new List<string>();
        if (turn.Change is null)
        {
            lines.Add(_localizer.Format(nameof(Strings.Fix_Plan_Strings), plan.Strings.ToString("N0", _localizer.Culture)));
            if (plan.Terms > 0)
            {
                lines.Add(_localizer.Format(nameof(Strings.Fix_Plan_Terms), plan.Terms.ToString("N0", _localizer.Culture)));
            }

            if (plan.Scripts)
            {
                lines.Add(_localizer[nameof(Strings.Fix_Plan_Scripts)]);
            }

            if (plan.State == FixPlanState.Waiting)
            {
                lines.Add(_localizer[nameof(Strings.Fix_Plan_Applying)]);
            }
        }

        // The draft it became; a waiting plan becomes the next one, a dropped or failed one keeps the number it was offered with.
        var draft = turn.Change?.Draft ?? (plan.State == FixPlanState.Waiting ? view.State.NextDraft : DraftAt(view, turn.At) + 1);
        var waiting = plan.State == FixPlanState.Waiting && !view.IsRunning && view.Pack is not null;
        var id = turn.Id;
        return new FixPlanCard(
            _localizer.Format(nameof(Strings.Fix_Plan_Title), draft),
            _localizer[plan.State switch
            {
                FixPlanState.Waiting => nameof(Strings.Fix_Pill_Waiting),
                FixPlanState.Applied => nameof(Strings.Fix_Pill_Applied),
                _ => nameof(Strings.Fix_Pill_Dropped),
            }],
            waiting,
            lines,
            turn.Change is null ? Samples(plan.Samples) : [],
            new AsyncRelayCommand(() => _fixes.ApplyPlanAsync(_game, id, _job)),
            new RelayCommand(() => _fixes.DropPlan(_game, id, _job)));
    }

    private List<FixSampleRow> Samples(IReadOnlyList<FixStringChange> samples) =>
        [.. samples.Select(s => new FixSampleRow(
            s.Key,
            s.Before.Length == 0 ? _localizer[nameof(Strings.Fix_Samples_None)] : s.Before,
            s.After.Length == 0 ? _localizer[nameof(Strings.Fix_Samples_None)] : s.After))];

    /// <summary>The ✓ line of a step code (<see cref="FixSteps"/>).</summary>
    internal string StepText(string step) => step switch
    {
        "search" or "get_strings" => _localizer[nameof(Strings.Fix_Step_Search)],
        "put_translations" => _localizer[nameof(Strings.Fix_Step_Store)],
        "get_glossary" => _localizer[nameof(Strings.Fix_Step_ReadGlossary)],
        "put_glossary" => _localizer[nameof(Strings.Fix_Step_Glossary)],
        "validate_strings" => _localizer[nameof(Strings.Fix_Step_Validate)],
        "read_file_snippet" or "list_files" or "detect_engine" or "extract_strings" => _localizer[nameof(Strings.Fix_Step_ReadGame)],
        "Bash" or "shell" or "exec_command" or "command_execution" => _localizer[nameof(Strings.Fix_Step_Command)],
        "Edit" or "Write" or "MultiEdit" or "apply_patch" or "file_change" => _localizer[nameof(Strings.Fix_Step_Edit)],
        "Read" or "Glob" or "Grep" or "LS" => _localizer[nameof(Strings.Fix_Step_ReadFile)],
        FixSteps.Build => _localizer[nameof(Strings.Fix_Step_Build)],
        _ when FixSteps.ParseTestRun(step) is var (number, max) => _localizer.Format(nameof(Strings.Fix_Step_TestRun), number.ToString(_localizer.Culture), max.ToString(_localizer.Culture)),
        AiLocalPack.Mcp.AppTools.GameStartTool => _localizer[nameof(Strings.Fix_Step_GameStart)],
        AiLocalPack.Mcp.AppTools.GameLookTool => _localizer[nameof(Strings.Fix_Step_GameLook)],
        AiLocalPack.Mcp.AppTools.GameActTool => _localizer[nameof(Strings.Fix_Step_GameAct)],
        AiLocalPack.Mcp.AppTools.GameStopTool => _localizer[nameof(Strings.Fix_Step_GameStop)],
        AiLocalPack.Mcp.AppTools.ScreenTool => _localizer[nameof(Strings.Fix_Step_ScreenLook)],
        "WebSearch" or "web_search" => _localizer[nameof(Strings.Fix_Step_WebSearch)],
        "WebFetch" => _localizer[nameof(Strings.Fix_Step_WebFetch)],
        FixSteps.Saved => _localizer[nameof(Strings.Fix_Step_Saved)],
        _ => _localizer.Format(nameof(Strings.Fix_Step_Tool), step),
    };

    // ---------- Drafts ----------

    private List<FixDraftPill> BuildPills(FixView view) =>
        view.Drafts.Count <= 1 && view.State.Turns.Count == 0
            ? []
            : [.. view.Drafts.Select(d =>
            {
                var installed = d.IsCurrent && _localPacks.IsInstalled(view.Pack!);
                var (key, ok, isNew) = installed ? (nameof(Strings.Fix_Pill_Installed), true, false)
                    : d.Report?.Tried is not null ? (nameof(Strings.Fix_Pill_Works), true, false)
                    : d.IsCurrent ? (nameof(Strings.Fix_Pill_New), false, true)
                    : (nameof(Strings.Fix_Pill_NotTried), false, false);
                return new FixDraftPill($"{d.Number.ToString(_localizer.Culture)} · {_localizer[key]}", ok, isNew);
            })];

    private List<FixDraftRow> BuildDrafts(FixView view) =>
        [.. view.Drafts.Select(d =>
        {
            var installed = d.IsCurrent && _localPacks.IsInstalled(view.Pack!);
            var status = d.Report?.Tried is not null ? _localizer[nameof(Strings.Fix_Draft_StatusTried)]
                : _localizer[nameof(Strings.Fix_Draft_StatusNotTried)];
            var (pill, ok) = installed ? (nameof(Strings.Fix_Pill_Installed), true)
                : d.Report?.Tried is not null ? (nameof(Strings.Fix_Pill_Works), true)
                : (nameof(Strings.Fix_Pill_NotTried), false);
            var number = d.Number;
            var pack = view.Pack;
            return new FixDraftRow(
                _localizer.Format(nameof(Strings.Fix_Draft_Name), number),
                status,
                _localizer[pill],
                ok,
                d.IsCurrent,
                !d.IsCurrent && !view.IsRunning && pack is not null,
                new RelayCommand(() => { IsDraftsOpen = false; _fixes.GoBack(_game.Id, number, _job); }),
                d.IsCurrent && d.Report?.Tried is not null,
                new RelayCommand(() => { IsDraftsOpen = false; if (pack is not null) { _publish(pack); } }));
        })];
}
