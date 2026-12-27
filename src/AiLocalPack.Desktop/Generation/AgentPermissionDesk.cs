using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;

namespace AiLocalPack.Desktop.Generation;

/// <summary>A question of the agent that waits for the player.</summary>
/// <param name="Ask">What it wants to be allowed; <c>null</c> = it asks <paramref name="Question"/>.</param>
public sealed record AgentPermissionRequest(int Id, GameId Game, string Job, AgentPermissionAsk? Ask, AgentQuestion? Question = null);

/// <summary>
/// Where the agents' questions wait for the player (what they may do, and what only the player knows): the running fix asks here, the conversation's composer
/// shows the question and answers it. A question goes when its agent is stopped or gave up waiting. Thread-safe.
/// </summary>
public sealed class AgentPermissionDesk : IAgentPermissions
{
    private readonly Lock _gate = new();
    private readonly List<(AgentPermissionRequest Request, TaskCompletionSource<Reply> Answer)> _waiting = [];
    private int _last;

    /// <summary>A question came or went; raised on any thread.</summary>
    public event EventHandler<AgentPermissionRequest>? Changed;

    /// <summary>The oldest question of a conversation, or <c>null</c>.</summary>
    public AgentPermissionRequest? Of(GameId game, string job)
    {
        lock (_gate)
        {
            return _waiting.FirstOrDefault(w => w.Request.Game == game && w.Request.Job == job).Request;
        }
    }

    public async Task<AgentPermissionAnswer> AskAsync(GameId game, string job, AgentPermissionAsk ask, CancellationToken cancellationToken) =>
        (await WaitAsync(id => new AgentPermissionRequest(id, game, job, ask), cancellationToken).ConfigureAwait(false)).Permission;

    public async Task<string?> QuestionAsync(GameId game, string job, AgentQuestion question, CancellationToken cancellationToken) =>
        (await WaitAsync(id => new AgentPermissionRequest(id, game, job, null, question), cancellationToken).ConfigureAwait(false)).Words;

    private async Task<Reply> WaitAsync(Func<int, AgentPermissionRequest> make, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var answer = new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentPermissionRequest request;
        lock (_gate)
        {
            request = make(++_last);
            _waiting.Add((request, answer));
        }

        Changed?.Invoke(this, request);
        try
        {
            return await answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Remove(request.Id);
        }
    }

    /// <summary>The player's answer; an answered or withdrawn question is left alone.</summary>
    public void Answer(int id, AgentPermissionAnswer answer) => Answer(id, new Reply(answer, null));

    /// <summary>The player's words to a question; <c>null</c> = they don't know.</summary>
    public void Answer(int id, string? words) => Answer(id, new Reply(AgentPermissionAnswer.Deny, words));

    private void Answer(int id, Reply answer)
    {
        TaskCompletionSource<Reply>? waiting;
        lock (_gate)
        {
            waiting = _waiting.FirstOrDefault(w => w.Request.Id == id).Answer;
        }

        Remove(id);
        waiting?.TrySetResult(answer);
    }

    private readonly record struct Reply(AgentPermissionAnswer Permission, string? Words);

    private void Remove(int id)
    {
        AgentPermissionRequest request;
        lock (_gate)
        {
            var index = _waiting.FindIndex(w => w.Request.Id == id);
            if (index < 0)
            {
                return;
            }

            request = _waiting[index].Request;
            _waiting.RemoveAt(index);
        }

        Changed?.Invoke(this, request);
    }
}
