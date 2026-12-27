using System.Text.Json;
using AiLocalPack.Core.Generation;

namespace AiLocalPack.Core.Tests.Generation;

/// <summary>The files of a conversation with the agent: its session, what it did, what the player allowed, the app's tools.</summary>
public sealed class AgentConversationFilesTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void A_session_reads_back()
    {
        // Arrange
        var session = new AgentSession("claude", "abc", ["r1"], 3, 2, new DateTimeOffset(2026, 12, 27, 10, 0, 0, TimeSpan.Zero));
        AgentSessionFile.Write(_dir.Path, session);

        // Act
        var read = AgentSessionFile.Read(_dir.Path, "claude");

        // Assert
        read.Should().BeEquivalentTo(session);
    }

    [Theory]
    [InlineData("{ broken")]
    [InlineData("""{"schemaVersion":2,"agent":"claude","id":"abc","turn":1,"draft":1,"used":"2026-12-27T10:00:00Z"}""")]
    [InlineData("""{"schemaVersion":1,"agent":"codex","id":"abc","turn":1,"draft":1,"used":"2026-12-27T10:00:00Z"}""")]
    public void A_broken_newer_or_other_agents_session_is_none(string json)
    {
        // Arrange
        _dir.File("session.json", json);

        // Act
        var read = AgentSessionFile.Read(_dir.Path, "claude");

        // Assert
        read.Should().BeNull();
    }

    [Fact]
    public void What_the_agent_did_reads_back_without_unreadable_lines()
    {
        // Arrange
        FixActivity[] done = [new(FixActivityKind.Message, "Смотрю\nдальше"), new(FixActivityKind.Permission, "Screen", "why", Refused: true)];
        FixActivityFile.Write(_dir.Path, 4, done);
        File.AppendAllText(FixActivityFile.PathOf(_dir.Path, 4), "{ broken\n");

        // Act
        var read = FixActivityFile.Read(_dir.Path, 4);

        // Assert
        read.Should().Equal(done);
    }

    [Fact]
    public void Only_what_can_be_remembered_is_allowed_for_a_conversation()
    {
        // Arrange
        AgentPermissionsFile.Allow(_dir.Path, AgentPermissionKind.Screen);
        AgentPermissionsFile.Allow(_dir.Path, AgentPermissionKind.File);

        // Act
        var allowed = AgentPermissionsFile.Read(_dir.Path);

        // Assert
        allowed.Should().Equal(AgentPermissionKind.Screen);
    }

    [Fact]
    public void A_call_waits_until_it_is_answered()
    {
        // Arrange
        var mailbox = new AgentToolMailbox(_dir.Path);
        var number = mailbox.Ask("game_look", JsonSerializer.SerializeToElement(new { waitSeconds = 2 }));
        var before = mailbox.Pending().Select(a => a.Tool).ToList();

        // Act
        mailbox.Reply(number, new AgentToolReply("Seen.", ["a.png"]));

        // Assert
        (before.Single(), mailbox.Pending().Count, mailbox.Answer(number)!.Pictures!.Single()).Should().Be(("game_look", 0, "a.png"));
    }

    [Theory]
    [InlineData("game,screen", true)]
    [InlineData("permission", true)]
    [InlineData("game,question", true)]
    [InlineData("", false)]
    [InlineData("game,keyboard", false)]
    public void An_offer_of_the_apps_tools_is_read_only_when_every_name_is_known(string text, bool known)
    {
        // Act
        var parsed = AgentAppToolsOffer.TryParse(text, out var offer);

        // Assert
        (parsed, !known || offer.ToString() == text).Should().Be((known, true));
    }
}
