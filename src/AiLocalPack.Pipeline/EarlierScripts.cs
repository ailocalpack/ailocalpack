using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Storage;
using AiLocalPack.Toolkit.Recipes.Agent;

namespace AiLocalPack.Pipeline;

/// <summary>
/// The extractor and rebuilder the agent wrote for the same game in an earlier job on this machine (decided 2026-12-31,
/// _Head start_ in <c>docs/generation.md</c>): a translation into another language starts from them instead of working the
/// file format out again. Only the player's own jobs: nobody's code comes from the registry.
/// </summary>
/// <param name="Language">The language that job translated into.</param>
/// <param name="Source">The strings its extractor found.</param>
internal sealed record EarlierScripts(string JobId, string Language, SourceStrings Source)
{
    /// <summary>
    /// Copies the scripts of the game's best earlier job into the job's workspace, with that job's <c>strings.json</c> in
    /// <c>earlier/</c>: a completed job first, then the newest that got past Extract with the agent's own reader. Scripts
    /// already in the workspace (the stage is tried again) stay. <c>null</c> = there is none. Best effort: a job that
    /// can't be read, or that a runner works on right now, is passed over.
    /// </summary>
    public static EarlierScripts? Bring(GenerationStepContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        foreach (var (folder, job) in Candidates(context))
        {
            try
            {
                var files = new GenerationFiles(folder);
                if (!HasFiles(files.AgentScriptsFolder) || SourceStringsFile.Read(files) is not { Tool: AgentScriptTool.ToolId } source)
                {
                    continue;
                }

                using var held = GenerationJobLock.TryAcquire(folder);
                if (held is null)
                {
                    continue;
                }

                if (!HasFiles(context.Files.AgentScriptsFolder))
                {
                    FolderCopy.Replace(files.AgentScriptsFolder, context.Files.AgentScriptsFolder);
                }

                if (File.Exists(files.AgentStringsPath))
                {
                    Directory.CreateDirectory(context.Files.AgentEarlierFolder);
                    File.Copy(files.AgentStringsPath, Path.Combine(context.Files.AgentEarlierFolder, "strings.json"), overwrite: true);
                }

                return new EarlierScripts(job.Id, job.Language, source);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or GenerationFileException)
            {
                context.Log($"The scripts of the earlier job {job.Id} can't be used: {e.Message}");
            }
        }

        return null;
    }

    private static List<GenerationJobEntry> Candidates(GenerationStepContext context)
    {
        var own = Path.GetFullPath(context.Folder);
        var jobs = new List<GenerationJobEntry>();
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(Path.GetDirectoryName(own)!))
            {
                if (string.Equals(Path.GetFullPath(folder), own, StringComparison.OrdinalIgnoreCase) || !File.Exists(GenerationJobStore.JobFile(folder)))
                {
                    continue;
                }

                try
                {
                    var job = GenerationJobStore.Read(folder);
                    if (job.Game == context.Job.Game && job.Stage > GenerationStage.Extract)
                    {
                        jobs.Add(new GenerationJobEntry(folder, job));
                    }
                }
                catch (GenerationJobException)
                {
                    // A broken job has nothing to offer; the store logs it.
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Log($"Earlier jobs of the game can't be looked at: {e.Message}");
        }

        return
        [
            .. jobs.OrderByDescending(j => j.Job.Status == GenerationJobStatus.Completed).ThenByDescending(j => j.Job.Id, StringComparer.Ordinal),
        ];
    }

    private static bool HasFiles(string folder) => Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any();
}
