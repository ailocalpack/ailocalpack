using System.Text;
using System.Text.RegularExpressions;

namespace AiLocalPack.Pipeline;

/// <summary>
/// A prompt kept as a versioned resource file (<c>Prompts/&lt;name&gt;.v&lt;version&gt;.md</c>): plain text with
/// <c>{{name}}</c> fields and no other logic. A change that alters what the agent does gets a new version (a new file),
/// so a job log names the exact prompt it ran with; the rendered prompts are snapshot-tested.
/// </summary>
public sealed partial class PromptTemplate
{
    private PromptTemplate(string name, int version, string text)
    {
        Name = name;
        Version = version;
        Text = text;
        Fields = [.. FieldPattern().Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Appended to the agent's own system prompt in every stage.</summary>
    public static PromptTemplate System { get; } = Load("system", 2);

    /// <summary>The Glossary stage's task.</summary>
    public static PromptTemplate Glossary { get; } = Load("glossary", 1);

    /// <summary>An update job's Glossary stage (task 56): a glossary that follows the base pack's translations.</summary>
    public static PromptTemplate GlossaryUpdate { get; } = Load("glossary-update", 1);

    /// <summary>The Translate stage's task for one chunk.</summary>
    public static PromptTemplate Translate { get; } = Load("translate", 2);

    /// <summary>The Translate stage's task for the strings an earlier attempt at the chunk left without a valid translation.</summary>
    public static PromptTemplate TranslateRetry { get; } = Load("translate-retry", 2);

    /// <summary>The Study stage's task (Thorough jobs): read the whole game, optionally look it up on the web, reply with the game brief.</summary>
    public static PromptTemplate Study { get; } = Load("study", 1);

    /// <summary>Appended to the system prompt of a Thorough job's Glossary and Translate runs: the game brief from Study.</summary>
    public static PromptTemplate SystemBrief { get; } = Load("system-brief", 1);

    /// <summary>
    /// Appended to the system prompt of a job with reference packs (decided 2026-11-16): the Glossary, Translate and fix
    /// runs, and an Extract run with the agent's own code (with the files the references changed).
    /// </summary>
    public static PromptTemplate SystemReferences { get; } = Load("system-refs", 1);

    /// <summary>The system prompt of a run that writes and runs its own scripts in its workspace (task 57).</summary>
    public static PromptTemplate SystemScripts { get; } = Load("system-scripts", 2);

    /// <summary>
    /// Appended to the system prompt of a run in the agent's own workspace while a translation is installed in the game
    /// folder (decided 2026-11-18): where the game's own versions of the files it replaced are (<c>installed.json</c>).
    /// </summary>
    public static PromptTemplate SystemInstalled { get; } = Load("system-installed", 1);

    /// <summary>
    /// Appended to the system prompt of an Extract run whose workspace got the scripts of an earlier job of the game
    /// (<see cref="EarlierScripts"/>, decided 2026-12-31).
    /// </summary>
    public static PromptTemplate SystemEarlier { get; } = Load("system-earlier", 1);

    /// <summary>
    /// Appended to the system prompt of an Extract run whose workspace shows what the published translations did to the
    /// game's files (<see cref="PublishedChanges"/>, decided 2026-12-31).
    /// </summary>
    public static PromptTemplate SystemPublished { get; } = Load("system-published", 1);

    /// <summary>Extract stage for a game the toolkit can't read: the agent writes and checks its extractor and rebuilder (task 57).</summary>
    public static PromptTemplate ExtractUnknown { get; } = Load("extract-unknown", 2);

    /// <summary>Build stage for such a game: the agent runs its rebuilder on the final translations (task 57).</summary>
    public static PromptTemplate RebuildUnknown { get; } = Load("rebuild-unknown", 2);

    /// <summary>System prompt of a fix run (task 75): a person reads the reply, the agent may ask one question with choices.</summary>
    public static PromptTemplate SystemFix { get; } = Load("system-fix", 4);

    /// <summary>A fix request (task 75): the player's words, what they attached, the conversation so far.</summary>
    public static PromptTemplate Fix { get; } = Load("fix", 6);

    /// <summary>A further request in the same agent session: only what is new since the last one.</summary>
    public static PromptTemplate FixNext { get; } = Load("fix-next", 2);

    /// <summary>System prompt of the Build stage's repair run (decided 2026-11-17): the translated game crashed in the test run; the agent finds why and fixes it.</summary>
    public static PromptTemplate SystemRepair { get; } = Load("system-repair", 1);

    /// <summary>The repair run's request: what the crashed test run found (<c>build-failure.json</c>), the rebuilt files, earlier attempts.</summary>
    public static PromptTemplate RepairBuild { get; } = Load("repair-build", 1);

    public string Name { get; }

    public int Version { get; }

    /// <summary>The template as stored (line ends <c>\n</c>).</summary>
    public string Text { get; }

    /// <summary>The fields it uses, in order of first use.</summary>
    public IReadOnlyList<string> Fields { get; }

    /// <summary><c>glossary v1</c>, as logged.</summary>
    public string Label => $"{Name} v{Version}";

    /// <summary>The text with every field replaced; the trailing line end removed.</summary>
    /// <exception cref="ArgumentException">A field has no value, or a value names no field.</exception>
    public string Render(IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (Fields.FirstOrDefault(f => !values.ContainsKey(f)) is { } missing)
        {
            throw new ArgumentException($"The {Label} prompt needs a value for {{{{{missing}}}}}.", nameof(values));
        }

        if (values.Keys.FirstOrDefault(k => !Fields.Contains(k, StringComparer.Ordinal)) is { } extra)
        {
            throw new ArgumentException($"The {Label} prompt has no {{{{{extra}}}}} field.", nameof(values));
        }

        return FieldPattern().Replace(Text, m => values[m.Groups[1].Value]).TrimEnd('\n');
    }

    internal static PromptTemplate Load(string name, int version)
    {
        var resource = $"AiLocalPack.Pipeline.Prompts.{name}.v{version}.md";
        using var stream = typeof(PromptTemplate).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The prompt {resource} isn't embedded.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return new PromptTemplate(name, version, reader.ReadToEnd().ReplaceLineEndings("\n"));
    }

    [GeneratedRegex(@"\{\{([A-Za-z][A-Za-z0-9]*)\}\}")]
    private static partial Regex FieldPattern();
}
