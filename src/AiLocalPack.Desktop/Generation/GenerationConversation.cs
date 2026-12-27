using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Packs;

namespace AiLocalPack.Desktop.Generation;

/// <summary>
/// One conversation of a game's Create with AI tab: a job folder on disk with everything said in it (the start request,
/// the stages, the fixes and their drafts). A game keeps all of them until the player deletes one.
/// </summary>
/// <param name="Pack">The local pack the job made; <c>null</c> while it isn't built, or once another job's revision replaced it or it was deleted.</param>
/// <param name="LastRequest">The player's last request to the agent (Fix with AI), if any.</param>
/// <param name="LastActivity">When something last happened in it: the job's last step, the last draft, the last message.</param>
public sealed record GenerationConversation(string Folder, GenerationJob Job, LocalPack? Pack, string? LastRequest, DateTimeOffset LastActivity)
{
    public string Id => Job.Id;

    /// <summary>The finished translation, or <c>null</c> (still open, cancelled, its pack gone).</summary>
    public GenerationResult? Result { get; } = Job.Status == GenerationJobStatus.Completed && Pack is not null ? new GenerationResult(Folder, Job, Pack) : null;

    /// <summary>An open job's conversation.</summary>
    public static GenerationConversation Open(GenerationJobEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new GenerationConversation(entry.Folder, entry.Job, null, null, entry.Job.Updated);
    }

    /// <summary>A closed job's conversation. Reads its fix files; an unreadable one counts as nothing said.</summary>
    public static GenerationConversation Closed(GenerationJobEntry entry, LocalPack? pack)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var turns = new FixFiles(entry.Folder).Read().Turns;
        var last = entry.Job.Updated;
        foreach (var at in turns.Select(t => t.At).Append(pack?.Report.Created ?? last))
        {
            last = at > last ? at : last;
        }

        return new GenerationConversation(entry.Folder, entry.Job, pack, turns.LastOrDefault(t => t.Kind == FixTurnKind.Player)?.Text, last);
    }
}
