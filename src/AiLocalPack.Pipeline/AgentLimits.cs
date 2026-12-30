using System.Text.Json;
using System.Text.Json.Serialization;
using AiLocalPack.Agents;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Pipeline;

/// <summary>One usage window of an agent's subscription as the agent last reported it.</summary>
/// <param name="Window">As the agent names it (<c>five_hour</c>, <c>seven_day</c>); empty when it doesn't say.</param>
/// <param name="Used">Share used, 0–1.</param>
/// <param name="At">When it was reported.</param>
public sealed record AgentLimitReading(string Window, double Used, DateTimeOffset? ResetsAt, DateTimeOffset At);

/// <summary>
/// How much of each agent's subscription is used, whatever job or conversation it was reported in: every agent run hands
/// over its <see cref="AgentLimitStatus"/> events, the chat shows them. Kept in <c>agent-limits.json</c> (<c>{schemaVersion:
/// 1, agents: {&lt;id&gt;: [{window, used, resetsAt?, at}]}}</c>), so they are there after a restart. A window past its reset is
/// left out: what is used of the next one isn't known until the agent says. Display only: never throws for disk state.
/// </summary>
public sealed class AgentLimits : IDisposable
{
    private const int SchemaVersion = 1;

    /// <summary>A timer's longest wait is about 49 days; a window that far away needs no timer.</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromDays(40);

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Dictionary<string, AgentLimitReading>> _agents;
    private ITimer? _reset;
    private bool _disposed;

    public AgentLimits(AppPaths paths, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(time);
        _path = paths.AgentLimitsFile;
        _time = time;
        _agents = Read(_path);
        lock (_lock)
        {
            Schedule();
        }
    }

    /// <summary>An agent reported its limits, or a window was reset; raised on any thread.</summary>
    public event EventHandler? Changed;

    /// <summary>The agent's windows that haven't been reset since they were reported, the one that resets first in front.</summary>
    public IReadOnlyList<AgentLimitReading> Of(string agent)
    {
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            return _agents.TryGetValue(agent, out var windows)
                ? [.. windows.Values.Where(w => w.ResetsAt is not { } at || at > now).OrderBy(w => w.ResetsAt ?? DateTimeOffset.MaxValue).ThenBy(w => w.Window, StringComparer.Ordinal)]
                : [];
        }
    }

    public void Report(string agent, AgentLimitStatus status)
    {
        ArgumentException.ThrowIfNullOrEmpty(agent);
        ArgumentNullException.ThrowIfNull(status);
        lock (_lock)
        {
            if (!_agents.TryGetValue(agent, out var windows))
            {
                _agents[agent] = windows = [];
            }

            var window = status.Window ?? string.Empty;
            windows[window] = new AgentLimitReading(window, Math.Clamp(status.Used, 0, 1), status.ResetsAt, _time.GetUtcNow());
            Write();
            Schedule();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _reset?.Dispose();
            _reset = null;
        }
    }

    /// <summary>Tells the pages when the next window is reset, so an old number doesn't stay on an open page.</summary>
    private void Schedule()
    {
        _reset?.Dispose();
        _reset = null;
        var now = _time.GetUtcNow();
        var next = _agents.Values.SelectMany(w => w.Values).Select(w => w.ResetsAt).Where(at => at > now).Min();
        if (_disposed || next is not { } at || at - now > LongestWait)
        {
            return;
        }

        _reset = _time.CreateTimer(_ => OnReset(), null, at - now + TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
    }

    private void OnReset()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            Schedule();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static Dictionary<string, Dictionary<string, AgentLimitReading>> Read(string path)
    {
        var agents = new Dictionary<string, Dictionary<string, AgentLimitReading>>(StringComparer.Ordinal);
        try
        {
            if (File.Exists(path)
                && JsonSerializer.Deserialize(File.ReadAllBytes(path), AgentLimitsJsonContext.Default.AgentLimitsJson) is { SchemaVersion: SchemaVersion, Agents: { } read })
            {
                foreach (var (agent, windows) in read)
                {
                    agents[agent] = [];
                    foreach (var w in (windows ?? []).OfType<AgentLimitJson>())
                    {
                        agents[agent][w.Window ?? string.Empty] = new AgentLimitReading(w.Window ?? string.Empty, Math.Clamp(w.Used, 0, 1), w.ResetsAt, w.At);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Display only: the agent's next answer fills it again.
        }

        return agents;
    }

    private void Write()
    {
        try
        {
            var json = new AgentLimitsJson(SchemaVersion, _agents.ToDictionary(
                a => a.Key,
                a => (IReadOnlyList<AgentLimitJson?>?)[.. a.Value.Values.Select(w => new AgentLimitJson(w.Window, w.Used, w.ResetsAt?.ToUniversalTime(), w.At.ToUniversalTime()))]));
            AtomicFile.WriteAllBytes(_path, JsonSerializer.SerializeToUtf8Bytes(json, AgentLimitsJsonContext.Default.AgentLimitsJson));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Display only.
        }
    }
}

internal sealed record AgentLimitsJson(int SchemaVersion, IReadOnlyDictionary<string, IReadOnlyList<AgentLimitJson?>?>? Agents);

internal sealed record AgentLimitJson(string? Window, double Used, DateTimeOffset? ResetsAt, DateTimeOffset At);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentLimitsJson))]
internal sealed partial class AgentLimitsJsonContext : JsonSerializerContext;
