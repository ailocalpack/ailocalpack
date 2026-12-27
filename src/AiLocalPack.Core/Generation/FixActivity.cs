using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiLocalPack.Core.Generation;

/// <summary>What an entry of a turn's live feed is.</summary>
public enum FixActivityKind
{
    /// <summary>Words the agent wrote while it worked.</summary>
    Message,

    /// <summary>A step: <see cref="FixActivity.Text"/> is its code, <see cref="FixActivity.Detail"/> what about (the command, the file, the search).</summary>
    Step,

    /// <summary>A picture the agent looked at (the game's window, the screen).</summary>
    Picture,

    /// <summary>The player answered a permission question: <see cref="FixActivity.Text"/> is the <see cref="AgentPermissionKind"/>.</summary>
    Permission,

    /// <summary>The agent shortened the conversation so far to a summary.</summary>
    Compacted,

    /// <summary>The agent asked the player something: <see cref="FixActivity.Text"/> is the question, <see cref="FixActivity.Detail"/> the answer.</summary>
    Question,
}

/// <summary>One entry of what the agent did in a turn, in order.</summary>
/// <param name="Detail">What a step was about, or what was asked permission for.</param>
/// <param name="Picture">The picture's file (<see cref="FixActivityKind.Picture"/>), in the job's <c>fix/pictures/</c>.</param>
/// <param name="Refused">A permission the player didn't give, or a question they didn't answer.</param>
public sealed record FixActivity(FixActivityKind Kind, string Text, string? Detail = null, string? Picture = null, bool Refused = false);

/// <summary>
/// What the agent did in each turn, one JSON line per entry in <c>fix/turns/&lt;turn&gt;.jsonl</c>: apart from
/// <c>state.json</c>, so opening a long conversation doesn't read it; the app reads a turn's when the player opens it.
/// Never throws for disk state.
/// </summary>
public static class FixActivityFile
{
    private const int MaxEntries = 2_000;

    private static readonly JsonSerializerOptions Options = new(FixActivityJsonContext.Default.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string PathOf(string jobFolder, int turn) =>
        Path.Combine(jobFolder, "fix", "turns", turn.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".jsonl");

    /// <summary>Where a turn's pictures are kept.</summary>
    public static string PicturesFolder(string jobFolder) => Path.Combine(jobFolder, "fix", "pictures");

    public static bool Exists(string jobFolder, int turn) => File.Exists(PathOf(jobFolder, turn));

    /// <summary>Replaces a turn's entries (an empty list deletes the file).</summary>
    public static void Write(string jobFolder, int turn, IReadOnlyList<FixActivity> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        try
        {
            var path = PathOf(jobFolder, turn);
            if (entries.Count == 0)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return;
            }

            var text = new StringBuilder();
            foreach (var entry in entries.TakeLast(MaxEntries))
            {
                text.Append(JsonSerializer.Serialize(entry, Options.GetTypeInfo(typeof(FixActivity)))).Append('\n');
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            Storage.AtomicFile.WriteAllBytes(path, Encoding.UTF8.GetBytes(text.ToString()));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A turn's entries in order; unreadable lines are left out.</summary>
    public static IReadOnlyList<FixActivity> Read(string jobFolder, int turn)
    {
        var list = new List<FixActivity>();
        try
        {
            var path = PathOf(jobFolder, turn);
            if (!File.Exists(path))
            {
                return list;
            }

            foreach (var line in File.ReadLines(path))
            {
                try
                {
                    if (JsonSerializer.Deserialize(line, Options.GetTypeInfo(typeof(FixActivity))) is FixActivity { Text: not null } entry)
                    {
                        list.Add(entry);
                    }
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return list;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, UseStringEnumConverter = true)]
[JsonSerializable(typeof(FixActivity))]
internal sealed partial class FixActivityJsonContext : JsonSerializerContext;
