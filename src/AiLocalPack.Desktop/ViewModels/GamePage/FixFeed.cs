using System.Collections.ObjectModel;
using AiLocalPack.Core.Generation;
using AiLocalPack.Desktop.Localization;
using AiLocalPack.Desktop.Resources;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AiLocalPack.Desktop.ViewModels.GamePage;

/// <summary>An entry of what the agent did in a turn.</summary>
public abstract partial class FixFeedEntry : ObservableObject;

/// <summary>The agent's words between its steps (Markdown).</summary>
public sealed class FixFeedMessage(string text) : FixFeedEntry
{
    public string Text { get; } = text;
}

/// <summary>A step: what it did and, small, what about (the command, the file, the keys pressed). The last one of a running turn spins.</summary>
public sealed partial class FixFeedStep(string text, string detail) : FixFeedEntry
{
    [ObservableProperty]
    private bool _isRunning;

    public string Text { get; } = text;

    public string Detail { get; } = detail;

    public bool HasDetail => Detail.Length > 0;
}

/// <summary>What the agent saw: a thumbnail that opens full size.</summary>
public sealed class FixFeedPicture(string path, string openName, Action open) : FixFeedEntry
{
    public string PicturePath { get; } = path;

    public string OpenName { get; } = openName;

    public IRelayCommand OpenCommand { get; } = new RelayCommand(open);
}

/// <summary>The player's answer to a question of the agent.</summary>
public sealed class FixFeedPermission(string text, string detail, bool isRefused) : FixFeedEntry
{
    public string Text { get; } = text;

    public string Detail { get; } = detail;

    public bool HasDetail => Detail.Length > 0;

    public bool IsRefused { get; } = isRefused;
}

/// <summary>A line between rules: the agent shortened the conversation so far.</summary>
public sealed class FixFeedNote(string text) : FixFeedEntry
{
    public string Text { get; } = text;
}

/// <summary>
/// The feed of one turn: grows while the turn runs (<see cref="Sync"/> only adds what is new, so nothing shown is drawn
/// again), and for a finished turn is read from the disk when the player opens it.
/// </summary>
public sealed partial class FixFeed(Localizer localizer, Func<string, string> stepText, string picturesFolder, Action<string, string> openPicture) : ObservableObject
{
    private Func<IReadOnlyList<FixActivity>>? _load;
    private int _seen;

    [ObservableProperty]
    private bool _isOpen;

    public ObservableCollection<FixFeedEntry> Entries { get; } = [];

    /// <summary>"What the agent did (14)" of a finished turn.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>A finished turn's feed: folded, <paramref name="load"/> reads it when it is opened.</summary>
    public FixFeed Folded(Func<IReadOnlyList<FixActivity>> load)
    {
        _load = load;
        return this;
    }

    partial void OnIsOpenChanged(bool value)
    {
        if (value && _load is { } load)
        {
            _load = null;
            Sync(load(), running: false);
        }
    }

    /// <summary>Adds the entries that came since the last call.</summary>
    public void Sync(IReadOnlyList<FixActivity> activity, bool running)
    {
        ArgumentNullException.ThrowIfNull(activity);
        foreach (var entry in activity.Skip(_seen))
        {
            if (Entry(entry) is { } shown && !(shown is FixFeedStep step && Entries.LastOrDefault() is FixFeedStep last && last.Text == step.Text && last.Detail == step.Detail))
            {
                Entries.Add(shown);
            }
        }

        _seen = Math.Max(_seen, activity.Count);
        var end = Entries.Count - 1;
        for (var i = 0; i <= end; i++)
        {
            if (Entries[i] is FixFeedStep s)
            {
                s.IsRunning = running && i == end;
            }
        }
    }

    private FixFeedEntry? Entry(FixActivity entry)
    {
        switch (entry.Kind)
        {
            case FixActivityKind.Message:
                return new FixFeedMessage(entry.Text);
            case FixActivityKind.Step:
                return new FixFeedStep(stepText(entry.Text), entry.Detail ?? string.Empty);
            case FixActivityKind.Compacted:
                return new FixFeedNote(localizer[nameof(Strings.Fix_Feed_Compacted)]);
            case FixActivityKind.Permission:
                var name = PermissionName(Enum.TryParse<AgentPermissionKind>(entry.Text, out var kind) ? kind : AgentPermissionKind.Other, localizer);
                return new FixFeedPermission(localizer.Format(entry.Refused ? nameof(Strings.Fix_Permission_Refused) : nameof(Strings.Fix_Permission_Allowed), name), entry.Detail ?? string.Empty, entry.Refused);
            case FixActivityKind.Question:
                return new FixFeedPermission(entry.Refused ? localizer[nameof(Strings.Fix_Question_Skipped)] : localizer.Format(nameof(Strings.Fix_Question_Answered), entry.Detail ?? string.Empty), entry.Text, entry.Refused);
            case FixActivityKind.Picture when entry.Picture is { Length: > 0 } picture:
                // Only a name: the line comes from a file.
                var path = Path.Combine(picturesFolder, Path.GetFileName(picture));
                var title = localizer[nameof(Strings.Fix_Feed_Picture)];
                return File.Exists(path) ? new FixFeedPicture(path, title, () => openPicture(title, path)) : null;
            default:
                return null;
        }
    }

    private static string PermissionName(AgentPermissionKind kind, Localizer localizer) => localizer[kind switch
    {
        AgentPermissionKind.Game => nameof(Strings.Fix_Permission_Name_Game),
        AgentPermissionKind.Screen => nameof(Strings.Fix_Permission_Name_Screen),
        AgentPermissionKind.Web => nameof(Strings.Fix_Permission_Name_Web),
        AgentPermissionKind.Command => nameof(Strings.Fix_Permission_Name_Command),
        AgentPermissionKind.File => nameof(Strings.Fix_Permission_Name_File),
        AgentPermissionKind.MoreGame => nameof(Strings.Fix_Permission_Name_MoreGame),
        _ => nameof(Strings.Fix_Permission_Name_Tool),
    }];
}

/// <summary>A question only the player can answer, over the composer: picked from its choices, or written below and sent.</summary>
public sealed record FixQuestionCard(int Id, string Title, string Question, IReadOnlyList<FixQuestionChoice> Choices, IRelayCommand SkipCommand)
{
    public bool HasChoices => Choices.Count > 0;
}

public sealed record FixQuestionChoice(string Text, IRelayCommand PickCommand);

/// <summary>The agent's question over the composer: what it wants, exactly what, what that means, and the answers.</summary>
public sealed record FixPermissionCard(
    int Id,
    string Title,
    string Detail,
    string Note,
    string Icon,
    bool CanRemember,
    IRelayCommand OnceCommand,
    IRelayCommand ConversationCommand,
    IRelayCommand DenyCommand)
{
    public bool HasDetail => Detail.Length > 0;

    public bool HasNote => Note.Length > 0;
}
