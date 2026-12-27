using AiLocalPack.Core.Generation;

namespace AiLocalPack.Desktop.Generation;

/// <summary>Where the start form's size estimate is.</summary>
public enum EstimateState
{
    Estimating,
    Done,
    Failed,
}

/// <summary>Why <c>Start generation</c> is off; shown under the button.</summary>
public enum GenerationStartBlock
{
    /// <summary>The press is being handled (the job folder is being created).</summary>
    Starting,

    /// <summary>Another conversation of the game isn't finished: one open job per game.</summary>
    JobOpen,

    /// <summary>The game's folder is unreachable (drive unplugged, folder moved).</summary>
    GameUnavailable,

    /// <summary>The chosen agent isn't installed, signed in or recent enough yet.</summary>
    AgentNotReady,

    Estimating,

    EstimateFailed,

    /// <summary>The data drive hasn't room for the job's files.</summary>
    NotEnoughDisk,

    /// <summary>The game needs the AI's own reader, and the chosen agent (one of the player's own models) can't write one.</summary>
    AgentCantWriteReader,
}

/// <summary>
/// What the start form knows when it decides whether a job can start. The engine never blocks: a game the toolkit
/// can't read (unknown engine, switched off on this OS, no tool, or its tool failed on the game) starts with a warning,
/// and the agent writes its own extractor (task 57).
/// </summary>
/// <param name="EnoughDisk">The job's files fit (only meaningful once the estimate is done).</param>
public sealed record GenerationStartInputs(
    bool GameAvailable,
    bool AgentReady,
    EstimateState Estimate,
    bool EnoughDisk,
    bool Starting = false,
    bool NeedsScripts = false,
    bool AgentWritesScripts = true,
    bool JobOpen = false);

/// <summary>
/// The start form's rule (design §6a): <c>Start generation</c> is on only when the agent is ready, the estimate is done,
/// and there is room for the job's files; otherwise the first reason in this order is shown: starting, another
/// job open, game unavailable, agent, estimating, estimate failed, disk.
/// </summary>
public static class GenerationStartRules
{
    /// <summary>Why the job can't start, or <c>null</c> when it can.</summary>
    public static GenerationStartBlock? Resolve(GenerationStartInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Starting)
        {
            return GenerationStartBlock.Starting;
        }

        if (inputs.JobOpen)
        {
            return GenerationStartBlock.JobOpen;
        }

        if (!inputs.GameAvailable)
        {
            return GenerationStartBlock.GameUnavailable;
        }

        if (!inputs.AgentReady)
        {
            return GenerationStartBlock.AgentNotReady;
        }

        return inputs.Estimate switch
        {
            EstimateState.Estimating => GenerationStartBlock.Estimating,
            EstimateState.Failed => GenerationStartBlock.EstimateFailed,
            _ when !inputs.EnoughDisk => GenerationStartBlock.NotEnoughDisk,
            _ when inputs.NeedsScripts && !inputs.AgentWritesScripts => GenerationStartBlock.AgentCantWriteReader,
            _ => null,
        };
    }
}

/// <summary>A step of the five-step header: Setup + the four pipeline stages.</summary>
public enum GenerationStepState
{
    /// <summary>Not reached yet: the stage's own icon.</summary>
    Upcoming,

    /// <summary>The start form: Setup waits for the player to start.</summary>
    Current,

    /// <summary>Running: a spinner.</summary>
    Running,

    Done,

    /// <summary>Waits for the player (glossary review): a pencil.</summary>
    Waiting,

    /// <summary>Paused by the limit or the player, or interrupted.</summary>
    Paused,

    Failed,
}

/// <summary>The header's steps for a job (or the start form when there is none).</summary>
public static class GenerationSteps
{
    /// <summary>Setup, Extract, Glossary, Translate, Build &amp; test.</summary>
    public static IReadOnlyList<GenerationStage> Stages { get; } =
        [GenerationStage.Setup, GenerationStage.Extract, GenerationStage.Glossary, GenerationStage.Translate, GenerationStage.Build];

    /// <summary>A Thorough job's: Setup, Extract, Study, Glossary, Translate, Build &amp; test.</summary>
    public static IReadOnlyList<GenerationStage> StudyStages { get; } =
        [GenerationStage.Setup, GenerationStage.Extract, GenerationStage.Study, GenerationStage.Glossary, GenerationStage.Translate, GenerationStage.Build];

    /// <summary>The steps of a job at <paramref name="quality"/>.</summary>
    public static IReadOnlyList<GenerationStage> For(GenerationQuality quality) =>
        quality == GenerationQuality.Thorough ? StudyStages : Stages;

    /// <summary>
    /// The state of each of <see cref="For"/> the job's quality; <paramref name="job"/> <c>null</c> = the start form, whose
    /// steps follow the quality the player chose (<paramref name="formQuality"/>).
    /// </summary>
    public static IReadOnlyList<GenerationStepState> Of(GenerationJob? job, GenerationQuality formQuality = GenerationQuality.Balanced)
    {
        var stages = For(job?.Options.Quality ?? formQuality);
        if (job is null)
        {
            return [GenerationStepState.Current, .. Enumerable.Repeat(GenerationStepState.Upcoming, stages.Count - 1)];
        }

        if (job.Stage == GenerationStage.Done || job.Status == GenerationJobStatus.Completed)
        {
            return [.. Enumerable.Repeat(GenerationStepState.Done, stages.Count)];
        }

        var current = job.Status switch
        {
            GenerationJobStatus.Running => GenerationStepState.Running,
            GenerationJobStatus.WaitingForReview => GenerationStepState.Waiting,
            GenerationJobStatus.Failed => GenerationStepState.Failed,
            _ => GenerationStepState.Paused,
        };

        // A failure names its stage; the job's stage is the one that runs next otherwise.
        var stage = job.Status == GenerationJobStatus.Failed && job.Failure is { } failure ? failure.Stage : job.Stage;
        var index = stages.ToList().IndexOf(stage);
        return [.. stages.Select((_, i) => i < index ? GenerationStepState.Done : i == index ? current : GenerationStepState.Upcoming)];
    }
}
