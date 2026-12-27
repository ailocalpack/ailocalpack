using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Packs;
using AiLocalPack.Desktop.Generation;
using AiLocalPack.Pipeline;
using AiLocalPack.Toolkit.Engines;
using AiLocalPack.Toolkit.Generation;

namespace AiLocalPack.Desktop.Tests.Generation;

/// <summary>
/// The start form's estimate as the test sets it. By default every game is a Unity game the toolkit reads: 1,200 strings,
/// 3 GB of job files with 120 GB free. Every call is counted.
/// </summary>
internal sealed class FakeEstimates : IGenerationEstimates
{
    public const long Gb = 1024L * 1024 * 1024;

    public Func<Game, CancellationToken, Task<GenerationSizeEstimate>> Estimate { get; set; } = (_, _) => Task.FromResult(Of());

    public int Calls { get; private set; }

    /// <summary>The update base table of the last call (task 56), <c>null</c> for a new translation.</summary>
    public StringTable? LastBase { get; private set; }

    /// <summary>The reader the last call asked for, <c>null</c> = the detected engine's.</summary>
    public string? LastReader { get; private set; }

    /// <summary>An estimate: the text from the toolkit (or a guess), the copy and the disk.</summary>
    public static GenerationSizeEstimate Of(
        int strings = 1_200,
        long words = 9_000,
        TextSizeSource source = TextSizeSource.Toolkit,
        EngineKind? engine = null,
        long neededBytes = 3 * Gb,
        long? freeBytes = 120 * Gb,
        string? toolkitError = null)
    {
        var basis = source == TextSizeSource.Toolkit ? EstimateBasis.Toolkit : EstimateBasis.FileSizes;
        var work = GenerationEstimateModel.Estimate(new TextSize(strings, words, words * 6), basis);
        return new GenerationSizeEstimate(
            engine ?? new EngineKind(GameEngine.Unity, "mono"),
            source,
            null,
            toolkitError,
            work,
            new JobSpace(neededBytes, freeBytes),
            0);
    }

    public Task<GenerationSizeEstimate> EstimateAsync(Game game, StringTable? updateBase, string? reader, CancellationToken cancellationToken)
    {
        Calls++;
        LastBase = updateBase;
        LastReader = reader;
        return Estimate(game, cancellationToken);
    }
}

/// <summary>
/// Stage handlers for tests, so no test runs the real pipeline: by default every stage holds its step until the job
/// is stopped (the job stays running at Setup); <see cref="Hold"/> = <c>false</c> lets every stage finish at once.
/// The jobs the factory made stages for are recorded.
/// </summary>
internal sealed class FakeGenerationStages : IGenerationStagesFactory
{
    public bool Hold { get; set; } = true;

    /// <summary>Thrown by <see cref="Create"/> instead of making stages (the app's own path unknown).</summary>
    public Exception? Refuse { get; set; }

    public List<GenerationJob> Jobs { get; } = [];

    /// <summary>What a stage's step ends with instead of finishing (a limit, a failure); <c>null</c> = it finishes.</summary>
    public Func<GenerationStage, GenerationStepResult?>? Results { get; set; }

    public GenerationStages Create(Game game, GenerationJobEntry entry)
    {
        if (Refuse is { } e)
        {
            throw e;
        }

        Jobs.Add(entry.Job);
        return new GenerationStages(GenerationSteps.StudyStages.Select(stage => (IGenerationStage)new HeldStage(stage, Hold, Results)));
    }

    private sealed class HeldStage(GenerationStage stage, bool hold, Func<GenerationStage, GenerationStepResult?>? results) : IGenerationStage
    {
        public GenerationStage Stage => stage;

        public async Task<GenerationStepResult> RunStepAsync(GenerationStepContext context, CancellationToken cancellationToken)
        {
            if (hold)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (results?.Invoke(stage) is { } result)
            {
                return result;
            }

            return stage switch
            {
                GenerationStage.Extract => new GenerationStepResult.StageDone(new GenerationCounters(10, 0, 1, 0)),
                GenerationStage.Translate => new GenerationStepResult.ChunkDone(10),
                _ => new GenerationStepResult.StageDone(),
            };
        }
    }
}

/// <summary>The update's base pack as the test sets it (task 56); by default no update is possible (nothing to build on).</summary>
internal sealed class FakeUpdateBases : IUpdateBases
{
    public Func<Game, string, Task<UpdateBaseLoad?>> Load { get; set; } = (_, _) => Task.FromResult<UpdateBaseLoad?>(null);

    public int Calls { get; private set; }

    public Task<UpdateBaseLoad?> LoadAsync(Game game, string language, CancellationToken cancellationToken)
    {
        Calls++;
        return Load(game, language);
    }
}

/// <summary>
/// Fixes with AI for tests (task 75), so no test runs an agent: a request is recorded and kept in the job's
/// <c>fix/state.json</c> as the real runner keeps it, with the answer <see cref="Answer"/> gives (by default the agent
/// only replies "Done."); <see cref="Hold"/> keeps the run going (a step reported) until it is stopped or released.
/// </summary>
internal sealed class FakeFixRunners(TimeProvider time) : IFixRunnerFactory, IFixRunner
{
    private TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<FixRequest> Requests { get; } = [];

    /// <summary>The conversation each request went to.</summary>
    public List<GenerationJobEntry> Entries { get; } = [];

    public bool Hold { get; set; }

    /// <summary>The agent's turn for a request (its ID given); <c>null</c> = a plain answer.</summary>
    public Func<int, FixRequest, FixTurn>? Answer { get; set; }

    public List<int> Applied { get; } = [];

    public void Release() => _release.TrySetResult();

    /// <summary>Thrown by <see cref="Create"/> (the job's agent unknown to this version).</summary>
    public Exception? Refuse { get; set; }

    public IFixRunner Create(Game game, GenerationJobEntry entry) => Refuse is { } e ? throw e : this;

    /// <summary>What the running agent did, reported when a request comes.</summary>
    public IReadOnlyList<FixActivity> Activity { get; set; } = [];

    public async Task<FixTurn> SendAsync(GenerationJobEntry entry, FixRequest request, IProgress<FixProgress>? progress, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        Entries.Add(entry);
        var files = new FixFiles(entry.Folder);
        var state = files.Read();
        var player = FixTurn.FromPlayer(state.NextTurnId, time.GetUtcNow(), request.Text, request.Attachments);
        state = state.With(player);
        files.Write(state);
        var id = state.NextTurnId;
        progress?.Report(new FixProgress(id, ["search"], null) { Activity = Activity });
        if (Hold)
        {
            await _release.Task.WaitAsync(cancellationToken);
        }

        var turn = Answer?.Invoke(id, request) ?? new FixTurn(id, FixTurnKind.Agent, time.GetUtcNow(), "Done.", [], ["search"], [], FixTurnOutcome.Answered);
        files.Write(state.With(turn));
        return turn;
    }

    public Task<FixTurn> ApplyPlanAsync(GenerationJobEntry entry, int turnId, IProgress<FixProgress>? progress, CancellationToken cancellationToken)
    {
        Applied.Add(turnId);
        var files = new FixFiles(entry.Folder);
        var state = files.Read();
        var turn = state.Turns.Single(t => t.Id == turnId);
        var applied = turn with { Plan = turn.Plan! with { State = FixPlanState.Applied } };
        files.Write(state.With(applied));
        return Task.FromResult(applied);
    }

    public FixTurn DropPlan(GenerationJobEntry entry, int turnId)
    {
        var files = new FixFiles(entry.Folder);
        var state = files.Read();
        var turn = state.Turns.Single(t => t.Id == turnId);
        var dropped = turn with { Plan = turn.Plan! with { State = FixPlanState.Dropped } };
        files.Write(state.With(dropped));
        return dropped;
    }
}
