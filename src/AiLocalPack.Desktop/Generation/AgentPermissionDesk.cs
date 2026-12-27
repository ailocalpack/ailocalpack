using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;

namespace AiLocalPack.Desktop.Generation;

/// <summary>A question of the agent that waits for the player.</summary>
public sealed record AgentPermissionRequest(int Id, GameId Game, string Job, AgentPermissionAsk Ask);

/// <summary>
/// Where the agents' permission questions wait for the player: the running fix asks here, the conversation's composer
/// shows the question and answers it. A question goes when its agent is stopped or gave up waiting. Thread-safe.
/// </summary>
public sealed class AgentPermissionDesk : IAgentPermissions
{
    private readonly Lock _gate = new();
    private readonly List<(AgentPermissionRequest Request, TaskCompletionSource<AgentPermissionAnswer> Answer)> _waiting = [];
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

    public async Task<AgentPermissionAnswer> AskAsync(GameId game, string job, AgentPermissionAsk ask, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var answer = new TaskCompletionSource<AgentPermissionAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentPermissionRequest request;
        lock (_gate)
        {
            request = new AgentPermissionRequest(++_last, game, job, ask);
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
    public void Answer(int id, AgentPermissionAnswer answer)
    {
        TaskCompletionSource<AgentPermissionAnswer>? waiting;
        lock (_gate)
        {
            waiting = _waiting.FirstOrDefault(w => w.Request.Id == id).Answer;
        }

        Remove(id);
        waiting?.TrySetResult(answer);
    }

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
