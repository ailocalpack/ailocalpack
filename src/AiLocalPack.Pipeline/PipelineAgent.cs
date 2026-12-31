using System.Globalization;
using AiLocalPack.Agents;
using AiLocalPack.Core.Generation;

namespace AiLocalPack.Pipeline;

/// <summary>How a stage's agent run ended.</summary>
/// <param name="Stop">The step's result when the run didn't succeed (missing, signed out, limit, failed); <c>null</c> = succeeded.</param>
/// <param name="Reply">The agent's final answer, when it gave one.</param>
public sealed record PipelineAgentResult(GenerationStepResult? Stop, string? Reply)
{
    public bool Succeeded => Stop is null;
}

/// <summary>A system prompt in place of the run's usual one, with its values.</summary>
public sealed record AgentSystemPrompt(PromptTemplate Template, IReadOnlyDictionary<string, string> Values);

/// <summary>What a run may do besides the usual (task 75's fix runs): its own system prompt, every event seen as it comes, its transcript's name.</summary>
/// <param name="Transcript">The transcript is <c>logs/agent-&lt;name&gt;.jsonl</c> instead of the stage's.</param>
/// <param name="TestRuns">Offer the toolkit server's <c>test_run</c> with this many game runs (a fix with AI), or <c>null</c>.</param>
/// <param name="Conversation">The run goes on in the job's one agent session (<see cref="AgentConversationRun"/>); <c>null</c> = a session of its own.</param>
/// <param name="AppTools">What the app itself does for the agent while it runs (play the game, show the screen, ask the player).</param>
/// <param name="More">Further parts of the system prompt, after the usual ones.</param>
public sealed record AgentRunExtras(
    AgentSystemPrompt? System = null,
    Action<AgentEvent>? OnEvent = null,
    string? Transcript = null,
    int? TestRuns = null,
    AgentConversationRun? Conversation = null,
    AgentAppToolsOffer AppTools = default,
    IReadOnlyList<AgentSystemPrompt>? More = null);

/// <summary>
/// A run that belongs to the job's conversation (_One session per conversation_): it resumes the agent's session
/// (<see cref="AgentSessionFile"/>) when there is one, so the agent knows what was said and done before, and leaves it to
/// the next run. When the session is gone the run starts a new one with its full prompt.
/// </summary>
/// <param name="Next">The prompt when the session already got a request of the player: only what is new. <c>null</c> = the run's own prompt either way.</param>
/// <param name="Values">Its values.</param>
/// <param name="Turn">The player's request it brings (<see cref="FixTurn.Id"/>); <c>null</c> = none.</param>
/// <param name="Draft">The draft that is current now; <c>null</c> = none yet.</param>
public sealed record AgentConversationRun(PromptTemplate? Next = null, IReadOnlyDictionary<string, string>? Values = null, int? Turn = null, int? Draft = null)
{
    /// <summary>The conversation is shortened to a summary once it holds about this many tokens.</summary>
    public const int CompactAt = 120_000;
}

/// <summary>
/// A run in the agent's own workspace (task 57, a game the toolkit can't read): the job's <c>agent/</c> folder as the
/// working folder, reading files, editing them and running commands there (each adapter's sandbox keeps writes inside
/// it and has no network), the <see cref="PromptTemplate.SystemScripts"/> system prompt; the toolkit server still reads
/// the game folder (read only). With a translation installed in the game folder (<paramref name="Installed"/>, a draft
/// tried before a fix) the workspace gets <c>installed.json</c> (<see cref="InstalledFile"/>: where the game's own
/// versions of the files it replaced are, which files it added) and the system prompt <see cref="PromptTemplate.SystemInstalled"/>,
/// so the agent's scripts read the game's text, not the translation; without one a stale <c>installed.json</c> is deleted.
/// </summary>
/// <param name="Scripts">The agent's own scripts read and rebuild the game (an unknown engine); else a workspace for a toolkit game's conversation.</param>
public sealed record AgentWorkspace(string Folder, InstalledOriginals? Installed = null, bool Scripts = true)
{
    /// <summary>The file in the workspace naming an installed translation's files.</summary>
    public const string InstalledFile = "installed.json";

    private static readonly System.Text.Json.JsonSerializerOptions InstalledJson = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Writes (or deletes) <see cref="InstalledFile"/> for <see cref="Installed"/>.</summary>
    /// <exception cref="IOException">The file can't be written or deleted.</exception>
    /// <exception cref="UnauthorizedAccessException">The file can't be written or deleted.</exception>
    internal void WriteInstalled(string gameFolder)
    {
        var path = Path.Combine(Folder, InstalledFile);
        if (Installed is not { IsEmpty: false } installed)
        {
            File.Delete(path);
            return;
        }

        var originals = new SortedDictionary<string, string>(installed.Restored.ToDictionary(), StringComparer.Ordinal);
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { gameFolder, originals, added = installed.Added.Order(StringComparer.Ordinal).ToList() },
            InstalledJson);
        Core.Storage.AtomicFile.WriteAllBytes(path, bytes);
    }

    public static IReadOnlySet<AgentBuiltinTool> Tools { get; } =
        new HashSet<AgentBuiltinTool> { AgentBuiltinTool.ReadFiles, AgentBuiltinTool.EditFiles, AgentBuiltinTool.RunCommands };
}

/// <summary>
/// Runs the job's agent for a stage: finds the program and checks its sign-in first (a signed-out Codex retries for half
/// a minute before saying so), then runs it headless in the job's agent folder with the toolkit server as its only tools
/// (no built-in file, edit or shell tools), the <see cref="PromptTemplate.System"/> prompt appended and the job's model.
/// Every event goes to <c>logs/agent-&lt;stage&gt;.jsonl</c> (<see cref="AgentEventJson"/>) and a readable line of each
/// message, tool call, tool error and the usage to the job log; the usage is also summed into <c>progress.json</c>
/// (<see cref="PipelineProgressFile"/>). A cancelled run throws <see cref="OperationCanceledException"/>.
/// </summary>
/// <param name="limits">Where the agent's usage windows are kept for the chat; <c>null</c> = only in the job's progress.</param>
public sealed class PipelineAgent(IAgentAdapter adapter, ToolkitServerProgram server, AgentLimits? limits = null)
{
    private const int LogTextLength = 400;

    // Translate chunks running side by side append to the same transcript.
    private static readonly Lock TranscriptGate = new();

    public string Id => adapter.Id;

    public string DisplayName => adapter.DisplayName;

    /// <summary>What the installed agent can do (<see cref="AgentAbilities.Default"/> when it isn't installed: the run says so).</summary>
    public async Task<AgentAbilities> AbilitiesAsync(CancellationToken cancellationToken) =>
        await adapter.DetectAsync(cancellationToken).ConfigureAwait(false) is { } installation ? adapter.AbilitiesOf(installation) : AgentAbilities.Default;

    public async Task<PipelineAgentResult> RunAsync(
        GenerationStepContext context,
        PromptTemplate prompt,
        IReadOnlyDictionary<string, string> values,
        string gameName,
        CancellationToken cancellationToken,
        AgentWorkspace? workspace = null,
        string? logTag = null,
        IReadOnlySet<AgentBuiltinTool>? extraTools = null,
        AgentRunExtras? extras = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(values);
        var task = prompt.Render(values);
        string gameFolder;
        try
        {
            gameFolder = context.GameFolder;
        }
        catch (GenerationFileException e)
        {
            return Stop(context, logTag, new GenerationStepResult.Failed(GenerationFailureKind.Disk, e.Message));
        }

        var systemTemplate = extras?.System?.Template ?? (workspace is null ? PromptTemplate.System : PromptTemplate.SystemScripts);
        var system = extras?.System is { } own ? own.Template.Render(own.Values)
            : workspace is null
            ? PromptTemplate.System.Render(PromptValues.System(gameName, context.Job.Language))
            : PromptTemplate.SystemScripts.Render(PromptValues.SystemScripts(gameName, context.Job.Language, gameFolder));
        var parts = new List<string> { system };
        string? brief;
        try
        {
            brief = BriefFor(context);
        }
        catch (GenerationFileException e)
        {
            return Stop(context, logTag, new GenerationStepResult.Failed(GenerationFailureKind.Disk, $"{e.Message}; run the Study stage again."));
        }

        if (brief is not null)
        {
            parts.Add(PromptTemplate.SystemBrief.Render(PromptValues.SystemBrief(brief)));
        }

        var references = ReferencesFor(context, workspace, extras);
        if (references is not null)
        {
            var files = context.Job.Stage == GenerationStage.Extract ? references.TouchedFiles : null;
            parts.Add(PromptTemplate.SystemReferences.Render(PromptValues.SystemReferences(gameName, context.Job.Language, references, files)));
        }

        var more = extras?.More ?? [];
        parts.AddRange(more.Select(m => m.Template.Render(m.Values)));

        var choice = ModelFor(context.Job, Id, workspace is { Scripts: true });
        if (await adapter.DetectAsync(cancellationToken).ConfigureAwait(false) is not { } installation)
        {
            return Stop(context, logTag, new GenerationStepResult.Failed(
                GenerationFailureKind.AgentMissing, $"{adapter.DisplayName} isn't installed: install it in Settings → AI agents."));
        }

        var auth = await adapter.GetAuthStatusAsync(installation, cancellationToken).ConfigureAwait(false);
        if (auth.State == AgentAuthState.SignedOut)
        {
            return Stop(context, logTag, new GenerationStepResult.Failed(
                GenerationFailureKind.SignedOut, $"{adapter.DisplayName} isn't signed in: sign in in Settings → AI agents."));
        }

        // Never the game folder: the agent works in the job's agent/ folder (only its own commands write there, for an
        // unknown engine) and reads the game through the toolkit server (_Live game folder_).
        var workingFolder = workspace?.Folder ?? context.Files.AgentFolder;
        try
        {
            Directory.CreateDirectory(workingFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Stop(context, logTag, new GenerationStepResult.Failed(GenerationFailureKind.Disk, $"The agent's working folder {workingFolder} can't be made: {e.Message}"));
        }

        if (workspace is not null)
        {
            try
            {
                workspace.WriteInstalled(gameFolder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Stop(context, logTag, new GenerationStepResult.Failed(GenerationFailureKind.Disk, $"The agent's workspace can't be prepared: {e.Message}"));
            }

            if (workspace.Installed is { IsEmpty: false } installed)
            {
                parts.Add(PromptTemplate.SystemInstalled.Render(PromptValues.SystemInstalled(installed.Restored.Count, installed.Added.Count)));
            }
        }

        var conversation = extras?.Conversation;
        var session = conversation is null ? null : AgentSessionFile.Read(context.Folder, adapter.Id);
        var appTools = extras?.AppTools ?? default;
        var fresh = new AgentRunRequest(task, workingFolder)
        {
            SystemPrompt = string.Join("\n\n", parts),
            BuiltinTools = Tools(workspace, extraTools),
            McpServers = [server.For(gameFolder, context.Folder, context.Job.Language, context.Job.Options.Reader, extras?.TestRuns, appTools)],
            Model = choice.Model,
            Effort = choice.Effort,
            AllowUnsandboxed = workspace is not null && context.Job.Options.Unsandboxed,
            CompactAt = conversation is null ? null : AgentConversationRun.CompactAt,
            PermissionTool = appTools.Permissions ? $"mcp__{Mcp.ToolkitServerLaunch.AgentServerName}__{Mcp.AppTools.PermissionTool}" : null,
            ReadOnlyFolders = workspace is not null ? [gameFolder] : [],
        };
        var request = session is null ? fresh : fresh with { Prompt = NextPrompt(session, conversation!, task, parts), ResumeSessionId = session.Id };
        Log(context, logTag, $"Agent {adapter.Id} {installation.Version ?? "(version unknown)"} ({installation.Source}), prompt {prompt.Label} + {systemTemplate.Label}"
            + (brief is null ? "" : $" + {PromptTemplate.SystemBrief.Label}")
            + (references is null ? "" : $" + {PromptTemplate.SystemReferences.Label} ({references.Packs.Count} packs)")
            + string.Concat(more.Select(m => $" + {m.Template.Label}"))
            + (workspace?.Installed is { IsEmpty: false } shown ? $" + {PromptTemplate.SystemInstalled.Label} ({shown.Restored.Count} files replaced, {shown.Added.Count} added by the installed translation)" : "")
            + (workspace is null ? "" : $", in its workspace {workspace.Folder} with file and command tools")
            + (request.AllowUnsandboxed ? " (without a sandbox where it can't start, as the player allowed)" : "")
            + (extraTools is { Count: > 0 } ? $", with {string.Join(", ", extraTools.Order())}" : "")
            + (session is null ? "" : $", in the conversation's session {session.Id}")
            + $", quality {context.Job.Options.Quality.ToString().ToLowerInvariant()}"
            + (request.Model is { } model ? $", model {model}" : "")
            + (request.Effort is { } effort ? $", effort {effort.ToString().ToLowerInvariant()}." : "."));
        var transcript = Transcript(context, extras?.Transcript);
        var usage = new List<AgentUsage>();
        var seenModel = request.Model;
        try
        {
            var opened = false;
            var refused = false;
            var lost = false;
            Task<AgentStepOutcome> Run(AgentRunRequest one) => AgentStepRun.RunAsync(
                adapter,
                installation,
                one,
                e =>
                {
                    opened |= e is AgentSessionStarted or AgentMessage or AgentToolCall;
                    lost |= e is AgentError { Kind: AgentErrorKind.SessionLost };
                    refused |= e is AgentError { Kind: AgentErrorKind.StartFailed or AgentErrorKind.SignedOut or AgentErrorKind.SandboxUnavailable };
                    if (conversation is not null && e is AgentSessionStarted { SessionId: { Length: > 0 } id })
                    {
                        // Kept as soon as it is known: a stopped run's session goes on too.
                        AgentSessionFile.Write(context.Folder, new AgentSession(
                            adapter.Id, id, [.. parts.Select(Fingerprint)], conversation.Turn ?? session?.Turn ?? 0, conversation.Draft ?? session?.Draft ?? 1, context.Time.GetUtcNow()));
                    }

                    if (e is AgentUsage u)
                    {
                        usage.Add(u);
                    }
                    else if (e is AgentSessionStarted { Model: { } started })
                    {
                        seenModel = started;
                    }
                    else if (e is AgentLimitStatus status)
                    {
                        // Shown while the run goes on (the progress card's limit box), so written at once.
                        PipelineProgressFile.Update(context.Files, p => p with { Limit = new AgentLimitInfo(status.Used, status.Window, status.ResetsAt) });
                        limits?.Report(adapter.Id, status);
                    }

                    Record(context, logTag, transcript, e);
                    extras?.OnEvent?.Invoke(e);
                },
                cancellationToken);
            var outcome = await Run(request).ConfigureAwait(false);
            if (session is not null && outcome.Stop is GenerationStepResult.Failed && (lost || (!opened && !refused)))
            {
                // The agent cleaned it up, or it was deleted: a new one, told what the conversation was about.
                Log(context, logTag, $"The agent's session {session.Id} can't be continued; a new one starts with a summary of the conversation.");
                AgentSessionFile.Delete(context.Folder);
                session = null;
                outcome = await Run(fresh).ConfigureAwait(false);
            }

            return new PipelineAgentResult(outcome.Stop, outcome.Done.Result);
        }
        finally
        {
            PipelineProgressFile.Update(context.Files, p => p with
            {
                Usage = p.Usage.Add(usage),
                Agent = new AgentRunInfo(installation.Version ?? p.Agent?.Version, seenModel ?? p.Agent?.Model),
            });
        }
    }

    /// <summary>
    /// What a resumed session is told: instructions it wasn't given yet (an agent keeps the system prompt its session
    /// started with, so they go into the message), then the new request.
    /// </summary>
    private static string NextPrompt(AgentSession session, AgentConversationRun conversation, string task, List<string> parts)
    {
        var next = session.Turn > 0 && conversation.Next is { } template ? template.Render(conversation.Values ?? new Dictionary<string, string>()) : task;
        var unknown = parts.Where(p => !session.Rules.Contains(Fingerprint(p), StringComparer.Ordinal)).ToList();
        return unknown.Count == 0
            ? next
            : $"Instructions for this conversation from here on (where they differ from earlier ones, these count):\n\n{string.Join("\n\n", unknown)}\n\n---\n\n{next}";
    }

    private static string Fingerprint(string text) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16];

    /// <summary>
    /// The model of a run: the job's <see cref="GenerationOptions.Model"/> when the player named one (CLI <c>--model</c>),
    /// else <see cref="AgentModels"/> for the job's quality; the agent's own scripts (unknown engines) always run with the
    /// Balanced choice.
    /// </summary>
    public static AgentModelChoice ModelFor(GenerationJob job, string agentId, bool scripts)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Options.Model is { } model)
        {
            return new AgentModelChoice(model, null);
        }

        return scripts ? AgentModels.ForExtraction(agentId) : AgentModels.For(agentId, job.Options.Quality);
    }

    /// <summary>The game brief a run gets: a Thorough job's Glossary and Translate runs, once Study wrote it.</summary>
    private static string? BriefFor(GenerationStepContext context) =>
        context.Job.Options.Studies && context.Job.Stage is GenerationStage.Glossary or GenerationStage.Translate
            ? context.Files.ReadBrief()
            : null;

    /// <summary>
    /// The reference packs a run hears about: a job with references, in its Glossary and Translate runs, an Extract run
    /// with the agent's own code, and fix runs. <c>null</c> otherwise.
    /// </summary>
    private static ReferenceSet? ReferencesFor(GenerationStepContext context, AgentWorkspace? workspace, AgentRunExtras? extras)
    {
        if (context.Job.Options.References is not { Count: > 0 })
        {
            return null;
        }

        var wanted = extras?.System?.Template == PromptTemplate.SystemFix
            || (extras?.System is null && context.Job.Stage is GenerationStage.Glossary or GenerationStage.Translate)
            || (workspace is not null && context.Job.Stage == GenerationStage.Extract);
        return wanted && context.Files.ReadReferences() is { IsEmpty: false } set ? set : null;
    }

    private static HashSet<AgentBuiltinTool> Tools(AgentWorkspace? workspace, IReadOnlySet<AgentBuiltinTool>? extra)
    {
        var tools = workspace is null ? new HashSet<AgentBuiltinTool>() : new HashSet<AgentBuiltinTool>(AgentWorkspace.Tools);
        if (extra is not null)
        {
            tools.UnionWith(extra);
        }

        return tools;
    }

    private static PipelineAgentResult Stop(GenerationStepContext context, string? logTag, GenerationStepResult.Failed failed)
    {
        Log(context, logTag, failed.Message);
        return new PipelineAgentResult(failed, null);
    }

    private static string Transcript(GenerationStepContext context, string? name)
    {
        var logs = Path.Combine(context.Folder, "logs");
        Directory.CreateDirectory(logs);
        return Path.Combine(logs, $"agent-{name ?? context.Job.Stage.ToString().ToLowerInvariant()}.jsonl");
    }

    /// <summary>A job log line, after <c>logTag: </c> when runs go side by side (Translate chunks).</summary>
    private static void Log(GenerationStepContext context, string? logTag, string line) =>
        context.Log(logTag is null ? line : $"{logTag}: {line}");

    private static void Record(GenerationStepContext context, string? logTag, string transcript, AgentEvent e)
    {
        lock (TranscriptGate)
        {
            try
            {
                File.AppendAllText(transcript, AgentEventJson.Write(e) + "\n");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort, like the job log.
            }
        }

        var line = e switch
        {
            AgentSessionStarted s => $"Agent session {s.SessionId}" + (s.Model is { } m ? $" ({m})." : "."),
            AgentMessage m => $"Agent: {Short(m.Text)}",
            AgentToolCall c => $"Tool call: {c.Name}",
            AgentToolResult { IsError: true } r => $"Tool error: {Short(r.Output)}",
            AgentUsage u => string.Create(CultureInfo.InvariantCulture, $"Usage: {u.InputTokens} input, {u.OutputTokens} output, {u.CacheReadTokens} cache read, {u.CacheWriteTokens} cache write tokens")
                + (u.CostUsd is { } cost ? string.Create(CultureInfo.InvariantCulture, $", ${cost:0.####}.") : "."),
            AgentLimitReached l => $"Agent limit reached" + (l.ResetsAt is { } at ? $", resets at {at:u}." : "."),
            AgentLimitStatus st => string.Create(CultureInfo.InvariantCulture, $"Agent usage: {st.Used:P0} of the {st.Window ?? "current"} window used."),
            AgentError error => $"Agent error ({error.Kind}): {Short(error.Message)}",
            AgentDone d => $"Agent run ended: {d.Outcome}" + (d.Message is { } message ? $" ({Short(message)})." : "."),
            _ => null,
        };
        if (line is not null)
        {
            Log(context, logTag, line);
        }
    }

    private static string Short(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= LogTextLength ? flat : flat[..LogTextLength] + "…";
    }
}
