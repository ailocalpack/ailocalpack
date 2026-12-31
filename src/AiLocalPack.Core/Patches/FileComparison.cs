namespace AiLocalPack.Core.Patches;

/// <summary>A stretch where two versions of a file differ.</summary>
/// <param name="Offset">Where it starts in the original.</param>
/// <param name="Length">Its bytes in the original (0 = only added).</param>
/// <param name="NewOffset">Where it starts in the new version.</param>
/// <param name="NewLength">Its bytes in the new version (0 = only removed).</param>
public sealed record FileChange(int Offset, int Length, int NewOffset, int NewLength);

/// <param name="Complete"><c>false</c> = the comparison stopped early: too many changes, or from the last one on nothing matches any more (compressed or encrypted data, a file laid out anew).</param>
public sealed record FileChanges(IReadOnlyList<FileChange> Changes, bool Complete);

/// <summary>
/// Finds where two versions of a file differ, in file order: both are walked side by side, and after a difference the
/// nearest place where 16 bytes agree again (up to 64 KiB further in both) continues the walk, so a text that grew or
/// shrank shows as one change and the rest of the file still lines up. Made for reading (which bytes hold the text), not
/// for a small delta: that is <see cref="VcdiffEncoder"/>.
/// </summary>
public static class FileComparison
{
    private const int Block = 16;

    private static readonly int[] Reaches = [256, 4096, 65536];

    /// <param name="maxChanges">Stop after this many changes.</param>
    public static FileChanges Compare(ReadOnlySpan<byte> original, ReadOnlySpan<byte> changed, int maxChanges = 5000, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChanges);
        var changes = new List<FileChange>();
        int from = 0, to = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var same = original[from..].CommonPrefixLength(changed[to..]);
            from += same;
            to += same;
            if (from == original.Length && to == changed.Length)
            {
                return new FileChanges(changes, true);
            }

            if (changes.Count == maxChanges)
            {
                return new FileChanges(changes, false);
            }

            if (Resume(original[from..], changed[to..]) is not var (skip, skipNew))
            {
                // Nothing agrees within reach: the rest is one change, but for a common end.
                var end = CommonSuffix(original[from..], changed[to..]);
                changes.Add(new FileChange(from, original.Length - from - end, to, changed.Length - to - end));
                var last = changes[^1];
                return new FileChanges(changes, Math.Max(last.Length, last.NewLength) <= Reaches[^1]);
            }

            changes.Add(new FileChange(from, skip, to, skipNew));
            from += skip;
            to += skipNew;
        }
    }

    /// <summary>How far to go in both until they agree again, or <c>null</c>.</summary>
    private static (int Original, int Changed)? Resume(ReadOnlySpan<byte> original, ReadOnlySpan<byte> changed)
    {
        foreach (var reach in Reaches)
        {
            var blocks = new Dictionary<UInt128, int>();
            for (var at = 0; at < reach && at + Block <= original.Length; at++)
            {
                blocks.TryAdd(BitConverter.ToUInt128(original[at..]), at);
            }

            for (var at = 0; at < reach && at + Block <= changed.Length; at++)
            {
                if (!blocks.TryGetValue(BitConverter.ToUInt128(changed[at..]), out var found))
                {
                    continue;
                }

                // The same distance in both, when that agrees too: runs of equal bytes (padding) would pick an earlier one.
                if (at + Block <= original.Length && original.Slice(at, Block).SequenceEqual(changed.Slice(at, Block)))
                {
                    found = at;
                }

                return (found, at);
            }

            if (reach >= original.Length && reach >= changed.Length)
            {
                break;
            }
        }

        return null;
    }

    private static int CommonSuffix(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        var length = 0;
        while (length < a.Length && length < b.Length && a[^(length + 1)] == b[^(length + 1)])
        {
            length++;
        }

        return length;
    }
}
