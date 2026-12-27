using System.CommandLine;
using AiLocalPack.Core.Storage;
using AiLocalPack.Mcp;
using AiLocalPack.Toolkit.Recipes;

namespace AiLocalPack.Cli.Commands;

/// <summary>
/// <c>mcp --root &lt;game folder&gt; --job &lt;job folder&gt; [--lang &lt;tag&gt;] [--tool &lt;id&gt;]
/// [--test-runs &lt;n&gt;] [--app-tools &lt;list&gt;]</c>: the toolkit as an MCP server over
/// standard input / output, for an agent (<see cref="ToolkitMcpServer"/>). Standard output carries only the protocol;
/// a refusal to start goes to standard error with exit code 1. The desktop app serves the same in its hidden mode
/// (<see cref="ToolkitServerLaunch.Argument"/>), which is what its agents start; the CLI's own <c>gen run</c> and <c>gen fix</c> start this command.
/// </summary>
internal static class McpCommand
{
    public static Command Build(OsEnvironment env)
    {
        var root = new Option<string>("--root") { Description = "The game folder: the only folder the tools see, which they only read.", Required = true };
        var job = new Option<string>("--job") { Description = "Job folder for the string store, glossary and rebuild (outside the game folder).", Required = true };
        var lang = new Option<string?>("--lang") { Description = "Language tag of the translation (default: the stored strings' language)." };
        var tool = new Option<string?>("--tool") { Description = "What reads the game: a toolkit tool or agent-script (default: the detected engine's tool)." };
        var testRuns = new Option<string?>("--test-runs") { Description = "Offer test_run, at most this many times; the app that started the agent answers." };
        var appTools = new Option<string?>("--app-tools") { Description = "What the app that started the agent does for it: a list of game, screen, permission, question." };
        var command = new Command("mcp", "Serve the toolkit to an agent as an MCP server (stdio), confined to one game folder, which it only reads.")
        {
            root, job, lang, tool, testRuns, appTools,
        };
        command.SetAction(async (result, cancellationToken) =>
        {
            var error = result.InvocationConfiguration.Error;
            List<string> args = ["--root", result.GetValue(root)!, "--job", result.GetValue(job)!];
            foreach (var option in new[] { lang, tool, testRuns, appTools })
            {
                if (result.GetValue(option) is { } value)
                {
                    args.AddRange([option.Name, value]);
                }
            }

            var (options, problem) = ToolkitServerLaunch.Parse(args, RecipeTools.Create(env));
            if (options is null)
            {
                await error.WriteLineAsync(problem);
                return 1;
            }

            return await ToolkitServerLaunch.RunAsync(ToolkitServerLaunch.WithoutInstalledPack(options, env), error, cancellationToken);
        });
        return command;
    }
}
