using System.Globalization;
using AiLocalPack.Toolkit.Engines;

namespace AiLocalPack.Pipeline;

/// <summary>The field values of the prompts (<see cref="PromptTemplate"/>).</summary>
public static class PromptValues
{
    /// <summary>The language's English name (<c>Russian</c>, <c>Spanish (Latin America)</c>); the tag itself when the OS doesn't know it.</summary>
    public static string LanguageName(string tag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        try
        {
            var culture = CultureInfo.GetCultureInfo(tag, predefinedOnly: true);
            return string.IsNullOrEmpty(culture.EnglishName) || culture.EnglishName.StartsWith("Unknown", StringComparison.Ordinal) ? tag : culture.EnglishName;
        }
        catch (CultureNotFoundException)
        {
            return tag;
        }
    }

    public static Dictionary<string, string> System(string gameName, string language) => new(StringComparer.Ordinal)
    {
        ["gameName"] = gameName,
        ["languageName"] = LanguageName(language),
        ["languageTag"] = language,
    };

    public static Dictionary<string, string> Glossary(string gameName, string language, EngineKind engine, int strings, int files) => new(StringComparer.Ordinal)
    {
        ["gameName"] = gameName,
        ["engine"] = engine.DisplayName,
        ["languageName"] = LanguageName(language),
        ["stringCount"] = strings.ToString("N0", CultureInfo.InvariantCulture),
        ["fileCount"] = files.ToString("N0", CultureInfo.InvariantCulture),
    };

    /// <summary>The Study prompt's step 2: what the agent may use besides the strings.</summary>
    public static string StudyWebStep(bool webLookup) => webLookup
        ? "2. Look the game up on the web with your web search and fetch tools: its store page, wikis and fan sites, and its official translations into other languages, to learn what the strings don't say (who the characters are, names an official translation already uses). Search for the game and its characters, never for the text of the strings, and keep it to about 20 searches."
        : "2. You have no web access: work from the strings alone.";

    public static Dictionary<string, string> Study(string gameName, string language, EngineKind engine, int strings, int files, bool webLookup)
    {
        var values = Glossary(gameName, language, engine, strings, files);
        values["webStep"] = StudyWebStep(webLookup);
        return values;
    }

    public static Dictionary<string, string> SystemBrief(string brief) => new(StringComparer.Ordinal) { ["brief"] = brief };

    /// <summary>At most this many files the references changed are named to an Extract run.</summary>
    public const int ReferenceFilesShown = 30;

    /// <param name="files">The extract run's hint: the game files the references changed; <c>null</c> for other runs.</param>
    public static Dictionary<string, string> SystemReferences(string gameName, string language, Core.Generation.ReferenceSet references, IReadOnlyList<string>? files)
    {
        ArgumentNullException.ThrowIfNull(references);
        var packs = string.Join("; ", references.Packs.Select(p =>
            $"{LanguageName(p.Manifest.Language)} (\"{p.Manifest.Title}\" rev {p.Manifest.Revision}"
            + (p.Manifest.Status == Core.Packs.PackStatus.Verified ? ", verified" : "")
            + (p.SameBuild ? ", made for this version of the game" : ", made for another version of the game")
            + (p.Manifest.Patch is null ? "" : p.Strings is null ? ", a binary patch: no strings to compare" : ", a binary patch")
            + ")"));
        var filesNote = files is { Count: > 0 }
            ? "\n- The game files these translations changed are where the text most likely is; look there first: "
                + string.Join(", ", files.Take(ReferenceFilesShown).Select(f => $"`{f}`"))
                + (files.Count > ReferenceFilesShown ? $" and {files.Count - ReferenceFilesShown} more." : ".")
            : string.Empty;
        return new(StringComparer.Ordinal)
        {
            ["gameName"] = gameName,
            ["languageName"] = LanguageName(language),
            ["packs"] = packs,
            ["filesNote"] = filesNote,
        };
    }

    /// <param name="earlierLanguage">The language the earlier job translated into.</param>
    /// <param name="strings">Strings its extractor found.</param>
    public static Dictionary<string, string> SystemEarlier(string language, string earlierLanguage, int strings) => new(StringComparer.Ordinal)
    {
        ["languageName"] = LanguageName(language),
        ["earlierLanguage"] = LanguageName(earlierLanguage),
        ["stringCount"] = strings.ToString("N0", CultureInfo.InvariantCulture),
    };

    internal static Dictionary<string, string> SystemPublished(IReadOnlyList<PublishedPack> packs) => new(StringComparer.Ordinal)
    {
        ["packs"] = PublishedChanges.Describe(packs),
    };

    /// <param name="baseTitle">The base pack's title.</param>
    /// <param name="kept">Strings that already have the base's translation.</param>
    public static Dictionary<string, string> GlossaryUpdate(string gameName, string language, EngineKind engine, int strings, int files, string baseTitle, int kept)
    {
        var values = Glossary(gameName, language, engine, strings, files);
        values["baseTitle"] = baseTitle;
        values["keptCount"] = kept.ToString("N0", CultureInfo.InvariantCulture);
        return values;
    }

    /// <param name="gamePath">The game folder, which the agent reads but never writes (task 57, _Live game folder_).</param>
    public static Dictionary<string, string> SystemScripts(string gameName, string language, string gamePath)
    {
        var values = System(gameName, language);
        values["gamePath"] = gamePath;
        return values;
    }

    /// <param name="replaced">Game files the installed translation replaced.</param>
    /// <param name="added">Files it added.</param>
    public static Dictionary<string, string> SystemInstalled(int replaced, int added) => new(StringComparer.Ordinal)
    {
        ["replacedCount"] = replaced.ToString("N0", CultureInfo.InvariantCulture),
        ["addedCount"] = added.ToString("N0", CultureInfo.InvariantCulture),
    };

    /// <param name="toolkitError">The toolkit's own reader failed on the game with this message (the engine is known).</param>
    /// <param name="chosen">The player chose the agent's own code over the toolkit (<see cref="Core.Generation.GenerationOptions.AgentReader"/>).</param>
    public static Dictionary<string, string> ExtractUnknown(string gameName, string language, EngineKind engine, string gamePath, int files, string? toolkitError = null, bool chosen = false) => new(StringComparer.Ordinal)
    {
        ["gameName"] = gameName,
        ["engine"] = chosen ? (engine.Engine == GameEngine.Unknown ? "engine unknown" : engine.DisplayName) + "; the player asked for your own reader instead of the toolkit's"
            : engine.Engine == GameEngine.Unknown ? "engine unknown"
            : toolkitError is null ? engine.DisplayName
            : $"{engine.DisplayName}; the toolkit's reader stopped with: {toolkitError.TrimEnd('.')}",
        ["gamePath"] = gamePath,
        ["fileCount"] = files.ToString("N0", CultureInfo.InvariantCulture),
        ["languageName"] = LanguageName(language),
        ["languageTag"] = language,
    };

    public static Dictionary<string, string> RebuildUnknown(string gameName, string language, string gamePath, int translations) => new(StringComparer.Ordinal)
    {
        ["gameName"] = gameName,
        ["gamePath"] = gamePath,
        ["translationCount"] = translations.ToString("N0", CultureInfo.InvariantCulture),
        ["languageName"] = LanguageName(language),
    };

    /// <summary>The fix system prompt's paragraph on where the agent works: the toolkit's tools, or its own scripts' workspace (unknown engines).</summary>
    public static string FixWorkspace(string? gamePath) => gamePath is null
        ? "You work on the game as the player has it installed. Work only through the tools of the `ailocalpack` server: `search` and `get_strings` find strings with their translations, `put_translations` stores fixed translations, `get_glossary` and `put_glossary` read and change the glossary. Never try to change the game's files: the app rebuilds them from the translations."
        : $"The toolkit can't read this game's files, so earlier you wrote the extract and rebuild scripts in `scripts/` of your workspace (your working folder; `scripts/README.md` says how they run). The game is installed at `{gamePath}`: only read it, never change, move or delete anything there; copy a file into your workspace to work on it. Your commands run in a sandbox that can write only inside the workspace and has no network. Strings and their translations are reached with the `ailocalpack` tools (`search`, `get_strings`, `put_translations`, `get_glossary`, `put_glossary`).";

    /// <param name="plays">The agent can open the game and play it (<see cref="AgentToolHost"/>).</param>
    /// <param name="asks">It has file, command and web tools and the player is asked where they reach further.</param>
    public static Dictionary<string, string> SystemFix(string gameName, string language, string? gamePath, bool plays = false, bool asks = false, bool questions = false) => new(StringComparer.Ordinal)
    {
        ["play"] = plays
            ? "And you can play the game: `game_start` opens it with your translation (through Steam or another store when it has to), `game_act` presses keys and clicks in its window and shows you what happened, `game_look` looks again, `game_stop` closes it. A game that only starts proves little, and a title screen, a logo or the credits prove nothing about the text the player means. So go there and read the text in question on the picture.\n\nEach opening takes over the player's screen and costs them minutes, so every one must bring the translation forward:\n- First find out everything the files can tell: read your rebuilt files back, compare them with the game's own, work out how the game looks a text up. Open the game when only the game can answer.\n- Know what this opening decides and say it in `goal`. Put several questions into one opening; stay in the game and look on while it runs instead of closing and starting anew.\n- Don't guess keys. When you don't know for certain how this game skips cutscenes, opens its menu or gets to the place, " + (questions ? "ask the player with `ask_question` before you open it (also whether a save near the place exists that you may load); what they told you comes back with every start." : "look in its help or controls screen, or end with a question to the player.") + "\n- After a crash or a wrong picture, don't change something at random and open it again: name the cause you suspect, find what in the files proves or disproves it, and only then try the fix. Two openings in a row that taught you nothing new mean the idea is wrong: stop, and rethink or ask.\n- When you open the game with the original text or half a translation on purpose, to narrow something down, say so to the player in a sentence first; otherwise they think the translation is broken. Finish with the real translation in place, never with a trial build.\n\nWhen a start fails, read why and try another way (`via`, `program`, `arguments`). Never overwrite or delete the player's saves, load only one they named, and never buy, send or sign in to anything. Close the game when you are done."
            : "You can't play the game here, only see how it starts: say plainly what you couldn't check and what the player should look at.",
        ["access"] = asks
            ? "You also have your own tools for files, commands and the web. Your working folder is yours: use it for notes and scripts. The game's folder is only for reading. What reaches further (a command, a web page, a picture of the whole screen, the first start of the game) asks the player first by itself; when they say no, accept it and find another way. A player is at the computer: when a store shows a dialog or something else is in your way, look at the screen with `screen_look` or tell them what to do."
            : "Use only the tools you have been given.",
        ["gameName"] = gameName,
        ["languageName"] = LanguageName(language),
        ["languageTag"] = language,
        ["workspace"] = FixWorkspace(gamePath),
    };

    public static Dictionary<string, string> SystemRepair(string gameName, string language, string? gamePath) => new(StringComparer.Ordinal)
    {
        ["gameName"] = gameName,
        ["languageName"] = LanguageName(language),
        ["languageTag"] = language,
        ["workspace"] = FixWorkspace(gamePath),
    };

    /// <param name="failure">The crashed test run's detail.</param>
    /// <param name="files">The rebuilt files, rendered (<see cref="BuildFailureReport.DescribeFiles"/>).</param>
    /// <param name="attempts">Earlier repair attempts of this job, rendered (<see cref="BuildRepair.Attempts"/>).</param>
    /// <param name="bisect">What the app's quick runs found (<see cref="TestRunBisectResult.Summary"/>).</param>
    /// <param name="scripts">The game is read by the agent's own scripts (unknown engines).</param>
    public static Dictionary<string, string> RepairBuild(string gameName, EngineKind engine, int strings, string failure, string files, string reportFile, string logFile, string attempts, string bisect, int testRuns, int quickRuns, bool scripts) => new(StringComparer.Ordinal)
    {
        ["gameName"] = gameName,
        ["engine"] = engine.Engine == GameEngine.Unknown ? "engine unknown" : engine.DisplayName,
        ["stringCount"] = strings.ToString("N0", CultureInfo.InvariantCulture),
        ["failure"] = failure.Trim(),
        ["files"] = files,
        ["reportFile"] = reportFile,
        ["logFile"] = logFile,
        ["attempts"] = attempts,
        ["bisect"] = bisect.Trim(),
        ["testRuns"] = testRuns.ToString(CultureInfo.InvariantCulture),
        ["quickRuns"] = quickRuns.ToString(CultureInfo.InvariantCulture),
        ["narrowStep"] = scripts
            ? "a quick run with `files` lays only some rebuilt files over the game; to try without some strings, empty their translations for that run (`put_translations` with an empty text keeps the original), run your rebuild, and put back every translation you emptied only to test"
            : "a quick run with `files` lays only some rebuilt files over the game, and one with `untranslated` leaves the keys you name untranslated for that run without changing what is stored",
        ["scriptsStep"] = scripts
            ? ", or your rebuild script in `scripts/` when the problem is how the files are written (check the round trip as before; the app runs your rebuild again before the next test). Whatever the scripts change beyond the strings (a text cut to a byte limit, a font with the missing letters) must be on by default and described in `scripts/README.md`: the app's rebuild run follows the README and keeps it"
            : ", or the glossary (`put_glossary`) when a term's translation is what breaks it",
    };

    /// <param name="attachments">What the player sent, rendered (<see cref="FixPrompt.Attachments"/>).</param>
    /// <param name="history">The conversation so far, rendered (<see cref="FixPrompt.History"/>).</param>
    /// <param name="scripts">The game is read by the agent's own scripts (unknown engines).</param>
    /// <param name="since">What happened since the agent's last reply (<see cref="FixPrompt.Since"/>).</param>
    public static Dictionary<string, string> FixNext(int draft, string request, string attachments, string since) => new(StringComparer.Ordinal)
    {
        ["draft"] = draft.ToString(CultureInfo.InvariantCulture),
        ["request"] = request.Trim(),
        ["attachments"] = attachments,
        ["since"] = since,
    };

    public static Dictionary<string, string> Fix(string gameName, EngineKind engine, int strings, int draft, string request, string attachments, string history, bool scripts) => new(StringComparer.Ordinal)
    {
        ["gameName"] = gameName,
        ["engine"] = engine.Engine == GameEngine.Unknown ? "engine unknown" : engine.DisplayName,
        ["stringCount"] = strings.ToString("N0", CultureInfo.InvariantCulture),
        ["draft"] = draft.ToString(CultureInfo.InvariantCulture),
        ["request"] = request.Trim(),
        ["attachments"] = attachments,
        ["history"] = history,
        ["scriptsStep"] = scripts
            ? ", or your rebuild script in `scripts/` when the problem is how the files are written (check the round trip as before; the app runs your rebuild again for the next draft). Whatever the scripts change beyond the strings (a font with the missing letters, a file kept under a size the game reads) must be on by default and described in `scripts/README.md`: the app's rebuild run follows the README and keeps it"
            : string.Empty,
    };
}
