using System.Text.Json.Serialization;

namespace AiLocalPack.Core.Activity;

/// <summary>On-disk shape of <c>activity.json</c>, kept apart from the domain types.</summary>
/// <param name="ClearedKeys">Keys of the events <c>Clear all</c> deleted, oldest first.</param>
internal sealed record ActivityFile(int SchemaVersion, IReadOnlyList<ActivityEventJson?>? Events, IReadOnlyList<string?>? ClearedKeys = null);

/// <param name="Kind">The <see cref="ActivityEventKind"/> name, camelCase (<c>packInstalled</c>).</param>
internal sealed record ActivityEventJson(
    string? Id,
    string? Kind,
    DateTimeOffset Time,
    string? Game = null,
    string? GameName = null,
    string? Pack = null,
    string? PackTitle = null,
    int? Revision = null,
    string? Detail = null,
    IReadOnlyList<string>? Log = null,
    bool FilesRestored = true,
    bool CanRetry = false,
    string? Key = null,
    bool Decision = false,
    bool Read = false,
    bool Hidden = false,
    DateTimeOffset? Until = null,
    int? PullRequest = null,
    string? Link = null,
    string? Version = null,
    string? Agent = null);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ActivityFile))]
internal sealed partial class ActivityJsonContext : JsonSerializerContext;
