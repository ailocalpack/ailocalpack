using System.Text.Json;
using System.Text.Json.Serialization;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Core.Generation;

/// <summary>What the agent asks the player to allow in a conversation.</summary>
public enum AgentPermissionKind
{
    /// <summary>Starting the game, looking at its window and pressing keys and mouse buttons in it.</summary>
    Game,

    /// <summary>A picture of the whole screen, other programs included.</summary>
    Screen,

    /// <summary>Searching the web or opening a page.</summary>
    Web,

    /// <summary>A command on this computer that no sandbox holds.</summary>
    Command,

    /// <summary>Changing a file outside the agent's own folder.</summary>
    File,

    /// <summary>Any other tool of the agent.</summary>
    Other,

    /// <summary>Opening the game again after the openings a request has by itself are used up.</summary>
    MoreGame,
}

/// <summary>One question to the player.</summary>
/// <param name="Detail">What exactly: the command, the address, the file; empty when the kind says it all.</param>
public sealed record AgentPermissionAsk(AgentPermissionKind Kind, string Detail)
{
    /// <summary>
    /// Whether "for this conversation" is offered: not for changing files outside the agent's folder, for tools the app
    /// doesn't know and for more openings of the game, which are asked about each time.
    /// </summary>
    public bool CanRemember => Kind is not (AgentPermissionKind.File or AgentPermissionKind.Other or AgentPermissionKind.MoreGame);
}

public enum AgentPermissionAnswer
{
    /// <summary>No (also when nobody answered in time).</summary>
    Deny,

    /// <summary>This once.</summary>
    Once,

    /// <summary>For the rest of this conversation (kept in the job folder).</summary>
    Conversation,
}

/// <summary>A question only the player can answer (a key of the game, how to reach a scene), asked while the agent works.</summary>
/// <param name="Choices">Short answers to pick from; empty = the player writes one. Another answer can always be written.</param>
public sealed record AgentQuestion(string Text, IReadOnlyList<string> Choices);

/// <summary>Asks the player (a card in the conversation, the CLI's prompt).</summary>
public interface IAgentPermissions
{
    /// <summary>Waits for the player's answer; <paramref name="cancellationToken"/> fires when the agent was stopped.</summary>
    Task<AgentPermissionAnswer> AskAsync(GameId game, string job, AgentPermissionAsk ask, CancellationToken cancellationToken);

    /// <summary>Waits for the player's words; <c>null</c> = they don't know or don't want to answer.</summary>
    Task<string?> QuestionAsync(GameId game, string job, AgentQuestion question, CancellationToken cancellationToken);
}

/// <summary>
/// What the player allowed for a conversation, <c>fix/permissions.json</c>. Never throws: an unreadable file reads as
/// nothing allowed, so the player is asked again.
/// </summary>
public static class AgentPermissionsFile
{
    private const int SchemaVersion = 1;

    public static string PathIn(string jobFolder) => Path.Combine(jobFolder, "fix", "permissions.json");

    public static IReadOnlySet<AgentPermissionKind> Read(string jobFolder)
    {
        try
        {
            var path = PathIn(jobFolder);
            if (File.Exists(path) && JsonSerializer.Deserialize(File.ReadAllBytes(path), AgentPermissionsJsonContext.Default.AgentPermissionsJson) is { SchemaVersion: SchemaVersion, Allowed: { } allowed })
            {
                return allowed.Where(a => a is not null && !char.IsDigit(a[0]) && Enum.TryParse<AgentPermissionKind>(a, ignoreCase: true, out _))
                    .Select(a => Enum.Parse<AgentPermissionKind>(a!, ignoreCase: true))
                    .Where(k => new AgentPermissionAsk(k, string.Empty).CanRemember)
                    .ToHashSet();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or IndexOutOfRangeException)
        {
        }

        return new HashSet<AgentPermissionKind>();
    }

    public static void Allow(string jobFolder, AgentPermissionKind kind)
    {
        var allowed = Read(jobFolder).Append(kind).Distinct().Order().Select(k => JsonNamingPolicy.CamelCase.ConvertName(k.ToString())).ToList();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathIn(jobFolder))!);
            AtomicFile.WriteAllBytes(PathIn(jobFolder), JsonSerializer.SerializeToUtf8Bytes(new AgentPermissionsJson(SchemaVersion, allowed), AgentPermissionsJsonContext.Default.AgentPermissionsJson));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal sealed record AgentPermissionsJson(int SchemaVersion, IReadOnlyList<string?>? Allowed);

[JsonSourceGenerationOptions(WriteIndented = true, NewLine = "\n", PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AgentPermissionsJson))]
internal sealed partial class AgentPermissionsJsonContext : JsonSerializerContext;
