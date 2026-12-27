using System.Globalization;
using AiLocalPack.Core.Generation;

namespace AiLocalPack.Pipeline;

/// <summary>
/// How often one request may open the game on the player's screen, by <c>game_start</c> and <c>test_run</c> alike:
/// <see cref="Free"/> times by itself, then the player is asked and each yes gives <see cref="More"/> further ones. So an
/// agent that only guesses comes back to the player instead of opening and closing the game again and again.
/// </summary>
/// <param name="ask">Puts the question to the player with what the next opening is for (empty = a test run).</param>
internal sealed class GameOpenings(Func<string, CancellationToken, Task<bool>> ask)
{
    /// <summary>Openings a request has without a further question.</summary>
    public const int Free = 3;

    /// <summary>Openings each further yes gives.</summary>
    public const int More = 2;

    private int _allowed = Free;
    private bool _refused;

    /// <summary>Openings so far.</summary>
    public int Used { get; private set; }

    public int Left => _refused ? 0 : _allowed - Used;

    /// <summary>
    /// Whether the game may be opened now, asking the player when the openings are used up; the reason for the agent when
    /// not. Once refused, it stays so for the request.
    /// </summary>
    public async Task<string?> RefusalAsync(string goal, CancellationToken cancellationToken)
    {
        if (Used < _allowed)
        {
            return null;
        }

        if (!_refused && await ask(goal, cancellationToken).ConfigureAwait(false))
        {
            _allowed = Used + More;
            return null;
        }

        _refused = true;
        return string.Create(CultureInfo.InvariantCulture, $"You opened the game {Used} times in this request and the player doesn't want it opened again now. Don't ask again: finish from the files with what you know, leave the translation in its best working state, and tell the player what is solved, what isn't and what you would try next.");
    }

    /// <summary>The game was opened.</summary>
    public void Count() => Used++;

    /// <summary>For the agent, after an opening.</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture, $"This is opening {Used} of this request; {Math.Max(0, Left)} left before the player is asked again.");
}
