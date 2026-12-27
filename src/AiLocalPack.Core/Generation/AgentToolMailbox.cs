using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Core.Generation;

/// <summary>A tool call the toolkit server hands to the app: the app plays the game, looks at the screen or asks the player.</summary>
/// <param name="Arguments">The call's arguments as a JSON object.</param>
public sealed record AgentToolAsk(int Number, string Tool, JsonElement Arguments);

/// <summary>What the agent gets back: text and pictures (PNG files on this machine).</summary>
public sealed record AgentToolReply(string Text, IReadOnlyList<string>? Pictures = null, bool IsError = false);

/// <summary>
/// How the toolkit server (another process, started by the agent) has the app itself do something during a conversation:
/// files in the job's <c>fix/tools/</c>, <c>&lt;n&gt;.ask.json</c> from the server and <c>&lt;n&gt;.answer.json</c> from the
/// app, both written atomically; emptied when a run starts and ends. <see cref="TestRunMailbox"/> is its older sibling for
/// <c>test_run</c>.
/// </summary>
public sealed class AgentToolMailbox(string jobFolder)
{
    private const string AskSuffix = ".ask.json";
    private const string AnswerSuffix = ".answer.json";

    public string Folder { get; } = Path.Combine(jobFolder, "fix", "tools");

    /// <summary>Leaves a call for the app; returns its number.</summary>
    /// <exception cref="IOException">It can't be written.</exception>
    /// <exception cref="UnauthorizedAccessException">It can't be written.</exception>
    public int Ask(string tool, JsonElement arguments)
    {
        Directory.CreateDirectory(Folder);
        var number = Numbers(AskSuffix).DefaultIfEmpty(0).Max() + 1;
        AtomicFile.WriteAllBytes(PathOf(number, AskSuffix), JsonSerializer.SerializeToUtf8Bytes(new AgentToolAsk(number, tool, arguments), AgentToolMailboxJson.Default.AgentToolAsk));
        return number;
    }

    /// <summary>Calls without an answer yet, oldest first; unreadable ones are left out.</summary>
    public IReadOnlyList<AgentToolAsk> Pending()
    {
        var answered = Numbers(AnswerSuffix).ToHashSet();
        var list = new List<AgentToolAsk>();
        foreach (var number in Numbers(AskSuffix).Where(n => !answered.Contains(n)).Order())
        {
            if (Read(PathOf(number, AskSuffix), AgentToolMailboxJson.Default.AgentToolAsk) is { Tool: not null } ask)
            {
                list.Add(ask with { Number = number });
            }
        }

        return list;
    }

    /// <exception cref="IOException">It can't be written.</exception>
    /// <exception cref="UnauthorizedAccessException">It can't be written.</exception>
    public void Reply(int number, AgentToolReply reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        Directory.CreateDirectory(Folder);
        AtomicFile.WriteAllBytes(PathOf(number, AnswerSuffix), JsonSerializer.SerializeToUtf8Bytes(reply, AgentToolMailboxJson.Default.AgentToolReply));
    }

    /// <summary>The answer to call <paramref name="number"/>, or <c>null</c> while there is none.</summary>
    public AgentToolReply? Answer(int number) => Read(PathOf(number, AnswerSuffix), AgentToolMailboxJson.Default.AgentToolReply);

    /// <summary>Empties the mailbox (best effort).</summary>
    public void Clear()
    {
        try
        {
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string PathOf(int number, string suffix) => Path.Combine(Folder, number.ToString(CultureInfo.InvariantCulture) + suffix);

    private static T? Read<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), type) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private IEnumerable<int> Numbers(string suffix)
    {
        try
        {
            return Directory.Exists(Folder)
                ? [.. Directory.EnumerateFiles(Folder, "*" + suffix).Select(f => Path.GetFileName(f)[..^suffix.Length])
                    .Select(n => int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0).Where(n => n > 0)]
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentToolAsk))]
[JsonSerializable(typeof(AgentToolReply))]
internal sealed partial class AgentToolMailboxJson : JsonSerializerContext;

/// <summary>Which of the app's tools a run offers (the server's <c>--app-tools game,screen,permission,question</c>).</summary>
/// <param name="Game">Start the game, look at it, press keys in it.</param>
/// <param name="Screen">A picture of the whole screen.</param>
/// <param name="Permissions">The tool that relays the agent's own permission questions to the player.</param>
/// <param name="Questions">The tool the agent asks the player a question with while it works.</param>
public readonly record struct AgentAppToolsOffer(bool Game, bool Screen, bool Permissions, bool Questions = false)
{
    public bool IsEmpty => this == default;

    public override string ToString() =>
        string.Join(',', new[] { Game ? "game" : null, Screen ? "screen" : null, Permissions ? "permission" : null, Questions ? "question" : null }.OfType<string>());

    public static bool TryParse(string text, out AgentAppToolsOffer offer)
    {
        ArgumentNullException.ThrowIfNull(text);
        var names = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        offer = new AgentAppToolsOffer(names.Contains("game"), names.Contains("screen"), names.Contains("permission"), names.Contains("question"));
        return names.Length > 0 && names.All(n => n is "game" or "screen" or "permission" or "question");
    }
}

/// <summary>How <c>game_start</c> starts the game.</summary>
/// <param name="Translated">With the current translation laid over it; else the untranslated game.</param>
/// <param name="Via"><c>auto</c> (what worked before, else directly, else through the store), <c>direct</c> or <c>store</c>.</param>
/// <param name="Program">Another program of the game folder than its main one (relative path; <c>direct</c> only).</param>
/// <param name="Arguments">Command-line arguments (<c>direct</c> only).</param>
/// <param name="WaitSeconds">At most this long until the first picture; <c>null</c> = until it has loaded.</param>
/// <param name="Goal">What this opening is to find out; the player reads it.</param>
public sealed record GameStartAsk(bool Translated = true, string? Via = null, string? Program = null, IReadOnlyList<string>? Arguments = null, int? WaitSeconds = null, string? Goal = null);

/// <summary>One thing to do in the game's window.</summary>
/// <param name="Do"><c>key</c>, <c>type</c>, <c>click</c>, <c>move</c>, <c>drag</c>, <c>scroll</c> or <c>wait</c>.</param>
/// <param name="Key">A key, or keys held together (<c>enter</c>, <c>shift+tab</c>).</param>
/// <param name="Times">How often (<c>key</c>, <c>click</c>).</param>
/// <param name="HoldMs">How long it is held down.</param>
/// <param name="X">In pixels of the last picture.</param>
/// <param name="ToX">Where a <c>drag</c> ends.</param>
/// <param name="Amount">Wheel steps, down positive.</param>
/// <param name="Ms">How long to wait.</param>
public sealed record GameAction(
    string Do,
    string? Key = null,
    int? Times = null,
    int? HoldMs = null,
    string? Text = null,
    double? X = null,
    double? Y = null,
    double? ToX = null,
    double? ToY = null,
    string? Button = null,
    int? Amount = null,
    int? Ms = null);
