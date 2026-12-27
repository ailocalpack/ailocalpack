using System.Text.Json;
using System.Text.Json.Serialization;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Core.Generation;

/// <summary>What the player answered to a question of the agent about the game.</summary>
public sealed record PlayerAnswer(string Question, string Answer);

/// <summary>
/// The player's answers in a conversation, <c>fix/answers.json</c> (the last <see cref="MaxAnswers"/>): the agent gets
/// them again each time it opens the game, so a key or a way to a scene is asked once, even after its session was
/// compacted or lost. Never throws for disk state: an unreadable file reads as no answers.
/// </summary>
public static class PlayerAnswersFile
{
    public const int MaxAnswers = 20;

    private const int SchemaVersion = 1;

    public static string PathIn(string jobFolder) => Path.Combine(jobFolder, "fix", "answers.json");

    public static IReadOnlyList<PlayerAnswer> Read(string jobFolder)
    {
        try
        {
            var path = PathIn(jobFolder);
            if (File.Exists(path) && JsonSerializer.Deserialize(File.ReadAllBytes(path), PlayerAnswersJsonContext.Default.PlayerAnswersJson) is { SchemaVersion: SchemaVersion, Answers: { } answers })
            {
                return [.. answers.OfType<PlayerAnswer>().Where(a => a.Question is not null && a.Answer is not null)];
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return [];
    }

    /// <summary>Adds an answer; one to the same question replaces it.</summary>
    public static void Add(string jobFolder, PlayerAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var answers = Read(jobFolder).Where(a => a.Question != answer.Question).Append(answer).TakeLast(MaxAnswers).ToList();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathIn(jobFolder))!);
            AtomicFile.WriteAllBytes(PathIn(jobFolder), JsonSerializer.SerializeToUtf8Bytes(new PlayerAnswersJson(SchemaVersion, answers), PlayerAnswersJsonContext.Default.PlayerAnswersJson));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal sealed record PlayerAnswersJson(int SchemaVersion, IReadOnlyList<PlayerAnswer?>? Answers);

[JsonSourceGenerationOptions(WriteIndented = true, NewLine = "\n", PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PlayerAnswersJson))]
internal sealed partial class PlayerAnswersJsonContext : JsonSerializerContext;
