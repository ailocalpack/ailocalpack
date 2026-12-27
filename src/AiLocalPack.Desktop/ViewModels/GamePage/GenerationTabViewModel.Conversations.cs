using System.Collections.ObjectModel;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Languages;
using AiLocalPack.Core.Storage;
using AiLocalPack.Desktop.Dialogs;
using AiLocalPack.Desktop.Generation;
using AiLocalPack.Desktop.Resources;
using AiLocalPack.Desktop.Services;
using AiLocalPack.Desktop.ViewModels.AddGame;
using CommunityToolkit.Mvvm.Input;

namespace AiLocalPack.Desktop.ViewModels.GamePage;

/// <summary>
/// The conversations of the game, listed left of the thread: each is a job folder kept on disk until the player deletes
/// it. The tab shows one of them, or the start form for a new one. Until the player picks, it is the open job, else the
/// game's current result, else the form.
/// </summary>
public sealed partial class GenerationTabViewModel
{
    private enum Shown
    {
        /// <summary>The player hasn't picked: the open job, else the game's result, else the form.</summary>
        Default,

        /// <summary>The start form.</summary>
        Form,

        /// <summary>The conversation <see cref="_shownId"/>.</summary>
        Conversation,
    }

    private readonly Dictionary<string, ConversationRowViewModel> _rows = new(StringComparer.Ordinal);

    /// <summary>One composer per conversation, so a request typed in one is still there after a look at another.</summary>
    private readonly Dictionary<string, FixViewModel> _fixByJob = new(StringComparer.Ordinal);

    private Shown _shown;
    private string? _shownId;
    private GenerationConversation? _current;
    private bool _estimateStale;

    /// <summary>Raised when the tab shows another conversation (or the form): the page scrolls to it.</summary>
    public event EventHandler? ConversationOpened;

    /// <summary>The list: day headings (<see cref="ConversationDayViewModel"/>) and conversations (<see cref="ConversationRowViewModel"/>), the most recent first.</summary>
    public ObservableCollection<object> Conversations { get; } = [];

    /// <summary>The list shows only once there is a conversation.</summary>
    public bool ShowConversations => Conversations.Count > 0;

    /// <summary><c>New translation</c> above the list is on while the form isn't shown.</summary>
    public bool IsNewSelected => ShowForm;

    /// <summary>A closed conversation without a translation (cancelled, or its pack replaced or deleted): it can only be read.</summary>
    public bool IsArchived => _current is not null && Job is null && Result is null;

    public string ArchivedText => _localizer[_current?.Job.Status == GenerationJobStatus.Cancelled
        ? nameof(Strings.Gen_Chats_CancelledText)
        : nameof(Strings.Gen_Chats_GoneText)];

    /// <summary><c>New translation</c>: the start form; the conversations stay in the list.</summary>
    [RelayCommand]
    public void ShowNew() => Switch(Shown.Form, null);

    /// <summary>The game's open job (View progress, Resume, Review glossary); nothing when there is none.</summary>
    public void ShowOpen()
    {
        if (_jobs.FindOpen(_game.Id) is { } job)
        {
            Show(job.Id);
        }
    }

    /// <summary>The conversation of <paramref name="jobId"/>.</summary>
    public void Show(string jobId) => Switch(Shown.Conversation, jobId);

    private void Switch(Shown shown, string? id)
    {
        var before = _current?.Id;
        var wasForm = ShowForm;
        (_shown, _shownId) = (shown, id);
        SyncConversation();
        if (before != _current?.Id)
        {
            ActionError = string.Empty;
            StartError = string.Empty;
            IsWarningsOpen = false;
        }

        Steps = BuildSteps();
        SyncReview();
        if (_activated && ShowForm && !wasForm)
        {
            if (_estimateRun == 0 || _estimateStale)
            {
                Estimate();
            }

            _ = _agents.CheckAllAsync();
        }

        RaiseAll();
        FollowDetails();
        if (before != _current?.Id)
        {
            ConversationOpened?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Reads the game's conversations and what the shown one is now: its open job, or its result with the fixes.</summary>
    private void SyncConversation()
    {
        var all = _jobs.Conversations(_game.Id);
        _current = _shown switch
        {
            Shown.Form => null,
            Shown.Conversation => all.FirstOrDefault(c => c.Id == _shownId),
            _ => DefaultConversation(all),
        };
        if (_shown == Shown.Conversation && _current is null)
        {
            // Deleted meanwhile.
            (_shown, _shownId) = (Shown.Form, null);
        }

        Job = _current is { Job: { IsOpen: true } job } ? job : null;
        foreach (var gone in _fixByJob.Keys.Where(id => all.All(c => c.Id != id)).ToList())
        {
            _fixByJob.Remove(gone);
        }

        SyncResult();
        SyncFix();
        SyncRows(all);
    }

    /// <summary>
    /// The open job, else the game's result. In update mode a result that is the installed base pack itself gives way to
    /// the form: the game update is what's left to translate (task 56).
    /// </summary>
    private GenerationConversation? DefaultConversation(IReadOnlyList<GenerationConversation> all)
    {
        if (all.FirstOrDefault(c => c.Job.IsOpen) is { } open)
        {
            return open;
        }

        if (_jobs.ResultOf(_game.Id) is not { } result
            || _update is { } update && result.Pack.Manifest.Id == update.PackId && result.Pack.Manifest.Revision == update.Revision && _localPacks.IsInstalled(result.Pack))
        {
            return null;
        }

        return all.FirstOrDefault(c => c.Id == result.Job.Id);
    }

    /// <summary>The rows follow the conversations; the list itself changes only when its order or headings do, so a row keeps its focus and hover.</summary>
    private void SyncRows(IReadOnlyList<GenerationConversation> all)
    {
        var fixing = _fixes?.RunningJob(_game.Id);
        var items = new List<object>();
        string? day = null;
        foreach (var conversation in all)
        {
            if (!_rows.TryGetValue(conversation.Id, out var row))
            {
                _rows[conversation.Id] = row = new ConversationRowViewModel(conversation.Id, Show, AskDeleteConversationAsync);
            }

            row.Update(
                conversation,
                conversation.Id == _current?.Id,
                conversation.Pack is { } pack && _localPacks.IsInstalled(pack),
                fixing == conversation.Id,
                _time,
                _localizer);
            if (ConversationTexts.Day(conversation.LastActivity, _time, _localizer) is var title && title != day)
            {
                day = title;
                items.Add(new ConversationDayViewModel(title));
            }

            items.Add(row);
        }

        foreach (var gone in _rows.Keys.Where(id => all.All(c => c.Id != id)).ToList())
        {
            _rows.Remove(gone);
        }

        if (!items.SequenceEqual(Conversations))
        {
            Conversations.Clear();
            foreach (var item in items)
            {
                Conversations.Add(item);
            }
        }
    }

    /// <summary><c>Delete</c> on a row: asks, naming what goes and how much disk it frees.</summary>
    private async Task AskDeleteConversationAsync(string id)
    {
        if (_jobs.Conversations(_game.Id).FirstOrDefault(c => c.Id == id) is not { } conversation)
        {
            return;
        }

        var bytes = await Task.Run(() => FolderBytes.Of(conversation.Folder));
        _ui.Post(() => _dialogs.Show<ConfirmDialogViewModel>(new ConfirmRequest(
            _localizer[nameof(Strings.Gen_Chats_Delete_Title)],
            _localizer.Format(
                conversation.Job.IsOpen ? nameof(Strings.Gen_Chats_Delete_TextOpen) : nameof(Strings.Gen_Chats_Delete_Text),
                LanguageNames.Native(conversation.Job.Language),
                ConversationTexts.Local(conversation.LastActivity, _time).ToString("g", _localizer.Culture),
                AddGameText.FormatSize(_localizer, bytes)),
            _localizer[nameof(Strings.Settings_Storage_Delete)],
            () => _ = DeleteConversationAsync(id))));
    }

    /// <summary>Deletes a conversation and its files (after the player confirmed); a running job or fix is stopped first.</summary>
    public async Task DeleteConversationAsync(string id)
    {
        Pin(id);
        if (_fixes is not null)
        {
            await _fixes.StopAsync(_game.Id, id);
        }

        var result = await _jobs.DeleteConversationAsync(_game.Id, id);
        _ui.Post(() =>
        {
            if (result.Problem is null or GenerationActionProblem.NotFound)
            {
                _toasts.Show(new ToastViewModel(ToastTone.Ok, _localizer[nameof(Strings.Gen_Chats_Toast_Deleted)], []));
            }
            else
            {
                _toasts.Show(new ToastViewModel(ToastTone.Bad, ActionProblem(result), []));
            }

            Update(_game, _target, _update);
        });
    }

    /// <summary>
    /// The shown conversation is about to be deleted: once it is gone the form shows, not another conversation the player
    /// didn't open.
    /// </summary>
    private void Pin(string? id)
    {
        if (id is not null && _current?.Id == id)
        {
            (_shown, _shownId) = (Shown.Conversation, id);
        }
    }
}
