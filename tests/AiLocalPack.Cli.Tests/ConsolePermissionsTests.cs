using AiLocalPack.Cli.Commands;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;

namespace AiLocalPack.Cli.Tests;

public sealed class ConsolePermissionsTests
{
    [Theory]
    [InlineData(AgentPermissionKind.Screen, "y", AgentPermissionAnswer.Once)]
    [InlineData(AgentPermissionKind.Screen, "a", AgentPermissionAnswer.Conversation)]
    [InlineData(AgentPermissionKind.Screen, "", AgentPermissionAnswer.Deny)]
    [InlineData(AgentPermissionKind.File, "a", AgentPermissionAnswer.Deny)]
    [InlineData(AgentPermissionKind.Game, "n", AgentPermissionAnswer.Once)]
    public async Task The_players_line_answers_what_wasnt_allowed_beforehand(AgentPermissionKind kind, string line, AgentPermissionAnswer expected)
    {
        // Arrange
        using var input = new StringReader(line + "\n");
        using var output = new StringWriter();
        var permissions = new ConsolePermissions(new HashSet<AgentPermissionKind> { AgentPermissionKind.Game }, input, output);

        // Act
        var answer = await permissions.AskAsync(GameId.Steam(10), "job", new AgentPermissionAsk(kind, "x"), TestContext.Current.CancellationToken);

        // Assert
        answer.Should().Be(expected);
    }

    [Theory]
    [InlineData("2", "Backspace")]
    [InlineData("Hold space", "Hold space")]
    [InlineData("", null)]
    public async Task A_question_is_answered_by_number_or_in_words(string line, string? expected)
    {
        // Arrange
        using var input = new StringReader(line + "\n");
        using var output = new StringWriter();
        var permissions = new ConsolePermissions(new HashSet<AgentPermissionKind>(), input, output);

        // Act
        var answer = await permissions.QuestionAsync(GameId.Steam(10), "job", new AgentQuestion("Which key skips cutscenes?", ["Escape", "Backspace"]), TestContext.Current.CancellationToken);

        // Assert
        answer.Should().Be(expected);
    }
}
