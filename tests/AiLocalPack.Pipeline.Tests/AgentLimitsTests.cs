using AiLocalPack.Agents;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Pipeline.Tests;

/// <summary>What is left of the agents' subscriptions, kept across jobs and restarts.</summary>
public sealed class AgentLimitsTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDir _dir = new();
    private readonly FakeClock _clock = new(T0);

    private AppPaths Paths => AppPaths.UnderHome(_dir.Combine("home"));

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Each_window_keeps_its_latest_report()
    {
        // Arrange
        using var limits = new AgentLimits(Paths, _clock);
        limits.Report("claude-code", new AgentLimitStatus(0.1, "seven_day", T0.AddDays(3)));
        limits.Report("claude-code", new AgentLimitStatus(0.4, "five_hour", T0.AddHours(2)));

        // Act
        limits.Report("claude-code", new AgentLimitStatus(0.5, "five_hour", T0.AddHours(2)));

        // Assert
        limits.Of("claude-code").Select(l => (l.Window, l.Used)).Should().Equal(("five_hour", 0.5), ("seven_day", 0.1));
    }

    [Fact]
    public void Another_agent_has_its_own_limits()
    {
        // Arrange
        using var limits = new AgentLimits(Paths, _clock);

        // Act
        limits.Report("claude-code", new AgentLimitStatus(0.4, "five_hour", null));

        // Assert
        limits.Of("codex").Should().BeEmpty();
    }

    [Fact]
    public void A_window_past_its_reset_is_left_out()
    {
        // Arrange
        using var limits = new AgentLimits(Paths, _clock);
        limits.Report("claude-code", new AgentLimitStatus(1, "five_hour", T0.AddHours(2)));

        // Act
        _clock.Advance(TimeSpan.FromHours(2));

        // Assert
        limits.Of("claude-code").Should().BeEmpty();
    }

    [Fact]
    public void The_limits_are_there_after_a_restart()
    {
        // Arrange
        using (var before = new AgentLimits(Paths, _clock))
        {
            before.Report("claude-code", new AgentLimitStatus(0.4, "five_hour", T0.AddHours(2)));
        }

        // Act
        using var after = new AgentLimits(Paths, _clock);

        // Assert
        after.Of("claude-code").Should().Equal(new AgentLimitReading("five_hour", 0.4, T0.AddHours(2), T0));
    }

    [Fact]
    public void A_broken_file_reads_as_no_limits()
    {
        // Arrange
        Directory.CreateDirectory(Paths.Data);
        File.WriteAllText(Paths.AgentLimitsFile, "{ not json");

        // Act
        using var limits = new AgentLimits(Paths, _clock);

        // Assert
        limits.Of("claude-code").Should().BeEmpty();
    }
}
