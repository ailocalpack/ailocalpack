using System.Text.Json;
using System.Text.Json.Serialization;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Core.Generation;

/// <summary>
/// The agent's own session of a job (_One session per conversation_ in <c>docs/generation.md</c>): every run that belongs
/// to the conversation (the agent's own reader, a repair, each request in Fix with AI) goes on in it, so the agent
/// remembers what was said and done and the app sends only what is new.
/// </summary>
/// <param name="Agent">The adapter it belongs to; another agent starts its own.</param>
/// <param name="Id">The agent's session ID.</param>
/// <param name="Rules">Fingerprints of the instructions the session was given, so only changed ones are said again.</param>
/// <param name="Turn">The last request of the player it got (<see cref="FixTurn.Id"/>); 0 = none yet.</param>
/// <param name="Draft">The draft that was current then.</param>
/// <param name="Used">When it last ran.</param>
public sealed record AgentSession(string Agent, string Id, IReadOnlyList<string> Rules, int Turn, int Draft, DateTimeOffset Used);

/// <summary>
/// <c>session.json</c> of a job folder. Never throws: a missing, broken or newer file reads as no session (the next run
/// starts one with a summary of the conversation), and a failed write only costs that.
/// </summary>
public static class AgentSessionFile
{
    private const int SchemaVersion = 1;

    public static string PathIn(string jobFolder) => Path.Combine(jobFolder, "session.json");

    /// <summary>The session of <paramref name="agent"/>, or <c>null</c>.</summary>
    public static AgentSession? Read(string jobFolder, string agent)
    {
        try
        {
            var path = PathIn(jobFolder);
            return File.Exists(path)
                && JsonSerializer.Deserialize(File.ReadAllBytes(path), AgentSessionJsonContext.Default.AgentSessionJson)
                    is { SchemaVersion: SchemaVersion, Agent: { } owner, Id: { Length: > 0 } id } json && owner == agent
                ? new AgentSession(owner, id, [.. (json.Rules ?? []).OfType<string>()], Math.Max(0, json.Turn), Math.Max(1, json.Draft), json.Used)
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void Write(string jobFolder, AgentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        try
        {
            var json = new AgentSessionJson(SchemaVersion, session.Agent, session.Id, session.Rules, session.Turn, session.Draft, session.Used.ToUniversalTime());
            AtomicFile.WriteAllBytes(PathIn(jobFolder), JsonSerializer.SerializeToUtf8Bytes(json, AgentSessionJsonContext.Default.AgentSessionJson));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void Delete(string jobFolder)
    {
        try
        {
            File.Delete(PathIn(jobFolder));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal sealed record AgentSessionJson(int SchemaVersion, string? Agent, string? Id, IReadOnlyList<string?>? Rules, int Turn, int Draft, DateTimeOffset Used);

[JsonSourceGenerationOptions(WriteIndented = true, NewLine = "\n", PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentSessionJson))]
internal sealed partial class AgentSessionJsonContext : JsonSerializerContext;
