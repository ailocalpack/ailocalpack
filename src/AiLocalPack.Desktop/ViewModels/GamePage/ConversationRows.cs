using System.Globalization;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Languages;
using AiLocalPack.Desktop.Agents;
using AiLocalPack.Desktop.Generation;
using AiLocalPack.Desktop.Localization;
using AiLocalPack.Desktop.Resources;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiLocalPack.Desktop.ViewModels.GamePage;

/// <summary>A heading of the conversation list: "Today", "Yesterday", "Previous 7 days", "Earlier".</summary>
public sealed record ConversationDayViewModel(string Title);

/// <summary>The colour of a conversation's status line.</summary>
public enum ConversationTone
{
    Muted,

    /// <summary>Teal: the agent works.</summary>
    Working,

    /// <summary>Green: installed or tried in game.</summary>
    Ok,

    /// <summary>Amber: paused, interrupted, waits for the player.</summary>
    Attention,

    /// <summary>Red: a failed stage, a crash.</summary>
    Bad,
}

/// <summary>
/// A row of the conversation list left of the Create with AI thread. What tells two translations of one game apart: the
/// language, when something last happened (the time, or the date for older days), the state, and the player's last
/// request (the quality and the agent until there is one).
/// </summary>
public sealed partial class ConversationRowViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _time = string.Empty;

    [ObservableProperty]
    private string _status = string.Empty;

    [ObservableProperty]
    private string _detail = string.Empty;

    [ObservableProperty]
    private string _tip = string.Empty;

    /// <summary>Everything the row says, for screen readers.</summary>
    [ObservableProperty]
    private string _accessibleName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(IsOk), nameof(IsAttention), nameof(IsBad))]
    private ConversationTone _tone;

    public ConversationRowViewModel(string id, Action<string> select, Func<string, Task> delete)
    {
        Id = id;
        SelectCommand = new RelayCommand(() => select(id));
        DeleteCommand = new AsyncRelayCommand(() => delete(id));
    }

    /// <summary>The job's ID.</summary>
    public string Id { get; }

    public IRelayCommand SelectCommand { get; }

    /// <summary>Asks, then deletes the conversation and its files.</summary>
    public IAsyncRelayCommand DeleteCommand { get; }

    public bool IsWorking => Tone == ConversationTone.Working;

    public bool IsOk => Tone == ConversationTone.Ok;

    public bool IsAttention => Tone == ConversationTone.Attention;

    public bool IsBad => Tone == ConversationTone.Bad;

    internal void Update(GenerationConversation conversation, bool selected, bool installed, bool fixing, TimeProvider time, Localizer localizer)
    {
        var agent = AgentInfo.Of(conversation.Job.Agent).Name;
        var made = $"{GenerationQualityTexts.Name(conversation.Job.Options.Quality, localizer)} · {agent}";
        IsSelected = selected;
        Title = LanguageNames.Native(conversation.Job.Language);
        Time = ConversationTexts.When(conversation.LastActivity, time, localizer);
        (Status, Tone) = ConversationTexts.Status(conversation, installed, fixing, agent, localizer);
        Detail = conversation.LastRequest is { Length: > 0 } request ? request.ReplaceLineEndings(" ") : made;
        Tip = $"{Title} · {made}{Environment.NewLine}" + localizer.Format(
            nameof(Strings.Gen_Chats_Tip),
            ConversationTexts.Local(conversation.Job.Created, time).ToString("g", localizer.Culture),
            ConversationTexts.Local(conversation.LastActivity, time).ToString("g", localizer.Culture));
        AccessibleName = $"{Title}, {Time}, {Status}, {Detail}";
    }
}

/// <summary>The words of the conversation list.</summary>
public static class ConversationTexts
{
    public static DateTimeOffset Local(DateTimeOffset at, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        return TimeZoneInfo.ConvertTime(at, time.LocalTimeZone);
    }

    /// <summary>The heading <paramref name="at"/> falls under, by the player's calendar days.</summary>
    public static string Day(DateTimeOffset at, TimeProvider time, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return localizer[DaysAgo(at, time) switch
        {
            <= 0 => nameof(Strings.Activity_Day_Today),
            1 => nameof(Strings.Activity_Day_Yesterday),
            <= 7 => nameof(Strings.Gen_Chats_Week),
            _ => nameof(Strings.Gen_Chats_Earlier),
        }];
    }

    /// <summary>"14:05" today and yesterday, "Dec 3" before, with the year when it is another one.</summary>
    public static string When(DateTimeOffset at, TimeProvider time, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        var local = Local(at, time);
        if (DaysAgo(at, time) <= 1)
        {
            return local.ToString("t", localizer.Culture);
        }

        return local.Year == Local(time.GetUtcNow(), time).Year
            ? local.ToString(localizer.Culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM", StringComparison.Ordinal), localizer.Culture)
            : local.ToString("d", localizer.Culture);
    }

    /// <summary>"Translating · 42%", "Paused · 42%", "Draft 2 · installed"…</summary>
    public static (string Text, ConversationTone Tone) Status(GenerationConversation conversation, bool installed, bool fixing, string agent, Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        ArgumentNullException.ThrowIfNull(localizer);
        var job = conversation.Job;
        if (fixing)
        {
            return (localizer.Format(nameof(Strings.Fix_Working), agent), ConversationTone.Working);
        }

        var percent = job.IsOpen ? GenerationProgress.Of(job).Percent : 100;
        switch (job.Status)
        {
            case GenerationJobStatus.Running:
                return ($"{GenerationTexts.StageName(job.Stage, localizer)} · {localizer.Format(nameof(Strings.Game_Tab_Percent), percent)}", ConversationTone.Working);
            case GenerationJobStatus.Paused:
                return (localizer.Format(nameof(Strings.Library_Badge_Paused), percent), ConversationTone.Attention);
            case GenerationJobStatus.Interrupted:
                return (localizer[nameof(Strings.Gen_Progress_Interrupted)], ConversationTone.Attention);
            case GenerationJobStatus.WaitingForReview:
                return (localizer[nameof(Strings.Library_Card_Review)], ConversationTone.Attention);
            case GenerationJobStatus.Failed:
                return (localizer[nameof(Strings.Library_Card_Failed)], ConversationTone.Bad);
            case GenerationJobStatus.Cancelled:
                return (localizer[nameof(Strings.Gen_Chats_Cancelled)], ConversationTone.Muted);
        }

        if (conversation.Pack?.Report is not { } report)
        {
            return (localizer[nameof(Strings.Gen_Chats_Gone)], ConversationTone.Muted);
        }

        var (pill, tone) = report.Crash is not null ? (nameof(Strings.Fix_Pill_Crashed), ConversationTone.Bad)
            : installed ? (nameof(Strings.Fix_Pill_Installed), ConversationTone.Ok)
            : report.IsTried ? (nameof(Strings.Fix_Pill_Works), ConversationTone.Ok)
            : (nameof(Strings.Fix_Pill_NotTried), ConversationTone.Muted);
        return ($"{localizer.Format(nameof(Strings.Fix_Draft_Name), report.DraftNumber.ToString(CultureInfo.InvariantCulture))} · {localizer[pill]}", tone);
    }

    private static int DaysAgo(DateTimeOffset at, TimeProvider time) =>
        (Local(time.GetUtcNow(), time).Date - Local(at, time).Date).Days;
}
