using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiLocalPack.Agents.Processes;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Agents.Claude;

/// <summary>
/// Claude Code's headless command line (task 41; flags checked against the CLI reference and <c>claude --help</c> of
/// 2.1.319, 2026-11-08):
/// <c>claude -p --output-format stream-json --verbose --input-format text --restricted --disable-slash-commands
/// --permission-mode dontAsk --permission-prompts none --strict-mcp-config [--mcp-config &lt;file&gt;] --tools &lt;list&gt;
/// [--allowedTools &lt;rules&gt;] [--append-system-prompt-file &lt;file&gt;] [--model &lt;m&gt;] [--effort &lt;e&gt;] [--resume &lt;id&gt;]</c>, the prompt on
/// standard input.
/// <list type="bullet">
/// <item><c>--restricted</c> confines the built-in file tools to the working folder (the job's agent folder), drops
/// the tools that run code unless <c>--tools</c> names them and ignores the player's user and project settings (hooks,
/// plugins, permission rules); <c>--safe-mode</c> isn't used because it also drops <c>--mcp-config</c> servers.</item>
/// <item><c>--tools</c> = only the built-in tools the request allows (<c>""</c> = none); <c>--allowedTools</c> pre-approves
/// them and every tool of each MCP server (<c>mcp__&lt;name&gt;</c>); <c>dontAsk</c> + <c>--permission-prompts none</c>
/// denies anything else instead of waiting for an answer nobody gives.</item>
/// <item><c>--strict-mcp-config</c>: only the run's MCP servers, none of the player's.</item>
/// <item><b>Commands</b> (<see cref="AgentBuiltinTool.RunCommands"/>, task 57): <c>--settings &lt;file&gt;</c> with
/// <see cref="SandboxSettings"/>: Bash runs in Claude Code's sandbox, which lets commands write only the working folder
/// (and the temporary folder, which <see cref="AgentSandbox"/> moves inside it) and reach no network host;
/// <c>failIfUnavailable</c> + <c>allowUnsandboxedCommands: false</c>, so a sandbox that can't start (Linux without
/// bubblewrap) runs no command at all instead of running it unconfined (checked with 2.1.322 on macOS: without them a
/// sandbox that failed to start ran the commands unconfined). A run with <see cref="AgentRunRequest.AllowUnsandboxed"/>
/// (the player's consent, given after such a failure: Claude Code's sandbox isn't available on Windows yet) gets
/// <see cref="UnsandboxedSettings"/> instead: the sandbox where it starts, else the commands run without it.</item>
/// <item><b>Permission questions</b> (<see cref="AgentRunRequest.PermissionTool"/>, from <see cref="AsksVersion"/>):
/// <c>--permission-mode manual --permission-prompts host --permission-prompt-tool &lt;tool&gt;</c>: what isn't pre-approved
/// goes to that MCP tool as <c>{tool_name, input, tool_use_id}</c>, which answers <c>{"behavior": "allow", "updatedInput"}</c>
/// or <c>{"behavior": "deny", "message"}</c>. Pre-approved then: reading, editing inside the working folder, the MCP
/// servers' tools, and Bash only when the player already allowed this job's commands; Bash in a working sandbox isn't
/// asked about (<c>autoAllowBashIfSandboxed</c>), WebSearch / WebFetch always are.</item>
/// <item><b>Read-only folders</b> (<see cref="AgentRunRequest.ReadOnlyFolders"/>): <c>--add-dir</c> plus a
/// <c>permissions.deny</c> rule for editing there in the settings file.</item>
/// <item><see cref="AgentRunRequest.CompactAt"/>: <c>--autocompact &lt;tokens&gt;</c> (from <see cref="AsksVersion"/>; older ones compact by themselves).</item>
/// <item>The MCP config and the system prompt go in files (<see cref="McpConfigFileName"/>,
/// <see cref="SystemPromptFileName"/>) so no quoting or length limit applies (cmd.exe takes 8 191 characters).</item>
/// </list>
/// </summary>
public static partial class ClaudeCodeCommandLine
{
    /// <summary>The oldest Claude Code with every flag above (<c>--permission-prompts</c>: 2.1.259; <c>--restricted</c>: 2.1.248).</summary>
    public static readonly Version MinimumVersion = new(2, 1, 259);

    /// <summary>The oldest Claude Code checked with the permission relay and <c>--autocompact</c>.</summary>
    public static readonly Version AsksVersion = new(2, 1, 325);

    /// <summary>The range <c>--autocompact</c> takes.</summary>
    private const int MinCompactAt = 100_000;
    private const int MaxCompactAt = 1_000_000;

    public const string McpConfigFileName = "mcp.json";

    public const string SystemPromptFileName = "system-prompt.md";

    public const string SettingsFileName = "settings.json";

    /// <summary>The <c>--settings</c> of a run with commands: Bash only in the sandbox, no network, never unconfined.</summary>
    public const string SandboxSettings = """
        {
          "sandbox": {
            "enabled": true,
            "failIfUnavailable": true,
            "autoAllowBashIfSandboxed": true,
            "allowUnsandboxedCommands": false,
            "network": { "allowedDomains": [], "strictAllowlist": true }
          }
        }
        """;

    /// <summary>
    /// The <c>--settings</c> of a run with commands the player allowed to run unconfined: the sandbox where it can start
    /// (still no network, never bypassed), else the commands run without it, with the player's own rights and network.
    /// </summary>
    public const string UnsandboxedSettings = """
        {
          "sandbox": {
            "enabled": true,
            "failIfUnavailable": false,
            "autoAllowBashIfSandboxed": true,
            "allowUnsandboxedCommands": false,
            "network": { "allowedDomains": [], "strictAllowlist": true }
          }
        }
        """;

    /// <summary>The <c>--settings</c> of a run with commands: <see cref="SandboxSettings"/>, or <see cref="UnsandboxedSettings"/> when the player allowed it.</summary>
    public static string Settings(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var commands = request.BuiltinTools.Contains(AgentBuiltinTool.RunCommands);
        // With somebody to ask, a sandbox that can't start doesn't stop the run: each command is asked about instead.
        var sandbox = request.AllowUnsandboxed || request.PermissionTool is not null ? UnsandboxedSettings : SandboxSettings;
        if (request.ReadOnlyFolders.Count == 0)
        {
            return sandbox;
        }

        var settings = commands ? (JsonObject)JsonNode.Parse(sandbox)! : [];
        settings["permissions"] = new JsonObject
        {
            ["deny"] = new JsonArray([.. request.ReadOnlyFolders.Select(f => (JsonNode)JsonValue.Create($"Edit({RulePath(f)}/**)"))]),
        };
        return settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });
    }

    /// <summary>Whether the request needs a settings file.</summary>
    public static bool NeedsSettings(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.BuiltinTools.Contains(AgentBuiltinTool.RunCommands) || request.ReadOnlyFolders.Count > 0;
    }

    /// <summary>An absolute folder as a permission rule names it: <c>//c/Games/X</c> on Windows, <c>//home/x</c> elsewhere.</summary>
    internal static string RulePath(string folder)
    {
        var path = folder.Replace('\\', '/').TrimEnd('/');
        return path.Length >= 2 && path[1] == ':' ? $"//{char.ToLowerInvariant(path[0])}{path[2..]}" : "/" + path;
    }

    /// <summary>The run's arguments (after the installation's own), given where its MCP config and system prompt files are.</summary>
    /// <param name="version">The installed version, for the flags older ones don't know (<see cref="AsksVersion"/>).</param>
    public static IReadOnlyList<string> Arguments(AgentRunRequest request, string? mcpConfigFile, string? systemPromptFile, string? settingsFile = null, string? version = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var asks = request.PermissionTool is not null;
        var arguments = new List<string>
        {
            "-p",
            "--output-format", "stream-json",
            "--verbose",
            "--input-format", "text",
            "--restricted",
            "--disable-slash-commands",
            "--permission-mode", asks ? "manual" : "dontAsk",
            "--permission-prompts", asks ? "host" : "none",
            "--strict-mcp-config",
        };
        if (request.PermissionTool is { } permissionTool)
        {
            arguments.AddRange(["--permission-prompt-tool", permissionTool]);
        }

        foreach (var folder in request.ReadOnlyFolders)
        {
            arguments.AddRange(["--add-dir", folder]);
        }

        if (request.CompactAt is { } compactAt && AgentPrograms.IsAtLeast(version, AsksVersion))
        {
            arguments.AddRange(["--autocompact", Math.Clamp(compactAt, MinCompactAt, MaxCompactAt).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        if (mcpConfigFile is not null)
        {
            arguments.AddRange(["--mcp-config", mcpConfigFile]);
        }

        if (settingsFile is not null)
        {
            arguments.AddRange(["--settings", settingsFile]);
        }

        var tools = BuiltinToolNames(request.BuiltinTools);
        arguments.AddRange(["--tools", string.Join(',', tools)]);
        var free = asks ? tools.Where(t => t is not ("WebSearch" or "WebFetch" or "Edit" or "Write") && (t != "Bash" || request.AllowUnsandboxed)) : tools;
        if (asks && tools.Contains("Edit"))
        {
            free = free.Append("Edit(./**)");
        }

        var allowed = free.Concat(request.McpServers.Select(s => "mcp__" + s.Name)).ToList();
        if (allowed.Count > 0)
        {
            arguments.AddRange(["--allowedTools", string.Join(',', allowed)]);
        }

        if (systemPromptFile is not null)
        {
            arguments.AddRange(["--append-system-prompt-file", systemPromptFile]);
        }

        if (request.Model is { } model)
        {
            arguments.AddRange(["--model", model]);
        }

        if (request.Effort is { } effort)
        {
            arguments.AddRange(["--effort", effort.ToString().ToLowerInvariant()]);
        }

        if (request.ResumeSessionId is { } session)
        {
            arguments.AddRange(["--resume", session]);
        }

        return arguments;
    }

    /// <summary>Claude Code's built-in tools for the allowed kinds, in a fixed order.</summary>
    public static IReadOnlyList<string> BuiltinToolNames(IReadOnlySet<AgentBuiltinTool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        var names = new List<string>();
        if (tools.Contains(AgentBuiltinTool.ReadFiles))
        {
            names.AddRange(["Read", "Glob", "Grep"]);
        }

        if (tools.Contains(AgentBuiltinTool.EditFiles))
        {
            names.AddRange(["Edit", "Write"]);
        }

        if (tools.Contains(AgentBuiltinTool.RunCommands))
        {
            names.Add("Bash");
        }

        if (tools.Contains(AgentBuiltinTool.WebSearch))
        {
            names.AddRange(["WebSearch", "WebFetch"]);
        }

        return names;
    }

    /// <summary>
    /// The <c>--mcp-config</c> file: <c>{"mcpServers": {name: {"type": "stdio", command, args, env}}}</c>. Throws
    /// <see cref="ProcessStartException"/> for a name Claude Code can't prefix tools with (letters, digits, <c>_</c>, <c>-</c>)
    /// or a name given twice.
    /// </summary>
    public static string McpConfig(IReadOnlyList<AgentMcpServer> servers)
    {
        ArgumentNullException.ThrowIfNull(servers);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            json.WriteStartObject();
            json.WriteStartObject("mcpServers");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var server in servers)
            {
                if (!ServerName().IsMatch(server.Name) || !names.Add(server.Name))
                {
                    throw new ProcessStartException($"\"{server.Name}\" can't be an MCP server's name (letters, digits, _ and -, each name once).");
                }

                json.WriteStartObject(server.Name);
                json.WriteString("type", "stdio");
                json.WriteString("command", server.Command);
                json.WriteStartArray("args");
                foreach (var argument in server.Arguments)
                {
                    json.WriteStringValue(argument);
                }

                json.WriteEndArray();
                json.WriteStartObject("env");
                foreach (var (name, value) in server.Environment.OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    json.WriteString(name, value);
                }

                json.WriteEndObject();
                json.WriteEndObject();
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>The version in <c>claude --version</c> output (<c>2.1.319 (Claude Code)</c> → <c>2.1.319</c>), else <c>null</c>.</summary>
    public static string? ParseVersion(string output) => AgentPrograms.ParseVersion(output);

    /// <summary>Whether <paramref name="version"/> (as <see cref="ParseVersion"/> gives it) has every flag the app passes.</summary>
    public static bool IsSupported(string? version) => AgentPrograms.IsAtLeast(version, MinimumVersion);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex ServerName();
}
