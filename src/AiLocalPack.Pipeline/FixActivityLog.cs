using System.Globalization;
using System.Text.Json;
using AiLocalPack.Agents;
using AiLocalPack.Core.Generation;
using AiLocalPack.Mcp;

namespace AiLocalPack.Pipeline;

/// <summary>
/// What a turn's agent does, as it happens: the ✓ codes (<see cref="FixSteps"/>) and the feed's entries
/// (<see cref="FixActivity"/>: its words, steps with what they were about, pictures, permissions, compactions), reported
/// at every change and written to <see cref="FixActivityFile"/> at the end. Thread-safe.
/// </summary>
internal sealed class FixActivityLog(int turn, IProgress<FixProgress>? progress)
{
    private const int MaxDetail = 300;

    private readonly Lock _gate = new();
    private readonly List<string> _steps = [];
    private readonly List<FixActivity> _entries = [];

    /// <summary>The ✓ codes so far.</summary>
    public IReadOnlyList<string> Steps
    {
        get
        {
            lock (_gate)
            {
                return [.. _steps];
            }
        }
    }

    public void On(AgentEvent e)
    {
        switch (e)
        {
            case AgentMessage { Text: var text } when text.Trim().Length > 0:
                Add(new FixActivity(FixActivityKind.Message, text.Trim()));
                break;
            case AgentToolCall call when FixSteps.Of(call.Name) is var code && code is not (FixSteps.TestRunTool or AppTools.PermissionTool or AppTools.QuestionTool):
                Step(code, Detail(code, call.Input));
                break;
            case AgentCompacted:
                Add(new FixActivity(FixActivityKind.Compacted, string.Empty));
                break;
        }
    }

    public void Step(string code, string? detail = null)
    {
        lock (_gate)
        {
            FixSteps.Add(_steps, code);
            _entries.Add(new FixActivity(FixActivityKind.Step, code, detail));
        }

        Report();
    }

    public void Add(FixActivity entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }

        Report();
    }

    public void Report()
    {
        FixProgress now;
        lock (_gate)
        {
            now = new FixProgress(turn, [.. _steps], null) { Activity = [.. _entries] };
        }

        progress?.Report(now);
    }

    /// <summary>Keeps the feed with the conversation, without the agent's last words: those are the turn's reply.</summary>
    public void Write(string jobFolder, string? reply)
    {
        List<FixActivity> entries;
        lock (_gate)
        {
            entries = [.. _entries];
        }

        if (reply is not null && entries.FindLastIndex(a => a.Kind == FixActivityKind.Message) is >= 0 and var last && entries[last].Text == reply.Trim())
        {
            entries.RemoveAt(last);
        }

        FixActivityFile.Write(jobFolder, turn, entries);
    }

    /// <summary>What a tool call is about, in a few words: the command, the file, the search, the keys pressed.</summary>
    internal static string? Detail(string code, string input)
    {
        try
        {
            using var document = JsonDocument.Parse(input);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (code == AppTools.GameActTool && root.TryGetProperty("actions", out var actions) && actions.ValueKind == JsonValueKind.Array)
            {
                return Cut(string.Join(", ", actions.EnumerateArray().Select(Action)));
            }

            foreach (var name in new[] { "goal", "command", "file_path", "path", "query", "url", "pattern", "text", "reason", "key" })
            {
                if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text)
                {
                    return Cut(name == "file_path" ? Path.GetFileName(text.Replace('\\', '/')) : text);
                }
            }

            foreach (var name in new[] { "translations", "entries", "keys" })
            {
                if (root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
                {
                    return (value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : value.EnumerateObject().Count()).ToString("N0", CultureInfo.CurrentCulture);
                }
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    private static string Action(JsonElement action)
    {
        string? Text(string name) => action.ValueKind == JsonValueKind.Object && action.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null : null;
        return Text("do") switch
        {
            "key" => Text("key") + (Text("times") is { } times and not "1" ? " ×" + times : string.Empty),
            "type" => $"“{Text("text")}”",
            "click" or "move" or "drag" => $"{Text("do")} {Text("x")}, {Text("y")}",
            "wait" => $"… {Text("ms")} ms",
            var other => other ?? "?",
        };
    }

    private static string Cut(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= MaxDetail ? flat : flat[..MaxDetail] + "…";
    }
}
