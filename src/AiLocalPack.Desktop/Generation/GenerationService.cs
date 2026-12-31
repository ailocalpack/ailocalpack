using AiLocalPack.Core.AntiCheat;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Storage;
using AiLocalPack.Core.Library;
using AiLocalPack.Core.Packs;
using AiLocalPack.Core.Registry;
using AiLocalPack.Desktop.Registry;
using AiLocalPack.Pipeline;
using Microsoft.Extensions.Logging;

namespace AiLocalPack.Desktop.Generation;

/// <summary>Why <see cref="GenerationService.StartAsync"/> didn't start a job.</summary>
public enum GenerationStartProblem
{
    /// <summary>Anti-cheat or the studio's opt-out (<see cref="GameBlocks.EnsureAllowed"/>).</summary>
    Blocked,

    /// <summary>The game already has an open job (started elsewhere meanwhile, e.g. the CLI).</summary>
    AlreadyExists,

    /// <summary>The job folder couldn't be written.</summary>
    Disk,

    /// <summary>The stages couldn't be set up (the app's own path unknown, an unknown agent).</summary>
    Unexpected,
}

/// <summary>What <see cref="GenerationService.StartAsync"/> did: the job started, or why not (English detail for the log).</summary>
public sealed record GenerationStartResult(GenerationJob? Job, GenerationStartProblem? Problem = null, string? Detail = null)
{
    public bool Started => Job is not null;
}

/// <summary>Why a resume or a cancel didn't happen.</summary>
public enum GenerationActionProblem
{
    /// <summary>Anti-cheat or the studio's opt-out.</summary>
    Blocked,

    /// <summary>Another runner has the job (the CLI), or it is running here.</summary>
    Busy,

    /// <summary>The game has no open job (any more).</summary>
    NotFound,

    /// <summary>The game left the library or its folder is unavailable.</summary>
    GameUnavailable,

    /// <summary>The job folder couldn't be written or deleted.</summary>
    Disk,

    /// <summary>The local pack is installed in the game: uninstall it before deleting it (task 55).</summary>
    Installed,

    /// <summary>The stages couldn't be set up.</summary>
    Unexpected,
}

/// <summary>What a resume or a cancel did: the job as it is now, or why nothing happened (English detail for the log).</summary>
public sealed record GenerationActionResult(GenerationJob? Job, GenerationActionProblem? Problem = null, string? Detail = null)
{
    public bool Succeeded => Problem is null;
}

/// <summary>The glossary of a job (read or as saved after an edit), or why not (English detail for the log).</summary>
public sealed record GenerationGlossaryResult(Glossary? Glossary, GenerationActionProblem? Problem = null, string? Detail = null);

/// <summary>What the progress card shows besides the job's counters: <c>progress.json</c> and the end of the job's log.</summary>
public sealed record GenerationJobDetails(PipelineProgress Progress, IReadOnlyList<string> Log)
{
    public static GenerationJobDetails Empty { get; } = new(PipelineProgress.Empty, []);
}

/// <summary>
/// A generation's result (task 55): a completed job whose folder is still there and the local pack it made.
/// </summary>
public sealed record GenerationResult(string Folder, GenerationJob Job, LocalPack Pack)
{
    /// <summary>For the library and the page's header.</summary>
    public GenerationResultState State => new(
        Pack.Manifest.Id,
        Pack.Manifest.Language,
        Pack.Manifest.Title,
        Pack.Manifest.Coverage?.Ratio ?? 0,
        Pack.Report.TestRun.Outcome == TestRunOutcome.Passed,
        Pack.Report.IsTried,
        Draft: Pack.Report.DraftNumber);
}

/// <summary>The stage handlers of one job: the real pipeline (<see cref="PipelineStagesFactory"/>), or fakes in tests.</summary>
public interface IGenerationStagesFactory
{
    /// <exception cref="InvalidOperationException">The stages can't be set up (unknown agent, the app's own path unknown).</exception>
    GenerationStages Create(Game game, GenerationJobEntry entry);
}

/// <summary>
/// The app's generation jobs (tasks 52, 53): starts a job for a game through <see cref="GenerationJobs"/> with the
/// pipeline's stages, pauses, resumes (a paused, interrupted or failed job; the glossary approved) and cancels it (keeping
/// or deleting its folder), resumes jobs paused by the limit when it resets (<see cref="StartAutoResume"/>), keeps the
/// open jobs (read once from disk, then followed through the runs it starts) so the game page, the library and the tab
/// know a game's job, and tells them on every change. Every job folder is a conversation of its game
/// (<see cref="Conversations"/>), kept until the player deletes it (<see cref="DeleteConversationAsync"/>) or its local
/// pack (<see cref="DeleteLocalPackAsync"/>, which also deletes the job folder). The most recent completed one with a
/// local pack is the game's result (<see cref="ResultOf(GameId)"/>, task 55). Disposing it (the app quits) stops the runs, which leaves their
/// jobs interrupted, resumable on the next start.
/// </summary>
public sealed class GenerationService : IDisposable
{
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<GenerationRun, object> _raising = [];
    private readonly GenerationJobs _jobs;
    private readonly AntiCheatPolicy _policy;
    private readonly PackIndex _packIndex;
    private readonly IGenerationStagesFactory _stages;
    private readonly GameCatalog _catalog;
    private readonly GenerationJobFolders _jobFolders;
    private readonly LocalPacks _localPacks;
    private readonly TimeProvider _time;
    private readonly ILogger<GenerationService> _logger;
    private readonly ReferenceFetcher? _references;
    private readonly CancellationTokenSource _quit = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<GameId, GenerationJobEntry> _open = [];
    private readonly Dictionary<GameId, GenerationRun> _runs = [];
    private readonly Dictionary<GameId, IReadOnlyList<GenerationConversation>> _closed = [];

    /// <summary>Job folders being deleted: no conversations any more, though their files may still be there.</summary>
    private readonly HashSet<string> _deleting = [];
    private bool _loaded;
    private int _disposed;
    private int _autoResume;

    public GenerationService(
        GenerationJobStore store,
        AntiCheatPolicy policy,
        PackIndex packIndex,
        IGenerationStagesFactory stages,
        GameCatalog catalog,
        GenerationJobFolders jobFolders,
        LocalPacks localPacks,
        TimeProvider time,
        ILogger<GenerationService> logger,
        ILogger<GenerationRunner> runnerLogger,
        ReferenceFetcher? references = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _jobs = new GenerationJobs(store, new GenerationRunner(time, runnerLogger), time);
        _policy = policy;
        _packIndex = packIndex;
        _stages = stages;
        _catalog = catalog;
        _jobFolders = jobFolders;
        _localPacks = localPacks;
        _time = time;
        _logger = logger;
        _references = references;
        _localPacks.Changed += (_, game) => RefreshClosed(game, raise: true);
    }

    /// <summary>How often <see cref="StartAutoResume"/> looks for jobs whose limit has reset.</summary>
    public static readonly TimeSpan AutoResumeInterval = TimeSpan.FromSeconds(30);

    /// <summary>Lines of the job's log the progress card's activity log shows.</summary>
    public const int LogLines = 200;

    /// <summary>Raised (on any thread) when a game's job started, moved on or ended.</summary>
    public event EventHandler<GenerationJob>? Changed;

    /// <summary>The game's open job (not cancelled or completed) as last saved, if any.</summary>
    public GenerationJob? FindOpen(GameId game)
    {
        ArgumentNullException.ThrowIfNull(game);
        EnsureLoaded();
        lock (_lock)
        {
            return _open.GetValueOrDefault(game)?.Job;
        }
    }

    /// <summary>Every open job (not cancelled or completed) as last saved.</summary>
    public IReadOnlyList<GenerationJob> OpenJobs()
    {
        EnsureLoaded();
        lock (_lock)
        {
            return [.. _open.Values.Select(e => e.Job)];
        }
    }

    /// <summary>The game's conversations (its open job and every closed one kept on disk), the most recent first.</summary>
    public IReadOnlyList<GenerationConversation> Conversations(GameId game)
    {
        ArgumentNullException.ThrowIfNull(game);
        EnsureLoaded();
        lock (_lock)
        {
            IEnumerable<GenerationConversation> open = _open.GetValueOrDefault(game) is { } entry ? [GenerationConversation.Open(entry)] : [];
            return [.. open
                .Concat((_closed.GetValueOrDefault(game) ?? []).Where(c => c.Id != _open.GetValueOrDefault(game)?.Job.Id))
                .Where(c => !_deleting.Contains(c.Folder))
                .OrderByDescending(c => c.LastActivity)
                .ThenByDescending(c => c.Id, StringComparer.Ordinal)];
        }
    }

    /// <summary>
    /// The game's current generation result, if any: of its completed conversations with a local pack the one touched
    /// last (built, fixed or installed), so installing an older one again makes it the game's result.
    /// </summary>
    public GenerationResult? ResultOf(GameId game)
    {
        var results = Conversations(game).Where(c => c.Result is not null).ToList();
        return results.Count <= 1
            ? results.FirstOrDefault()?.Result
            : results.MaxBy(c => _localPacks.InstalledAt(c.Pack!) is { } installed && installed > c.LastActivity ? installed : c.LastActivity)!.Result;
    }

    /// <summary>The result of one conversation (<paramref name="jobId"/>), or the game's current one when it is <c>null</c>.</summary>
    public GenerationResult? ResultOf(GameId game, string? jobId) =>
        jobId is null ? ResultOf(game) : Conversations(game).FirstOrDefault(c => c.Id == jobId)?.Result;

    /// <summary>The game's result for the library and the page (<see cref="GenerationResult.State"/>), if any.</summary>
    public GenerationResultState? ResultStateOf(GameId game) =>
        ResultOf(game) is { } result ? result.State with { Installed = _localPacks.IsInstalled(result.Pack) } : null;

    /// <summary>
    /// Deletes a local pack (Discard on the result, Delete in Packs → Mine) and the completed job folder that made it
    ///. Refused while the pack is installed. Never throws.
    /// </summary>
    public async Task<GenerationActionResult> DeleteLocalPackAsync(LocalPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var game = pack.Manifest.Game;
        var folders = Conversations(game).Where(c => c.Id == pack.Report.Job && !c.Job.IsOpen).Select(c => c.Folder).ToList();
        try
        {
            var deleted = await Task.Run(() =>
            {
                if (_localPacks.IsInstalled(pack))
                {
                    return false;
                }

                // Before the pack goes and the pages are told: the conversation goes with it.
                SetDeleting(folders, true);
                if (!_localPacks.Delete(pack))
                {
                    return false;
                }

                foreach (var entry in _jobs.Store.List().Where(e => e.Job.Game == game && e.Job.Id == pack.Report.Job && !e.Job.IsOpen))
                {
                    _jobFolders.Delete(entry.Folder);
                    _logger.LogInformation("Generation job folder {Folder} deleted with its local pack", entry.Folder);
                }

                return true;
            }).ConfigureAwait(false);
            if (!deleted)
            {
                SetDeleting(folders, false);
                return new GenerationActionResult(null, GenerationActionProblem.Installed, "The pack is installed.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogError(e, "Couldn't delete the local pack {Pack} of {Game}", pack.Manifest.Id, game);
            SetDeleting(folders, false);
            RefreshClosed(game, raise: true);
            return new GenerationActionResult(null, GenerationActionProblem.Disk, e.Message);
        }

        SetDeleting(folders, false);
        RefreshClosed(game, raise: true);
        return new GenerationActionResult(null);
    }

    /// <summary>
    /// Deletes a conversation with its files on disk: an open job is stopped and cancelled first. The local pack it made
    /// stays in Text → Mine. Never throws.
    /// </summary>
    public async Task<GenerationActionResult> DeleteConversationAsync(GameId game, string jobId)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (Conversations(game).FirstOrDefault(c => c.Id == jobId) is not { } conversation)
        {
            return new GenerationActionResult(null, GenerationActionProblem.NotFound, "No such conversation.");
        }

        return conversation.Job.IsOpen
            ? await CancelAsync(game, deleteFolder: true).ConfigureAwait(false)
            : await DeleteClosedAsync(conversation.Folder, conversation.Job).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes a job folder (Settings → Storage, task 66). An open job is cancelled first (refused
    /// while it runs here: <see cref="GenerationActionProblem.Busy"/>); any other folder (a closed or broken job) is
    /// deleted, its local pack stays. Never throws.
    /// </summary>
    public async Task<GenerationActionResult> DeleteJobFolderAsync(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        EnsureLoaded();
        GameId? open;
        GenerationJob? closed;
        lock (_lock)
        {
            open = _open.Values.FirstOrDefault(e => PathNames.Same(e.Folder, folder))?.Job.Game;
            closed = _closed.Values.SelectMany(c => c).FirstOrDefault(c => PathNames.Same(c.Folder, folder))?.Job;
        }

        if (open is { } game)
        {
            return IsRunning(game)
                ? new GenerationActionResult(FindOpen(game), GenerationActionProblem.Busy, "The job is running.")
                : await CancelAsync(game, deleteFolder: true).ConfigureAwait(false);
        }

        return await DeleteClosedAsync(folder, closed).ConfigureAwait(false);
    }

    /// <summary>Deletes the folder of a job that isn't open (<paramref name="job"/> <c>null</c>: a broken one).</summary>
    private async Task<GenerationActionResult> DeleteClosedAsync(string folder, GenerationJob? job)
    {
        GenerationActionResult result;
        SetDeleting([folder], true);
        try
        {
            await Task.Run(() => _jobFolders.Delete(folder)).ConfigureAwait(false);
            _logger.LogInformation("Generation job folder {Folder} deleted", folder);
            result = new GenerationActionResult(job);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogError(e, "Couldn't delete the generation job folder {Folder}", folder);
            result = new GenerationActionResult(job, GenerationActionProblem.Disk, e.Message);
        }

        SetDeleting([folder], false);
        if (job is not null)
        {
            RefreshClosed(job.Game, raise: true);
        }

        return result;
    }

    private void SetDeleting(IReadOnlyList<string> folders, bool deleting)
    {
        lock (_lock)
        {
            if (deleting)
            {
                _deleting.UnionWith(folders);
            }
            else
            {
                _deleting.ExceptWith(folders);
            }
        }
    }

    /// <summary>The game's job state for the library and the page (<see cref="GenerationJobStates.Of"/>), if it has an open one.</summary>
    public GenerationJobState? StateOf(GameId game) => FindOpen(game) is { } job ? GenerationJobStates.Of(job) : null;

    /// <summary>
    /// Crash recovery at app start (<see cref="GenerationJobStore.Recover"/>): a job left running when the app died, with
    /// no runner here, becomes interrupted; the open jobs are read again and the pages told. Blocks; call it off the UI
    /// thread. Returns the interrupted jobs and the number of open ones.
    /// </summary>
    /// <exception cref="IOException">The work folder can't be read.</exception>
    public (IReadOnlyList<GenerationJobEntry> Interrupted, int Open) Recover()
    {
        HashSet<GameId> running;
        lock (_lock)
        {
            running = [.. _runs.Keys];
        }

        var interrupted = _jobs.Store.Recover().Where(e => !running.Contains(e.Job.Game)).ToList();
        Reload();
        foreach (var entry in interrupted)
        {
            Changed?.Invoke(this, FindOpen(entry.Job.Game) ?? entry.Job);
        }

        lock (_lock)
        {
            return (interrupted, _open.Count);
        }
    }

    /// <summary>The job folder of the game's open job, if any.</summary>
    public string? FolderOf(GameId game)
    {
        ArgumentNullException.ThrowIfNull(game);
        EnsureLoaded();
        lock (_lock)
        {
            return _open.GetValueOrDefault(game)?.Folder;
        }
    }

    /// <summary>The game's job runs in this app now (so it can be paused, not resumed or cancelled from disk).</summary>
    public bool IsRunning(GameId game)
    {
        lock (_lock)
        {
            return _runs.ContainsKey(game);
        }
    }

    /// <summary><c>progress.json</c> and the end of the log of the game's open job; empty when none. Reads the disk; never throws.</summary>
    public GenerationJobDetails ReadDetails(GameId game)
    {
        if (FolderOf(game) is not { } folder)
        {
            return GenerationJobDetails.Empty;
        }

        return new GenerationJobDetails(PipelineProgressFile.Read(new GenerationFiles(folder)), GenerationJobLog.Tail(folder, LogLines));
    }

    /// <summary>The player pauses the running job: its step stops and runs again on resume. Nothing when it doesn't run here.</summary>
    public void Pause(GameId game)
    {
        GenerationRun? run;
        lock (_lock)
        {
            run = _runs.GetValueOrDefault(game);
        }

        if (run is not null)
        {
            _logger.LogInformation("Generation job {Job} for {Game} paused by the player", run.Job.Id, game);
            run.Pause();
        }
    }

    /// <summary>
    /// Goes on with the game's job: a paused or interrupted one from its stage and chunk, a failed one from the failed
    /// stage, one waiting for review with the translation. <paramref name="allowUnsandboxed"/>: the player allowed the
    /// agent's commands to run without a sandbox (<see cref="GenerationOptions.Unsandboxed"/>). Never throws.
    /// </summary>
    public Task<GenerationActionResult> ResumeAsync(Game game, bool allowUnsandboxed = false) =>
        ContinueAsync(game, "Resuming", (folder, stages) => _jobs.Resume(folder, game, _policy, _packIndex.Current?.Index, stages, _quit.Token, allowUnsandboxed));

    /// <summary>
    /// The player has the glossary of the job waiting for review drafted again (task 54): the entries they didn't edit
    /// go, and the Glossary stage runs again. Never throws.
    /// </summary>
    public Task<GenerationActionResult> RegenerateGlossaryAsync(Game game) =>
        ContinueAsync(game, "Regenerating the glossary", (folder, stages) => _jobs.RegenerateGlossary(folder, game, _policy, _packIndex.Current?.Index, stages, _quit.Token));

    /// <summary>
    /// The glossary of the game's open job, or why it can't be shown. Reads the disk (call it off the UI thread); never
    /// throws.
    /// </summary>
    public GenerationGlossaryResult ReadGlossary(GameId game)
    {
        if (FolderOf(game) is not { } folder)
        {
            return new GenerationGlossaryResult(null, GenerationActionProblem.NotFound, "No open job.");
        }

        try
        {
            return new GenerationFiles(folder).ReadGlossary() is { } glossary
                ? new GenerationGlossaryResult(glossary)
                : new GenerationGlossaryResult(null, GenerationActionProblem.NotFound, "The job has no glossary.");
        }
        catch (GenerationFileException e)
        {
            _logger.LogError(e, "Couldn't read the glossary of the generation job for {Game}", game);
            return new GenerationGlossaryResult(null, GenerationActionProblem.Disk, e.Message);
        }
    }

    /// <summary>
    /// Changes the glossary of the game's job waiting for review (the player's edits) and saves it at once. Never throws:
    /// the glossary as saved, or why not.
    /// </summary>
    public async Task<GenerationGlossaryResult> EditGlossaryAsync(GameId game, Func<Glossary, Glossary> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (FolderOf(game) is not { } folder)
        {
            return new GenerationGlossaryResult(null, GenerationActionProblem.NotFound, "No open job.");
        }

        try
        {
            return new GenerationGlossaryResult(await Task.Run(() => _jobs.EditGlossary(folder, change)).ConfigureAwait(false));
        }
        catch (GenerationJobException e)
        {
            _logger.LogWarning("Editing the glossary for {Game} refused: {Reason}", game, e.Message);
            return new GenerationGlossaryResult(null, e.Problem == GenerationJobProblem.Busy ? GenerationActionProblem.Busy : GenerationActionProblem.NotFound, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or GenerationFileException)
        {
            _logger.LogError(e, "Couldn't save the glossary of the generation job for {Game}", game);
            return new GenerationGlossaryResult(null, GenerationActionProblem.Disk, e.Message);
        }
    }

    /// <summary>
    /// Cancels the game's job (a running one is stopped first) and, with <paramref name="deleteFolder"/>, deletes its
    /// folder. Never throws.
    /// </summary>
    public async Task<GenerationActionResult> CancelAsync(GameId game, bool deleteFolder)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (FolderOf(game) is not { } folder)
        {
            return new GenerationActionResult(null, GenerationActionProblem.NotFound, "No open job.");
        }

        if (!deleteFolder)
        {
            return await CancelJobAsync(game, folder).ConfigureAwait(false);
        }

        // Not a cancelled conversation for the moment until its folder is gone.
        SetDeleting([folder], true);
        var cancelled = await CancelJobAsync(game, folder).ConfigureAwait(false);
        if (!cancelled.Succeeded)
        {
            SetDeleting([folder], false);
            if (cancelled.Job is { } still)
            {
                Changed?.Invoke(this, still);
            }

            return cancelled;
        }

        return await DeleteClosedAsync(folder, cancelled.Job).ConfigureAwait(false);
    }

    private async Task<GenerationActionResult> CancelJobAsync(GameId game, string folder)
    {
        GenerationRun? run;
        lock (_lock)
        {
            run = _runs.GetValueOrDefault(game);
        }

        GenerationJob job;
        if (run is not null)
        {
            run.Cancel();
            job = await run.Completion.ConfigureAwait(false);
            if (job.IsOpen)
            {
                // It ended otherwise meanwhile (failed, the app quitting): cancel what was saved.
                return await CancelJobAsync(game, folder).ConfigureAwait(false);
            }
        }
        else
        {
            try
            {
                job = await Task.Run(() => _jobs.Cancel(folder)).ConfigureAwait(false);
            }
            catch (GenerationJobException e)
            {
                _logger.LogWarning("Cancelling the generation for {Game} refused: {Reason}", game, e.Message);
                Reload();
                return new GenerationActionResult(FindOpen(game), e.Problem == GenerationJobProblem.Busy ? GenerationActionProblem.Busy : GenerationActionProblem.NotFound, e.Message);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _logger.LogError(e, "Couldn't cancel the generation job for {Game}", game);
                return new GenerationActionResult(FindOpen(game), GenerationActionProblem.Disk, e.Message);
            }

            Forget(job);
        }

        _logger.LogInformation("Generation job {Job} for {Game} cancelled", job.Id, game);
        return new GenerationActionResult(job);
    }

    /// <summary>
    /// Resumes the jobs paused by the limit once it has reset, now and every <see cref="AutoResumeInterval"/> (time from
    /// the <see cref="TimeProvider"/>) until the service is disposed. Called once at app start.
    /// </summary>
    public void StartAutoResume()
    {
        if (Interlocked.Exchange(ref _autoResume, 1) == 1)
        {
            return;
        }

        _ = AutoResumeLoopAsync(_quit.Token);
    }

    /// <summary>One look for jobs whose limit has reset: resumes them (a game that left the library is skipped). Never throws.</summary>
    public Task<IReadOnlyList<GenerationJobEntry>> ResumeDueAsync()
    {
        var scheduler = new GenerationResumeScheduler(
            _time,
            () =>
            {
                EnsureLoaded();
                lock (_lock)
                {
                    return [.. _open.Values.Where(e => !_runs.ContainsKey(e.Job.Game))];
                }
            },
            async entry =>
            {
                var game = _catalog.Find(entry.Job.Game) ?? throw new InvalidOperationException($"{entry.Job.Game} isn't in the library.");
                var result = await ResumeAsync(game).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    throw new InvalidOperationException(result.Detail);
                }
            });
        return scheduler.TickAsync();
    }

    /// <summary>
    /// Creates the game's job and runs it in the background with the pipeline's stages. Never throws: a blocked game,
    /// an open job already, a folder that can't be written come back as the result's problem.
    /// </summary>
    /// <summary>
    /// The registry's confirmed translations of the game a new job into <paramref name="language"/> would learn from
    /// (decided 2026-11-16, <see cref="ReferenceSelection"/>), downloaded through the pack cache. Empty without a registry
    /// index or when none qualifies; a pack that can't be downloaded is left out. Never throws but for cancellation.
    /// </summary>
    public async Task<IReadOnlyList<ReferencePack>> LoadReferencesAsync(Game game, string language, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (_references is null || _packIndex.Current is not { Location: { } location, Index: { } index })
        {
            return [];
        }

        try
        {
            return await _references.FetchAsync(location, index, game, language, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Couldn't load the reference packs of {Game} for {Language}", game.Id, language);
            return [];
        }
    }

    /// <summary>
    /// The references with the patch archives worth comparing the game with (<see cref="ReferenceFetcher.WithPatchesAsync"/>):
    /// downloaded when the job starts, not while the form is open. The references as they were when that fails.
    /// </summary>
    private async Task<IReadOnlyList<ReferencePack>> WithPatchesAsync(IReadOnlyList<ReferencePack> references)
    {
        if (_references is null || ReferenceFetcher.PatchBytes(references) == 0 || _packIndex.Current is not { Location: { } location, Index: { } index })
        {
            return references;
        }

        try
        {
            return await _references.WithPatchesAsync(location, index, references, _quit.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Couldn't download the reference packs' patches");
            return references;
        }
    }

    /// <param name="updateBase">An update job's base pack (task 56; <paramref name="options"/> name it), copied into the job folder.</param>
    /// <param name="references">The reference packs the job learns from (<see cref="LoadReferencesAsync"/>), copied into the job folder.</param>
    public async Task<GenerationStartResult> StartAsync(Game game, string language, string agentId, GenerationOptions options, TimeSpan? estimatedTime, UpdateBase? updateBase = null, IReadOnlyList<ReferencePack>? references = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        GenerationRun run;
        try
        {
            references = references is null ? null : await WithPatchesAsync(references);
            run = await Task.Run(() => _jobs.Start(
                game,
                _policy,
                _packIndex.Current?.Index,
                language,
                agentId,
                options,
                entry => _stages.Create(game, entry),
                estimatedTime,
                _quit.Token,
                updateBase,
                references));
        }
        catch (GameBlockedException e)
        {
            _logger.LogWarning("Generation for {Game} refused: {Reason}", game.Id, e.Message);
            return new GenerationStartResult(null, GenerationStartProblem.Blocked, e.Message);
        }
        catch (GenerationJobException e) when (e.Problem == GenerationJobProblem.AlreadyExists)
        {
            _logger.LogWarning("Generation for {Game} refused: {Reason}", game.Id, e.Message);
            Reload();
            return new GenerationStartResult(null, GenerationStartProblem.AlreadyExists, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or GenerationJobException)
        {
            _logger.LogError(e, "Couldn't create the generation job for {Game}", game.Id);
            return new GenerationStartResult(null, GenerationStartProblem.Disk, e.Message);
        }
        catch (InvalidOperationException e)
        {
            _logger.LogError(e, "Couldn't set up the generation stages for {Game}", game.Id);
            Reload();
            return new GenerationStartResult(null, GenerationStartProblem.Unexpected, e.Message);
        }

        // Back on the caller's thread (the UI's in the app), so the first change reaches the pages from there.
        _logger.LogInformation(
            "Generation job {Job} started for {Game} into {Language} with {Agent}{Update}",
            run.Job.Id, game.Id, language, agentId, options.Base is { } b ? $", updating {b.PackId} rev {b.Revision}" : "");
        Follow(run);
        return new GenerationStartResult(run.Job);
    }

    /// <summary>Stops the running jobs (they end interrupted) and waits a moment for them to save that.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _quit.Cancel();
        Task[] running;
        lock (_lock)
        {
            running = [.. _runs.Values.Select(r => (Task)r.Completion)];
        }

        try
        {
            Task.WaitAll(running, TimeSpan.FromSeconds(5));
        }
        catch (AggregateException e)
        {
            _logger.LogWarning(e, "A generation run failed while stopping");
        }

        _quit.Dispose();
    }

    private async Task<GenerationActionResult> ContinueAsync(Game game, string what, Func<string, Func<GenerationJobEntry, GenerationStages>, GenerationRun> start)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (IsRunning(game.Id))
        {
            return new GenerationActionResult(FindOpen(game.Id), GenerationActionProblem.Busy, "The job is running.");
        }

        if (FolderOf(game.Id) is not { } folder)
        {
            return new GenerationActionResult(null, GenerationActionProblem.NotFound, "No open job.");
        }

        if (!game.IsAvailable)
        {
            return new GenerationActionResult(FindOpen(game.Id), GenerationActionProblem.GameUnavailable, "The game's folder is unavailable.");
        }

        GenerationRun run;
        try
        {
            run = await Task.Run(() => start(folder, entry => _stages.Create(game, entry)));
        }
        catch (GameBlockedException e)
        {
            _logger.LogWarning("{What} for {Game} refused: {Reason}", what, game.Id, e.Message);
            return new GenerationActionResult(FindOpen(game.Id), GenerationActionProblem.Blocked, e.Message);
        }
        catch (GenerationJobException e)
        {
            _logger.LogWarning("{What} for {Game} refused: {Reason}", what, game.Id, e.Message);
            Reload();
            var problem = e.Problem == GenerationJobProblem.Busy ? GenerationActionProblem.Busy : GenerationActionProblem.NotFound;
            return new GenerationActionResult(FindOpen(game.Id), problem, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or GenerationFileException)
        {
            _logger.LogError(e, "{What} for {Game} failed", what, game.Id);
            return new GenerationActionResult(FindOpen(game.Id), GenerationActionProblem.Disk, e.Message);
        }
        catch (InvalidOperationException e)
        {
            _logger.LogError(e, "Couldn't set up the generation stages for {Game}", game.Id);
            Reload();
            return new GenerationActionResult(FindOpen(game.Id), GenerationActionProblem.Unexpected, e.Message);
        }

        _logger.LogInformation("Generation job {Job} for {Game} goes on at {Stage} ({What})", run.Job.Id, game.Id, run.Job.Stage, what);
        Follow(run);
        return new GenerationActionResult(run.Job);
    }

    private async Task AutoResumeLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Yield();
            await ResumeDueAsync().ConfigureAwait(false);
            using var timer = new PeriodicTimer(AutoResumeInterval, _time);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                var resumed = await ResumeDueAsync().ConfigureAwait(false);
                foreach (var entry in resumed)
                {
                    _logger.LogInformation("Generation job {Job} for {Game} resumed after its limit reset", entry.Job.Id, entry.Job.Game);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>A job cancelled from disk (not by a run here) leaves the open jobs.</summary>
    private void Forget(GenerationJob job)
    {
        lock (_lock)
        {
            if (_open.GetValueOrDefault(job.Game)?.Job.Id == job.Id)
            {
                _open.Remove(job.Game);
            }
        }

        RefreshClosed(job.Game, raise: false);
        Changed?.Invoke(this, job);
    }

    private void Follow(GenerationRun run)
    {
        var game = run.Job.Game;
        lock (_lock)
        {
            _runs[game] = run;
        }

        // Subscribed first, then the current state under the run's gate: a report in between is raised by itself, and
        // this one is never older than it (Gate).
        run.Changed += (_, job) => Update(run, job);
        lock (Gate(run))
        {
            var current = run.Job;
            lock (_lock)
            {
                if (current.IsOpen)
                {
                    _open[game] = new GenerationJobEntry(run.Folder, current);
                }
                else if (_open.GetValueOrDefault(game)?.Job.Id == current.Id)
                {
                    _open.Remove(game);
                }
            }

            Changed?.Invoke(this, current);
        }

        _ = run.Completion.ContinueWith(
            t =>
            {
                lock (_lock)
                {
                    if (_runs.GetValueOrDefault(game) == run)
                    {
                        _runs.Remove(game);
                    }
                }

                if (t.IsCompletedSuccessfully && t.Result is { } last)
                {
                    Update(run, last, final: true);
                }
            },
            TaskScheduler.Default);
    }

    private void Update(GenerationRun run, GenerationJob job, bool final = false)
    {
        // One state of a run at a time, never an older one after a newer (see Raise).
        lock (Gate(run))
        {
            if (!final && !ReferenceEquals(job, run.Job))
            {
                return;
            }

            lock (_lock)
            {
                if (job.IsOpen)
                {
                    _open[job.Game] = new GenerationJobEntry(run.Folder, job);
                }
                else if (_open.GetValueOrDefault(job.Game)?.Job.Id == job.Id)
                {
                    _open.Remove(job.Game);
                }
            }

            if (!job.IsOpen)
            {
                // Completed (the Build stage saved the local pack: the game's result) or cancelled.
                RefreshClosed(job.Game, raise: false);
            }

            Changed?.Invoke(this, job);
        }
    }

    /// <summary>
    /// A run's states are raised one at a time and never an older one after a newer: the run reports from its own thread
    /// while <see cref="Follow"/> raises its first state, so a snapshot taken before a pause would otherwise arrive after it
    /// (and the Activity panel would settle the limit decision it had just added). A report that isn't the run's current
    /// state any more is dropped (the newer one is raised by its own report); the run's final state always is.
    /// </summary>
    private object Gate(GenerationRun run) => _raising.GetValue(run, _ => new object());

    private void EnsureLoaded()
    {
        lock (_lock)
        {
            if (_loaded)
            {
                return;
            }
        }

        Reload();
    }

    /// <summary>Reads the open jobs from disk again (a job the CLI made, a broken folder); a job this app runs keeps its live state.</summary>
    private void Reload()
    {
        var entries = _jobs.Store.List();
        lock (_lock)
        {
            _loaded = true;
            foreach (var game in _open.Keys.Where(g => !_runs.ContainsKey(g)).ToList())
            {
                _open.Remove(game);
            }

            foreach (var entry in entries.Where(e => e.Job.IsOpen && !_runs.ContainsKey(e.Job.Game)))
            {
                _open[entry.Job.Game] = entry;
            }
        }

        var closed = entries
            .Where(e => !e.Job.IsOpen)
            .Select(e => e.Job.Game)
            .Distinct()
            .ToDictionary(game => game, game => ReadClosed(game, entries));
        lock (_lock)
        {
            _closed.Clear();
            foreach (var (game, conversations) in closed)
            {
                _closed[game] = conversations;
            }
        }
    }

    /// <summary>Reads the game's closed conversations from disk again; tells the pages when it had or has one.</summary>
    private void RefreshClosed(GameId game, bool raise)
    {
        IReadOnlyList<GenerationConversation> now;
        try
        {
            now = ReadClosed(game, _jobs.Store.List());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Couldn't read the generation conversations of {Game}", game);
            return;
        }

        IReadOnlyList<GenerationConversation>? before;
        lock (_lock)
        {
            before = _closed.GetValueOrDefault(game);
            _closed[game] = now;
        }

        if (raise && (now.FirstOrDefault() ?? before?.FirstOrDefault()) is { } any)
        {
            Changed?.Invoke(this, any.Job);
        }
    }

    /// <summary>The game's closed jobs, each with the local pack it made while that one is still there.</summary>
    private IReadOnlyList<GenerationConversation> ReadClosed(GameId game, IReadOnlyList<GenerationJobEntry> entries)
    {
        var closed = entries.Where(e => e.Job.Game == game && !e.Job.IsOpen).ToList();
        if (closed.Count == 0)
        {
            return [];
        }

        var packs = _localPacks.List(game);
        return [.. closed.Select(e => GenerationConversation.Closed(e, packs.FirstOrDefault(p => p.Report.Job == e.Job.Id)))];
    }
}
