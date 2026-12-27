using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;

namespace AiLocalPack.Cli.Commands;

/// <summary>
/// The agent's permission questions in a terminal: <c>y</c> once, <c>a</c> for the conversation, anything else no. What
/// <c>--allow</c> names is allowed without asking; without a terminal the rest is refused.
/// </summary>
internal sealed class ConsolePermissions(IReadOnlySet<AgentPermissionKind> allowed, TextReader? input, TextWriter output) : IAgentPermissions
{
    /// <summary>For <c>gen fix</c>, or <c>null</c> when nothing is allowed and nobody can be asked: the agent isn't offered any of it then.</summary>
    public static ConsolePermissions? For(IReadOnlyCollection<string> allow, TextWriter output)
    {
        var kinds = allow.SelectMany(a => a == "all"
                ? [AgentPermissionKind.Game, AgentPermissionKind.Screen, AgentPermissionKind.Web, AgentPermissionKind.Command]
                : new[] { Enum.Parse<AgentPermissionKind>(a, ignoreCase: true) })
            .ToHashSet();
        var input = Console.IsInputRedirected ? null : Console.In;
        return kinds.Count == 0 && input is null ? null : new ConsolePermissions(kinds, input, output);
    }

    public async Task<AgentPermissionAnswer> AskAsync(GameId game, string job, AgentPermissionAsk ask, CancellationToken cancellationToken)
    {
        if (allowed.Contains(ask.Kind))
        {
            return AgentPermissionAnswer.Once;
        }

        if (input is null)
        {
            return AgentPermissionAnswer.Deny;
        }

        output.WriteLine();
        output.WriteLine("The agent wants to " + ask.Kind switch
        {
            AgentPermissionKind.Game => "play the game (it opens its window and presses keys in it; the game's files are put back afterwards)",
            AgentPermissionKind.Screen => "look at the whole screen",
            AgentPermissionKind.Web => "use the web",
            AgentPermissionKind.Command => "run a command on this computer, without a sandbox",
            AgentPermissionKind.File => "change a file outside its folder",
            AgentPermissionKind.MoreGame => "open the game again (it used up the openings one request has)",
            _ => "use another tool",
        } + (ask.Detail.Length > 0 ? ":" : "."));
        if (ask.Detail.Length > 0)
        {
            output.WriteLine("  " + ask.Detail.ReplaceLineEndings("\n  "));
        }

        output.Write(ask.CanRemember ? "Allow? y = once, a = for this conversation, n = no: " : "Allow? y = yes, n = no: ");
        var answer = await Task.Run(input.ReadLine, CancellationToken.None).WaitAsync(cancellationToken).ConfigureAwait(false);
        return answer?.Trim().ToLowerInvariant() switch
        {
            "y" or "yes" => AgentPermissionAnswer.Once,
            "a" when ask.CanRemember => AgentPermissionAnswer.Conversation,
            _ => AgentPermissionAnswer.Deny,
        };
    }

    public async Task<string?> QuestionAsync(GameId game, string job, AgentQuestion question, CancellationToken cancellationToken)
    {
        if (input is null)
        {
            return null;
        }

        output.WriteLine();
        output.WriteLine("The agent asks: " + question.Text);
        for (var i = 0; i < question.Choices.Count; i++)
        {
            output.WriteLine($"  {i + 1}. {question.Choices[i]}");
        }

        output.Write(question.Choices.Count > 0 ? "A number or your own answer (empty = I don't know): " : "Your answer (empty = I don't know): ");
        var answer = (await Task.Run(input.ReadLine, CancellationToken.None).WaitAsync(cancellationToken).ConfigureAwait(false))?.Trim();
        return int.TryParse(answer, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= question.Choices.Count
            ? question.Choices[number - 1]
            : answer is { Length: > 0 } ? answer : null;
    }
}
