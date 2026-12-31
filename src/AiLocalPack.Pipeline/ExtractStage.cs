using AiLocalPack.Core.Generation;
using AiLocalPack.Toolkit.Engines;
using AiLocalPack.Toolkit.Generation;
using AiLocalPack.Toolkit.Recipes;
using AiLocalPack.Toolkit.Recipes.Agent;

namespace AiLocalPack.Pipeline;

/// <summary>
/// Stage Extract (task 49): the toolkit's recipe tool reads the game's strings into <c>source.json</c>, from the game
/// folder itself without a pack installed there (<see cref="GameViews"/>; _Live game folder_)
/// (<see cref="SourceStringsFile"/>), cuts them into the Translate stage's chunks (<c>chunks.json</c>,
/// <see cref="ChunkPlanner"/>) and sets the job's counters (strings, chunks, translations already stored). No agent
/// runs for an engine the toolkit reads: its extraction is complete by construction, and the Glossary stage's agent
/// reads every string anyway.
/// The game is read as <see cref="GameReader.Resolve"/> says: the player's choice on the start form
/// (<see cref="GenerationOptions.Reader"/>: any engine's tool, or the agent's own code), else the detected engine's tool.
/// An unknown engine, one switched off on this OS or without a tool (task 57), one whose tool fails to read the game
/// (an encrypted archive, a format change, a tool the player picked for another engine), or the agent's code chosen
/// by the player: the agent explores the game folder (read only) and writes
/// its own extractor and rebuilder in its workspace (<c>agent/</c>, <see cref="AgentWorkspace"/>, prompt
/// <see cref="PromptTemplate.ExtractUnknown"/>), runs the extractor into <c>agent/strings.json</c> and checks the round
/// trip; the app reads that file (<see cref="AgentScriptTool"/>: refused strings fail the stage, Agent kind, to retry)
/// and goes on as for a toolkit extraction, with <c>source.json</c>'s tool <c>agent-script</c>. Without an agent
/// (tests that give none) such a game fails the stage.
/// That agent gets a head start where there is one (decided 2026-12-31): the scripts of an earlier job of the game
/// (<see cref="EarlierScripts"/>) and what the published translations changed (<see cref="PublishedChanges"/>).
/// An update job (task 56) compares the strings with its base pack (<see cref="UpdateDiff"/>): the base's translations
/// of unchanged strings go into the string store, and the chunks hold only the added and changed strings.
/// </summary>
/// <param name="agent">Writes the extractor of a game the toolkit can't read; <c>null</c> = such a game fails the stage.</param>
/// <param name="gameName">The game's name, for the agent's prompt.</param>
/// <param name="views">How the game is seen without its installed pack; <c>null</c> = the folder as it is (tests).</param>
public sealed class ExtractStage(RecipeTools tools, ChunkBudget? budget = null, PipelineAgent? agent = null, string gameName = "", GameViews? views = null) : IGenerationStage
{
    public GenerationStage Stage => GenerationStage.Extract;

    public async Task<GenerationStepResult> RunStepAsync(GenerationStepContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var gameFolder = context.GameFolder;
        try
        {
            views?.Settle(gameFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Fail(context, GenerationFailureKind.GameFolder, $"The game can't be read: {e.Message}");
        }

        var reader = GameReader.Resolve(tools, new EngineDetector().Detect(gameFolder).Kind, context.Job.Options.Reader);
        var kind = reader.Kind;
        RecipeExtraction extraction;
        var problem = reader.Problem ?? string.Empty;
        string? toolkitError = null;
        if (reader.Tool is { } tool)
        {
            try
            {
                extraction = tool.Extract(views?.WithoutPack(gameFolder) ?? GameFiles.Folder(gameFolder), cancellationToken);
                return extraction.Strings.Count == 0
                    ? new GenerationStepResult.Failed(GenerationFailureKind.Toolkit, $"The toolkit found no text to translate in this {kind.DisplayName} game.")
                    : Store(context, kind, tool, extraction);
            }
            catch (RecipeException e)
            {
                // The toolkit's reader failed on this game: the agent may still read it its own way.
                toolkitError = e.Message;
                problem = $"The toolkit couldn't read this {kind.DisplayName} game: {e.Message}";
            }
        }

        if (agent is null)
        {
            context.Log(problem);
            return new GenerationStepResult.Failed(GenerationFailureKind.Toolkit, problem);
        }

        if (views?.HasPack(gameFolder) == true)
        {
            // The agent's code reads the game folder as it is: it would take the installed translation for the game's text.
            return Fail(context, GenerationFailureKind.GameFolder, problem + " The agent would write its own extractor, but a translation is installed in the game folder and its code would read that instead of the game's own text: uninstall the translation, then resume.");
        }

        context.Log(problem + " The agent writes its own extractor.");
        var files = context.Files;
        var references = context.Files.ReadReferences();
        var (earlier, more) = HeadStart(context, references, cancellationToken);
        var run = await agent.RunAsync(
            context,
            PromptTemplate.ExtractUnknown,
            PromptValues.ExtractUnknown(gameName, context.Job.Language, kind, gameFolder, CountFiles(gameFolder), toolkitError, reader.Source == TextSizeSource.AgentChosen),
            gameName,
            cancellationToken,
            new AgentWorkspace(files.AgentFolder),
            extras: new AgentRunExtras(Conversation: new AgentConversationRun(), More: more)).ConfigureAwait(false);
        if (run.Stop is { } stop)
        {
            return stop;
        }

        var agentTool = new AgentScriptTool(files.AgentStringsPath);
        try
        {
            extraction = agentTool.Extract(GameFiles.Folder(gameFolder), cancellationToken);
        }
        catch (RecipeException e)
        {
            return Fail(context, GenerationFailureKind.Agent, $"The agent's extractor didn't give strings the app can read: {e.Message}");
        }

        if (extraction.Strings.Count == 0)
        {
            return Fail(context, GenerationFailureKind.Agent, "The agent's extractor found no text to translate.");
        }

        LogCoverage(context, references, earlier, extraction);
        PublishedChanges.DeleteCopies(context);
        return Store(context, kind, agentTool, extraction);
    }

    /// <summary>
    /// What the agent needn't find out again (decided 2026-12-31, _Head start_ in <c>docs/generation.md</c>): its own
    /// scripts from an earlier job of the game, and what the published translations did to the game's files.
    /// </summary>
    private static (EarlierScripts? Earlier, IReadOnlyList<AgentSystemPrompt> More) HeadStart(GenerationStepContext context, ReferenceSet references, CancellationToken cancellationToken)
    {
        var more = new List<AgentSystemPrompt>();
        var earlier = EarlierScripts.Bring(context);
        if (earlier is not null)
        {
            context.Log($"It starts from the scripts of the earlier job {earlier.JobId} ({earlier.Language}, {earlier.Source.Strings.Count} strings).");
            more.Add(new AgentSystemPrompt(PromptTemplate.SystemEarlier, PromptValues.SystemEarlier(context.Job.Language, earlier.Language, earlier.Source.Strings.Count)));
        }

        if (!references.IsEmpty && PublishedChanges.Write(context, references, cancellationToken) is { Count: > 0 } published)
        {
            foreach (var pack in published)
            {
                context.Log($"Published translation {pack.Folder}: {pack.Translations} translations, {pack.Files} changed files with {pack.Changes} changes, {pack.Located} translations located"
                    + (pack.Encodings.Count > 0 ? $" ({string.Join(", ", pack.Encodings)})." : "."));
            }

            more.Add(new AgentSystemPrompt(PromptTemplate.SystemPublished, PromptValues.SystemPublished(published)));
        }

        return (earlier, more);
    }

    /// <summary>Whether the agent's extractor found the text the earlier job and the published translations know (the log only: another way to write a code changes the hash).</summary>
    private static void LogCoverage(GenerationStepContext context, ReferenceSet references, EarlierScripts? earlier, RecipeExtraction extraction)
    {
        var originals = extraction.Strings.Select(s => s.Original).ToHashSet(StringComparer.Ordinal);
        if (earlier is not null)
        {
            var known = earlier.Source.Strings.Select(s => s.Original).ToHashSet(StringComparer.Ordinal);
            context.Log($"Of the {known.Count} texts of the earlier job {earlier.JobId}, {known.Count(originals.Contains)} were found.");
        }

        foreach (var coverage in references.Coverage(originals))
        {
            context.Log($"Of the {coverage.Known} texts the published {coverage.Language}/{coverage.Pack} translates, {coverage.Found} were found.");
        }
    }

    private GenerationStepResult Store(GenerationStepContext context, EngineKind kind, IRecipeTool tool, RecipeExtraction extraction)
    {

        var source = SourceStrings.Of(kind, extraction);
        IReadOnlyList<TranslationChunk> chunks;
        int translated;
        UpdateDiff? diff = null;
        try
        {
            var toTranslate = source.Strings;
            if (context.Job.Options.Base is not null)
            {
                if (context.Files.ReadBase() is not { } updateBase)
                {
                    return new GenerationStepResult.Failed(GenerationFailureKind.Disk, "The update's base pack is missing from the job folder (base/).");
                }

                if (updateBase.Manifest.Language != context.Job.Language)
                {
                    return new GenerationStepResult.Failed(GenerationFailureKind.Unexpected, $"The base pack is in '{updateBase.Manifest.Language}', the job in '{context.Job.Language}'.");
                }

                if (updateBase.Manifest.Recipe is { } recipe && recipe.Tool != tool.Id)
                {
                    context.Log($"The base pack was made with {recipe.Tool}, the game is read with {tool.Id} now.");
                }

                diff = UpdateDiff.Of(source.Strings.Select(s => KeyValuePair.Create(s.Key, s.Original)), updateBase.Strings);
                context.Files.WriteStrings(diff.Seed(context.Files.ReadStrings(), updateBase.Strings, context.Job.Language));
                toTranslate = [.. source.Strings.Where(s => diff.ToTranslate.Contains(s.Key))];
            }

            var references = context.Files.ReadReferences();
            chunks = ChunkPlanner.Plan(tool.Id, toTranslate, budget, references.IsEmpty ? null : s => ChunkPlanner.ReferenceTokens(references, s));
            translated = Translated(context.Files, source);
            SourceStringsFile.Write(context.Files, source);
            ChunkPlanFile.Write(context.Files, chunks);
        }
        catch (GenerationFileException e)
        {
            return new GenerationStepResult.Failed(GenerationFailureKind.Disk, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new GenerationStepResult.Failed(GenerationFailureKind.Disk, $"The job's files (source.json, strings.json, chunks.json) can't be written: {e.Message}");
        }

        if (diff is not null)
        {
            context.Log($"Update of {context.Job.Options.Base!.PackId} rev {context.Job.Options.Base.Revision}: {diff.Added.Count} new strings, {diff.Changed.Count} changed, {diff.Removed.Count} removed, {diff.Unchanged.Count} unchanged (their translations kept).");
        }

        context.Log($"Extracted {source.Strings.Count} strings from {source.Files.Count} files with {tool.Id} {tool.Version.ToString(3)} ({(kind.Engine == GameEngine.Unknown ? "engine unknown" : kind.DisplayName)}): {chunks.Count} chunks"
            + (translated > 0 ? $", {translated} already translated." : "."));
        return new GenerationStepResult.StageDone(new GenerationCounters(source.Strings.Count, translated, chunks.Count, 0));
    }

    private static GenerationStepResult.Failed Fail(GenerationStepContext context, GenerationFailureKind kind, string message)
    {
        context.Log(message);
        return new GenerationStepResult.Failed(kind, message);
    }

    /// <summary>The game folder's files, for the agent's prompt (best effort).</summary>
    private static int CountFiles(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Count();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Stored translations of keys the game still has (a stage run again keeps what an earlier run stored).</summary>
    private static int Translated(GenerationFiles files, SourceStrings source)
    {
        if (files.ReadStrings() is not { } stored)
        {
            return 0;
        }

        var keys = source.Strings.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        return stored.Strings.Count(p => keys.Contains(p.Key) && !string.IsNullOrEmpty(p.Value));
    }
}
