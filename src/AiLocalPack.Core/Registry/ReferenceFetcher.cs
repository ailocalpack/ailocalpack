using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiLocalPack.Core.Registry;

/// <summary>
/// Downloads the reference packs of a new translation (decided 2026-11-16, <see cref="ReferenceSelection"/>): a recipe
/// pack's manifest and string table through the pack cache (<see cref="PackFetcher"/>, hash-checked as for an install),
/// a binary patch pack's too, its archive only when the job starts (<see cref="WithPatchesAsync"/>). A pack that can't be fetched is left out and
/// logged: references are hints, never a reason not to start. Never throws but for cancellation.
/// </summary>
public sealed class ReferenceFetcher(PackManifestClient manifests, PackFetcher fetcher, ILogger<ReferenceFetcher>? logger = null)
{
    /// <summary>A larger patch archive isn't downloaded for a reference.</summary>
    public const long MaxPatchSize = 256L * 1024 * 1024;

    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    public async Task<IReadOnlyList<ReferencePack>> FetchAsync(
        RegistryLocation location,
        RegistryIndex? index,
        Game game,
        string language,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(game);
        var packs = new List<ReferencePack>();
        foreach (var listed in ReferenceSelection.Select(index, game.Id, language, game.Version?.BuildId, game.Platform))
        {
            var manifest = await manifests.FetchAsync(location, listed, cancellationToken).ConfigureAwait(false);
            if (manifest.Manifest is not { } read)
            {
                _logger.LogWarning("Reference pack {Language}/{Pack} left out: {Problem} ({Detail})", listed.Language, listed.Id, manifest.Problem, manifest.Detail);
                continue;
            }

            if (read.Patch is not null)
            {
                // Its table tells which strings the game has (by the hashes of their originals); without one the files it touched still help.
                var table = read.Strings is null ? null
                    : (await fetcher.FetchAsync(location, listed, cancellationToken: cancellationToken, withPatch: false).ConfigureAwait(false)).Pack is { } partial ? ReadStrings(partial) : null;
                packs.Add(new ReferencePack(read, table, ReferencePack.IsSameBuild(read, game.Version, game.Platform)));
                continue;
            }

            var fetched = await fetcher.FetchAsync(location, listed, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (fetched.Pack is not { } cached || ReadStrings(cached) is not { } strings)
            {
                _logger.LogWarning("Reference pack {Language}/{Pack} left out: {Problem} ({Detail})", listed.Language, listed.Id, fetched.Problem, fetched.Detail);
                continue;
            }

            packs.Add(new ReferencePack(cached.Manifest, strings, ReferencePack.IsSameBuild(cached.Manifest, game.Version, game.Platform)));
        }

        return packs;
    }

    /// <summary>What <see cref="WithPatchesAsync"/> would download: the archives of the patch packs made for the game's build.</summary>
    public static long PatchBytes(IReadOnlyList<ReferencePack> packs)
    {
        ArgumentNullException.ThrowIfNull(packs);
        return packs.Where(WantsPatch).Sum(p => p.Manifest.Patch!.Size);
    }

    /// <summary>
    /// The references with the patch archives of those made for the game's current build (through the pack cache), so the
    /// generation can compare the game's files with the translated ones. A patch made for another build can't be applied
    /// and isn't downloaded; one that can't be fetched leaves its pack as it was. Never throws but for cancellation.
    /// </summary>
    public async Task<IReadOnlyList<ReferencePack>> WithPatchesAsync(
        RegistryLocation location, RegistryIndex? index, IReadOnlyList<ReferencePack> packs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(packs);
        var result = new List<ReferencePack>(packs.Count);
        foreach (var pack in packs)
        {
            if (!WantsPatch(pack)
                || index?.Find(pack.Manifest.Game)?.AllPacks.FirstOrDefault(p => p.Language == pack.Manifest.Language && p.Id == pack.Manifest.Id) is not { } listed)
            {
                result.Add(pack);
                continue;
            }

            var fetched = await fetcher.FetchAsync(location, listed, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (fetched.Pack is { PatchFile: { } archive } cached && cached.Manifest.Patch!.Sha256 == pack.Manifest.Patch!.Sha256)
            {
                result.Add(pack with { PatchArchive = archive });
                continue;
            }

            _logger.LogWarning("The patch of reference pack {Language}/{Pack} left out: {Problem} ({Detail})", listed.Language, listed.Id, fetched.Problem, fetched.Detail);
            result.Add(pack);
        }

        return result;
    }

    private static bool WantsPatch(ReferencePack pack) =>
        pack is { SameBuild: true, PatchArchive: null, Manifest.Patch: { Size: <= MaxPatchSize } };

    private static Packs.StringTable? ReadStrings(Packs.CachedPack cached)
    {
        try
        {
            return cached.ReadStrings().Value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
