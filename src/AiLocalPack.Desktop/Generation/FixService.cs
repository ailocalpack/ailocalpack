using System.Globalization;
using AiLocalPack.Core.Activity;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Languages;
using AiLocalPack.Core.Packs;
using AiLocalPack.Core.Storage;
using AiLocalPack.Desktop.Localization;
using AiLocalPack.Desktop.Resources;
using AiLocalPack.Pipeline;
using AiLocalPack.Toolkit.Engines;
using AiLocalPack.Toolkit.Generation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiLocalPack.Desktop.Generation;

/// <summary>Makes the fix runner of a game's last job: the real one (<see cref="PipelineStagesFactory"/>), or fakes in tests.</summary>
public interface IFixRunnerFactory
{
    /// <exception cref="InvalidOperationException">The agent is unknown, or the app's own path is.</exception>
    IFixRunner Create(Game game, GenerationJobEntry entry);
}

/// <summary>A draft of the result as the Drafts menu shows it.</summary>
/// <param name="Report">Its build report (test run, tried, crash); <c>null</c> when its copy is unreadable.</param>
public sealed record FixDraftView(int Number, DateTimeOffset Created, bool IsCurrent, LocalPackReport? Report);

/// <summary>The fix conversation of a game's result, as the Generation tab shows it.</summary>
/// <param name="Pack">The translation, or <c>null</c> when it is gone (replaced by a later job's revision, deleted): the conversation can only be read.</param>
/// <param name="Running">The agent turn being made (its ID), or <c>null</c>.</param>
/// <param name="Queued">What the player wrote while the agent works, sent together when its turn ends.</param>
/// <param name="Problem">Why the last action didn't happen (busy, disk), in English for the log; the UI words <paramref name="ProblemKind"/>.</param>
public sealed record FixView(
    GenerationJobEntry Entry,
    LocalPack? Pack,
    FixState State,
    IReadOnlyList<FixDraftView> Drafts,
    int? Running,
    IReadOnlyList<FixRequest> Queued,
    FixProblem? ProblemKind = null,
    string? Problem = null)
{
    public bool IsRunning => Running is not null;
}

/// <summary>What changes many times during a turn, read without the disk (<see cref="FixService.LiveOf"/>).</summary>
/// <param name="Activity">The running turn's feed so far.</param>
/// <param name="Permission">The agent's question that waits for the player.</param>
public sealed record FixLiveView(IReadOnlyList<FixActivity> Activity, AgentPermissionRequest? Permission);

/// <summary>
/// Fixes with AI in the app (task 75, design §6e): sends the player's requests about a conversation's result (a
/// completed job and its local pack; the game's current one, <see cref="GenerationService.ResultOf(GameId)"/>, when no job is named)
/// to the job's agent in the background, one at a time per game, and streams the steps; applies or drops a plan; goes back to an earlier draft. A running fix
/// is an Activity task. When the game closes right after it started with the result's pack installed
/// (<see cref="LocalPacks.Crashed"/>), an Activity decision offers a fix; it is settled once a request is sent. The
/// attachments of a crash: the session, the game's log written since it started (<see cref="GameLogs"/>, copied into
/// the job's <c>fix/attachments/</c>) and the draft's changes. <see cref="Changed"/> tells the pages (any thread);
/// <see cref="Progressed"/> only that the running turn went on, so a page doesn't read the whole conversation again at
/// every step. What the player writes meanwhile waits (<see cref="Queue"/>) and is sent as one request when the turn
/// ends well; after a stop, a failure or a plan it goes back to the composer (<see cref="TakeQueued"/>). A permission
/// question of the agent (<see cref="AgentPermissionDesk"/>) is an Activity decision until it is answered.
/// Disposing it stops the running fixes (the job is put back on the next start: <see cref="FixRunner.Recover"/>).
/// </summary>
public sealed class FixService : IDisposable
{
    private readonly GenerationService _jobs;
    private readonly IFixRunnerFactory _factory;
    private readonly LocalPacks _localPacks;
    private readonly LocalPackStore _store;
    private readonly ActivityStore _activity;
    private readonly OsEnvironment _environment;
    private readonly Localizer _localizer;
    private readonly TimeProvider _time;
    private readonly AgentPermissionDesk _desk;
    private readonly ILogger _logger;
    private readonly Dictionary<(GameId Game, string Job), List<FixRequest>> _queued = [];
    private readonly Lock _lock = new();
    private readonly Dictionary<GameId, Running> _running = [];
    private readonly Dictionary<(GameId Game, string Job), (FixProblem Kind, string Message)> _problems = [];
    private readonly HashSet<string> _recovered = [];
    private readonly CancellationTokenSource _quit = new();

    public FixService(
        GenerationService jobs,
        IFixRunnerFactory factory,
        LocalPacks localPacks,
        LocalPackStore store,
        ActivityStore activity,
        OsEnvironment environment,
        Localizer localizer,
        TimeProvider time,
        AgentPermissionDesk desk,
        ILogger<FixService>? logger = null)
    {
        _jobs = jobs;
        _factory = factory;
        _localPacks = localPacks;
        _store = store;
        _activity = activity;
        _environment = environment;
        _localizer = localizer;
        _time = time;
        _desk = desk;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _localPacks.Crashed += OnCrashed;
        _desk.Changed += OnPermission;

        // Questions of an app that closed meanwhile: nobody waits for their answer any more.
        foreach (var stale in _activity.Decisions.Where(e => e.Kind == ActivityEventKind.AgentAsks).ToList())
        {
            _activity.Resolve(stale.Id);
        }
    }

    /// <summary>A game's fix conversation changed (a turn, a step, a draft); raised on any thread.</summary>
    public event EventHandler<GameId>? Changed;

    /// <summary>The running turn did something or asks something (<see cref="LiveOf"/>); raised on any thread, often.</summary>
    public event EventHandler<GameId>? Progressed;

    /// <summary>The running turn's feed and question of <paramref name="job"/>; no disk.</summary>
    public FixLiveView LiveOf(GameId game, string job)
    {
        lock (_lock)
        {
            return new FixLiveView(
                _running.GetValueOrDefault(game) is { } running && running.Job == job ? running.Activity : [],
                _desk.Of(game, job));
        }
    }

    /// <summary>What the agent did in a finished turn, read when the player opens it.</summary>
    public IReadOnlyList<FixActivity> ActivityOf(FixView view, int turn)
    {
        ArgumentNullException.ThrowIfNull(view);
        return FixActivityFile.Read(view.Entry.Folder, turn);
    }

    /// <summary>The player's answer to the agent's question.</summary>
    public void Answer(AgentPermissionRequest request, AgentPermissionAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(request);
        _desk.Answer(request.Id, answer);
    }

    /// <summary>The player's words to the agent's question; <c>null</c> = they don't know.</summary>
    public void Answer(AgentPermissionRequest request, string? words)
    {
        ArgumentNullException.ThrowIfNull(request);
        _desk.Answer(request.Id, words);
    }

    /// <summary>
    /// Keeps a request written while <paramref name="job"/>'s agent works until its turn ends; <c>false</c> when it
    /// doesn't work any more (the request is sent as usual then).
    /// </summary>
    public bool Queue(GameId game, string job, FixRequest request)
    {
        lock (_lock)
        {
            if (_running.GetValueOrDefault(game)?.Job != job)
            {
                return false;
            }

            if (!_queued.TryGetValue((game, job), out var list))
            {
                _queued[(game, job)] = list = [];
            }

            list.Add(request);
        }

        Changed?.Invoke(this, game);
        return true;
    }

    /// <summary>Takes a waiting request back; <c>false</c> when it was sent already.</summary>
    public bool Unqueue(GameId game, string job, FixRequest request)
    {
        lock (_lock)
        {
            if (!_queued.TryGetValue((game, job), out var list) || list.FindIndex(r => ReferenceEquals(r, request)) is not (>= 0 and var index))
            {
                return false;
            }

            list.RemoveAt(index);
        }

        Changed?.Invoke(this, game);
        return true;
    }

    /// <summary>The requests that weren't sent because the turn was stopped, failed or left a plan, as one; <c>null</c> for none.</summary>
    public FixRequest? TakeQueued(GameId game, string job)
    {
        lock (_lock)
        {
            return _running.GetValueOrDefault(game)?.Job == job ? null : TakeQueuedLocked(game, job);
        }
    }

    private FixRequest? TakeQueuedLocked(GameId game, string job)
    {
        if (!_queued.Remove((game, job), out var list) || list.Count == 0)
        {
            return null;
        }

        var attachments = new List<FixAttachment>();
        foreach (var attachment in list.SelectMany(r => r.Attachments))
        {
            if (attachment.Kind == FixAttachmentKind.Screenshot || attachments.All(a => a.Kind != attachment.Kind))
            {
                attachments.Add(attachment);
            }
        }

        return new FixRequest(string.Join("\n\n", list.Select(r => r.Text)), attachments);
    }

    /// <summary>
    /// The fix conversation of <paramref name="job"/> (the game's current result when <c>null</c>), or <c>null</c> when
    /// there is none. Reads the disk.
    /// </summary>
    public FixView? Of(GameId game, string? job = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        job ??= _jobs.ResultOf(game)?.Job.Id;
        if (job is null || _jobs.Conversations(game).FirstOrDefault(c => c.Id == job && !c.Job.IsOpen) is not { } conversation)
        {
            return null;
        }

        var entry = new GenerationJobEntry(conversation.Folder, conversation.Job);
        Running? running;
        (FixProblem Kind, string Message)? problem;
        lock (_lock)
        {
            running = _running.GetValueOrDefault(game) is { } r && r.Job == job ? r : null;
            problem = _problems.TryGetValue((game, job), out var p) ? p : null;
        }

        if (running is null)
        {
            Recover(entry);
        }

        var fix = new FixFiles(entry.Folder);
        var state = fix.Read();
        var pack = conversation.Job.Status == GenerationJobStatus.Completed ? _localPacks.FindByJob(game, job) ?? conversation.Pack : null;
        int? current = pack?.Report.DraftNumber;
        var drafts = state.Drafts.Select(d => d.Number).Concat(current is { } c1 ? [c1] : []).Distinct().Order()
            .Select(n => new FixDraftView(
                n,
                state.Drafts.FirstOrDefault(d => d.Number == n)?.Created ?? pack?.Report.Created ?? conversation.Job.Updated,
                n == current,
                n == current ? pack!.Report : LocalPackStore.SnapshotReportOf(fix.DraftPackFolder(n))))
            .ToList();
        IReadOnlyList<FixRequest> queued;
        lock (_lock)
        {
            queued = _queued.TryGetValue((game, job), out var list) ? [.. list] : [];
        }

        return new FixView(entry, pack, state, drafts, running is null ? null : running.Turn ?? 0, queued, problem?.Kind, problem?.Message);
    }

    /// <summary>A fix runs for the game here.</summary>
    public bool IsRunning(GameId game)
    {
        lock (_lock)
        {
            return _running.ContainsKey(game);
        }
    }

    /// <summary>The conversation whose fix runs for the game here, if any.</summary>
    public string? RunningJob(GameId game)
    {
        lock (_lock)
        {
            return _running.GetValueOrDefault(game)?.Job;
        }
    }

    /// <summary>
    /// "Not a crash, I closed it" on the current draft's crash line: the session counts as tried (so the draft can be
    /// published) and the Activity decision is settled.
    /// </summary>
    public void DismissCrash(GameId game, string? job = null)
    {
        if (Of(game, job) is not { Pack: { Report.Crash: not null } pack })
        {
            return;
        }

        _localPacks.DismissCrash(pack);
        _activity.ResolveGame(game, e => e.Kind == ActivityEventKind.TranslationCrashed);
        Changed?.Invoke(this, game);
    }

    /// <summary>The attachments a crash brings: the session, the game's log since it started (when found) and the draft's changes.</summary>
    public IReadOnlyList<FixAttachment> CrashAttachments(Game game, string? job = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (Of(game.Id, job) is not { } view)
        {
            return [];
        }

        var list = new List<FixAttachment>();
        if (view.Pack?.Report.Crash is { } crash)
        {
            list.Add(FixAttachment.Session(crash.Lasted, crash.ExitCode));
            var engine = EngineKind.TryParse(game.Engine, out var kind) ? kind.Engine : GameEngine.Unknown;
            if (GameLogs.Find(game.InstallPath, engine, _environment, crash.At - crash.Lasted) is { } log)
            {
                try
                {
                    list.Add(new FixFiles(view.Entry.Folder).AddLog(log.Name, log.Lines));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(e, "Couldn't keep the game log {Log} for a fix", log.Path);
                }
            }
        }

        list.Add(FixAttachment.Changes());
        return list;
    }

    /// <summary>Copies a screenshot the player picked into the job's attachments; <c>null</c> when it can't be read.</summary>
    public FixAttachment? AddScreenshot(GameId game, string path, string? job = null)
    {
        if (Of(game, job) is not { } view)
        {
            return null;
        }

        try
        {
            return new FixFiles(view.Entry.Folder).AddScreenshot(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(e, "Couldn't add the screenshot {Path}", path);
            return null;
        }
    }

    /// <summary>Writes an image pasted from the clipboard (PNG) into the job's attachments; <c>null</c> when it can't be written.</summary>
    public FixAttachment? AddScreenshot(GameId game, string name, ReadOnlyMemory<byte> image, string? job = null)
    {
        if (Of(game, job) is not { } view)
        {
            return null;
        }

        try
        {
            return new FixFiles(view.Entry.Folder).AddScreenshot(name, image);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(e, "Couldn't add the pasted image {Name}", name);
            return null;
        }
    }

    /// <summary>The game's log written since the last session started, kept for the request; <c>null</c> when none is found.</summary>
    public FixAttachment? AddGameLog(Game game, DateTimeOffset since, string? job = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (Of(game.Id, job) is not { } view)
        {
            return null;
        }

        var engine = EngineKind.TryParse(game.Engine, out var kind) ? kind.Engine : GameEngine.Unknown;
        if (GameLogs.Find(game.InstallPath, engine, _environment, since) is not { } log)
        {
            return null;
        }

        try
        {
            return new FixFiles(view.Entry.Folder).AddLog(log.Name, log.Lines);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Couldn't keep the game log {Log} for a fix", log.Path);
            return null;
        }
    }

    /// <summary>Sends a request; returns once the agent's turn is made (or it failed). Never throws.</summary>
    public Task<bool> SendAsync(Game game, string text, IReadOnlyList<FixAttachment> attachments, string? job = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        return RunAsync(game, job, "send", (runner, entry, progress, token) => runner.SendAsync(entry, new FixRequest(text, attachments), progress, token), resolveCrash: true);
    }

    /// <summary><c>Apply the plan</c>: builds the next draft from the plan's changes. Never throws.</summary>
    public Task<bool> ApplyPlanAsync(Game game, int turn, string? job = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        return RunAsync(game, job, "apply", (runner, entry, progress, token) => runner.ApplyPlanAsync(entry, turn, progress, token), resolveCrash: false);
    }

    /// <summary><c>Change the request</c>: drops the plan. Never throws.</summary>
    public void DropPlan(Game game, int turn, string? job = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        if (IsRunning(game.Id) || _jobs.ResultOf(game.Id, job) is not { } result)
        {
            return;
        }

        try
        {
            _factory.Create(game, new GenerationJobEntry(result.Folder, result.Job)).DropPlan(new GenerationJobEntry(result.Folder, result.Job), turn);
            SetProblem(game.Id, result.Job.Id, null);
        }
        catch (Exception e) when (e is FixException or InvalidOperationException)
        {
            Fail(game.Id, result.Job.Id, e);
        }

        Changed?.Invoke(this, game.Id);
    }

    /// <summary><c>Go back to it</c>: makes draft <paramref name="number"/> current again. Never throws.</summary>
    public bool GoBack(GameId game, int number, string? job = null)
    {
        if (IsRunning(game) || _jobs.ResultOf(game, job) is not { } result)
        {
            return false;
        }

        try
        {
            FixRunner.GoBack(new GenerationJobEntry(result.Folder, result.Job), number, _store, _time);
            SetProblem(game, result.Job.Id, null);
            _logger.LogInformation("Fix: {Game} went back to draft {Draft}", game, number);
        }
        catch (FixException e)
        {
            Fail(game, result.Job.Id, e);
            Changed?.Invoke(this, game);
            return false;
        }

        _localPacks.Refresh(game);
        Changed?.Invoke(this, game);
        return true;
    }

    /// <summary><c>Stop</c>: the running fix ends, nothing changes.</summary>
    public void Stop(GameId game)
    {
        lock (_lock)
        {
            _running.GetValueOrDefault(game)?.Cancel.Cancel();
        }
    }

    /// <summary>Stops the fix of <paramref name="job"/> when one runs and waits until it ended, so its files can be deleted.</summary>
    public async Task StopAsync(GameId game, string job)
    {
        Running? running;
        lock (_lock)
        {
            running = _running.GetValueOrDefault(game);
            if (running?.Job != job)
            {
                return;
            }

            running.Cancel.Cancel();
        }

        await running.Ended.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _localPacks.Crashed -= OnCrashed;
        _desk.Changed -= OnPermission;
        _quit.Cancel();
        _quit.Dispose();
    }

    /// <summary>Runs one fix action in the background; <c>false</c> when it couldn't start (busy, no result, the agent unknown, disk).</summary>
    private async Task<bool> RunAsync(Game game, string? job, string what, Func<IFixRunner, GenerationJobEntry, IProgress<FixProgress>, CancellationToken, Task<FixTurn>> run, bool resolveCrash)
    {
        if (_jobs.ResultOf(game.Id, job) is not { } result)
        {
            return false;
        }

        var entry = new GenerationJobEntry(result.Folder, result.Job);
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_quit.Token);
        var running = new Running(result.Job.Id, game.Name, cancel);
        bool busy, busyElsewhere;
        lock (_lock)
        {
            busy = !_running.TryAdd(game.Id, running);
            busyElsewhere = busy && _running[game.Id].Job != result.Job.Id;
            if (!busy)
            {
                _problems.Remove((game.Id, result.Job.Id));
            }
        }

        if (busy)
        {
            cancel.Dispose();
            if (busyElsewhere)
            {
                SetProblem(game.Id, result.Job.Id, (FixProblem.Busy, "Another conversation of the game is being fixed."));
                Changed?.Invoke(this, game.Id);
            }

            return false;
        }

        var taskId = $"fix:{result.Job.Id}";
        _activity.SetTask(new ActivityTask(taskId, ActivityTaskKind.Generation, game.Id, game.Name,
            _localizer.Format(nameof(Strings.Fix_Activity_Task), LanguageNames.Native(result.Job.Language)), null, null, _time.GetUtcNow())
        {
            Cancel = () => Stop(game.Id),
        });
        Changed?.Invoke(this, game.Id);
        var progress = new SyncProgress(p =>
        {
            bool first;
            lock (_lock)
            {
                first = running.Turn is null;
                running.Turn = p.Turn;
                running.Activity = p.Activity.Count > 0 ? p.Activity : [.. p.Steps.Select(s => new FixActivity(FixActivityKind.Step, s))];
            }

            (first ? Changed : Progressed)?.Invoke(this, game.Id);
        });
        var started = false;
        var goOn = false;
        try
        {
            var runner = _factory.Create(game, entry);
            started = true;
            if (resolveCrash)
            {
                _activity.ResolveGame(game.Id, e => e.Kind == ActivityEventKind.TranslationCrashed);
            }

            var turn = await Task.Run(() => run(runner, entry, progress, cancel.Token), cancel.Token).ConfigureAwait(false);
            goOn = turn.Outcome is FixTurnOutcome.Changed or FixTurnOutcome.Answered;
            _logger.LogInformation("Fix ({What}) of {Game}: {Outcome}", what, game.Id, turn.Outcome);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Fix ({What}) of {Game} stopped", what, game.Id);
        }
        catch (Exception e) when (e is FixException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "Fix ({What}) of {Game} didn't run", what, game.Id);
            Fail(game.Id, result.Job.Id, e);
            started = started && e is not FixException { Problem: FixProblem.Busy or FixProblem.BadRequest or FixProblem.NoPack };
        }
        finally
        {
            FixRequest? next;
            lock (_lock)
            {
                _running.Remove(game.Id);
                next = goOn && !_quit.IsCancellationRequested ? TakeQueuedLocked(game.Id, result.Job.Id) : null;
            }

            cancel.Dispose();
            _activity.EndTask(taskId);
            running.Ended.TrySetResult();
            _localPacks.Refresh(game.Id);
            if (next is not null)
            {
                // What the player wrote meanwhile: the conversation goes straight on with it.
                _ = SendAsync(game, next.Text, next.Attachments, result.Job.Id);
            }

            Changed?.Invoke(this, game.Id);
        }

        return started;
    }

    private void OnPermission(object? sender, AgentPermissionRequest request)
    {
        if (_desk.Of(request.Game, request.Job) is { } waiting)
        {
            string? name;
            lock (_lock)
            {
                name = _running.GetValueOrDefault(request.Game)?.GameName;
            }

            _activity.Add(ActivityEvent.Create(ActivityEventKind.AgentAsks, _time.GetUtcNow()) with
            {
                Game = request.Game,
                GameName = name,
                Key = $"agent-asks:{request.Job}:{waiting.Id}:{_time.GetUtcNow().ToUnixTimeMilliseconds()}",
            });
        }
        else
        {
            _activity.ResolveGame(request.Game, e => e.Kind == ActivityEventKind.AgentAsks);
        }

        Progressed?.Invoke(this, request.Game);
    }

    private void OnCrashed(object? sender, LocalPack pack)
    {
        var game = pack.Manifest.Game;
        if (_jobs.ResultOf(game, pack.Report.Job) is not { } result || pack.Report.Crash is not { } crash)
        {
            return;
        }

        _activity.Add(ActivityEvent.Create(ActivityEventKind.TranslationCrashed, crash.At) with
        {
            Game = game,
            GameName = result.Job.GameName,
            PackTitle = pack.Manifest.Title,
            Detail = Math.Max(1, Math.Round(crash.Lasted.TotalSeconds)).ToString(CultureInfo.InvariantCulture),
            Key = $"translation-crashed:{result.Job.Id}:{pack.Report.DraftNumber}:{crash.At.ToUnixTimeSeconds()}",
        });
        Changed?.Invoke(this, game);
    }

    private void Recover(GenerationJobEntry entry)
    {
        lock (_lock)
        {
            if (!_recovered.Add(entry.Folder))
            {
                return;
            }
        }

        if (FixRunner.Recover(entry, _time))
        {
            _logger.LogInformation("Fix of {Game} interrupted earlier: the job was put back", entry.Job.Game);
        }
    }

    private void Fail(GameId game, string job, Exception e) =>
        SetProblem(game, job, (e switch
        {
            FixException f => f.Problem,
            InvalidOperationException => FixProblem.Agent,
            _ => FixProblem.Disk,
        }, e.Message));

    private void SetProblem(GameId game, string job, (FixProblem Kind, string Message)? problem)
    {
        lock (_lock)
        {
            if (problem is { } p)
            {
                _problems[(game, job)] = p;
            }
            else
            {
                _problems.Remove((game, job));
            }
        }
    }

    private sealed class Running(string job, string gameName, CancellationTokenSource cancel)
    {
        public string Job { get; } = job;

        public string GameName { get; } = gameName;

        /// <summary>Completed once the fix ended and left the job's files.</summary>
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Cancel { get; } = cancel;

        public int? Turn { get; set; }

        public IReadOnlyList<FixActivity> Activity { get; set; } = [];
    }

    /// <summary>Reports at once on the reporting thread (no captured context: the UI goes through <see cref="Changed"/>).</summary>
    private sealed class SyncProgress(Action<FixProgress> report) : IProgress<FixProgress>
    {
        public void Report(FixProgress value) => report(value);
    }
}
