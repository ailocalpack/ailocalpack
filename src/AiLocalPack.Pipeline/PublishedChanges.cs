using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Packs;
using AiLocalPack.Core.Patches;
using AiLocalPack.Core.Storage;

namespace AiLocalPack.Pipeline;

/// <summary>What <see cref="PublishedChanges"/> laid out for one reference pack.</summary>
/// <param name="Folder">Its folder in the workspace (<c>published/en-full</c>).</param>
/// <param name="Files">The changed files compared; 0 = only the translations.</param>
/// <param name="Located">Translations found in the changed bytes.</param>
/// <param name="Encodings">The text encodings they were found in.</param>
internal sealed record PublishedPack(string Language, string Folder, int Translations, int Files, int Changes, int Located, IReadOnlyList<string> Encodings);

/// <summary>
/// Shows the agent that writes its own reader what the published translations of the game did to its files (decided
/// 2026-12-31, _Head start_ in <c>docs/generation.md</c>). Per reference, in the workspace's
/// <c>published/&lt;language&gt;-&lt;pack&gt;/</c>: <c>translations.json</c> (its translations with the hashes of their originals), and for a
/// binary patch made for the game's build <c>after/</c> (the patched files) and <c>changes.json</c>
/// (<see cref="FileComparison"/>: each changed stretch before and after, and where the pack's translations stand in the
/// new file and in which encoding). The game folder is only read. Best effort: what can't be made is logged and left out.
/// </summary>
internal static class PublishedChanges
{
    /// <summary>Changed files of more than this in all aren't patched for a comparison.</summary>
    public const long MaxTotalSize = 1L << 30;

    /// <summary>A larger file is patched but not compared (it is read into memory).</summary>
    public const long MaxComparedSize = 256L << 20;

    public const int ChangesListed = 2000;
    public const int StringsListed = 1000;

    private const int ShownBytes = 160;
    private const int SearchedBytes = 8 << 20;
    private const int Context = 32;

    private static readonly JsonSerializerOptions Json = new(PublishedJsonContext.Default.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static IReadOnlyList<PublishedPack> Write(GenerationStepContext context, ReferenceSet references, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(references);
        var root = context.Files.AgentPublishedFolder;
        var packs = new List<PublishedPack>();
        try
        {
            FolderCopy.Delete(root);
            foreach (var reference in references.Packs)
            {
                if (WritePack(context, reference, root, cancellationToken) is { } pack)
                {
                    packs.Add(pack);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Log($"The published translations can't be laid out for the agent: {e.Message}");
        }

        return packs;
    }

    /// <summary>Deletes the patched copies once the strings are read (they can be as large as the game's own files); the rest stays.</summary>
    public static void DeleteCopies(GenerationStepContext context)
    {
        try
        {
            if (Directory.Exists(context.Files.AgentPublishedFolder))
            {
                foreach (var pack in Directory.GetDirectories(context.Files.AgentPublishedFolder))
                {
                    FolderCopy.Delete(Path.Combine(pack, "after"));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Log($"The patched copies in {context.Files.AgentPublishedFolder} can't be deleted: {e.Message}");
        }
    }

    private static PublishedPack? WritePack(GenerationStepContext context, ReferencePack reference, string root, CancellationToken cancellationToken)
    {
        var manifest = reference.Manifest;
        var name = $"{manifest.Language}-{manifest.Id}";
        var folder = Path.Combine(root, name);
        var translations = reference.Strings?.Strings.Where(s => !string.IsNullOrEmpty(s.Value)).OrderBy(s => s.Key, StringComparer.Ordinal).ToList() ?? [];
        if (translations.Count > 0)
        {
            Directory.CreateDirectory(folder);
            WriteJson(Path.Combine(folder, "translations.json"), new PublishedTranslationsJson(
                manifest.Language,
                [.. translations.Select(t => new PublishedTranslationJson(t.Key, t.Value, reference.Strings!.Originals.GetValueOrDefault(t.Key)))]));
        }

        var files = reference.PatchArchive is { } archive ? Compare(context, reference, archive, folder, translations, cancellationToken) : [];
        return translations.Count == 0 && files.Count == 0
            ? null
            : new PublishedPack(
                manifest.Language, $"published/{name}", translations.Count, files.Count, files.Sum(f => f.ChangeCount), files.Sum(f => f.StringCount),
                [.. files.Select(f => f.Encoding).OfType<string>().Distinct(StringComparer.Ordinal)]);
    }

    private static List<PublishedFileJson> Compare(
        GenerationStepContext context, ReferencePack reference, string archive, string folder, List<KeyValuePair<string, string>> translations, CancellationToken cancellationToken)
    {
        var manifest = reference.Manifest;
        var label = $"{manifest.Language}/{manifest.Id}";
        if (manifest.Patch is not { } patch || manifest.Builds.Count != 1)
        {
            return [];
        }

        var game = context.GameFolder;
        var paths = patch.Files.Keys.Order(StringComparer.Ordinal).ToList();
        var size = paths.Select(p => new FileInfo(PathIn(game, p))).Where(f => f.Exists).Sum(f => f.Length);
        if (size > MaxTotalSize)
        {
            context.Log($"Reference {label}: its patch changes {size} bytes of files, too many to compare.");
            return [];
        }

        var after = Path.Combine(folder, "after");
        Directory.CreateDirectory(after);
        if (new PatchApplier(new FileHashCache()).Apply(manifest, archive, game, after, cancellationToken: cancellationToken) is { Failure: { } failure })
        {
            FolderCopy.Delete(after);
            context.Log($"Reference {label}: its patch can't be applied to a copy ({failure.Problem}{(failure.File is { } file ? $", {file}" : "")}); only its translations and file names are used.");
            return [];
        }

        var encodings = Encodings(manifest.Language);
        var files = new List<PublishedFileJson>();
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (before, now) = (PathIn(game, path), PathIn(after, path));
            files.Add(new FileInfo(before).Length > MaxComparedSize || new FileInfo(now).Length > MaxComparedSize
                ? new PublishedFileJson(path, new FileInfo(before).Length, new FileInfo(now).Length, 0, 0, null, "Too large to compare here.", [], [])
                : CompareFile(path, File.ReadAllBytes(before), File.ReadAllBytes(now), translations, encodings, cancellationToken));
        }

        WriteJson(Path.Combine(folder, "changes.json"), new PublishedChangesJson(files));
        return files;
    }

    private static PublishedFileJson CompareFile(
        string path, byte[] before, byte[] after, List<KeyValuePair<string, string>> translations, IReadOnlyList<Encoding> encodings, CancellationToken cancellationToken)
    {
        var compared = FileComparison.Compare(before, after, cancellationToken: cancellationToken);
        var windows = Windows(compared.Changes, after.Length);
        var encoding = encodings
            .Select(e => (Encoding: e, Found: Sample(translations).Count(t => Bytes(e, t) is { } bytes && Find(after, windows, bytes) >= 0)))
            .Where(e => e.Found > 0)
            .OrderByDescending(e => e.Found)
            .Select(e => e.Encoding)
            .FirstOrDefault();
        var strings = new List<PublishedStringJson>();
        if (encoding is not null)
        {
            foreach (var (key, text) in translations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A very short text would be found anywhere.
                if (text.Length >= 3 && Bytes(encoding, text) is { } bytes && Find(after, windows, bytes) is >= 0 and var at)
                {
                    strings.Add(new PublishedStringJson(at, bytes.Length, key, text));
                }
            }
        }

        var note = compared.Complete ? null
            : "The comparison stopped before the end of the file: from its last change on nothing lines up any more, or there are too many changes. The data is probably compressed or encrypted, or the file was laid out anew.";
        return new PublishedFileJson(
            path, before.Length, after.Length, compared.Changes.Count, strings.Count, encoding?.WebName, note,
            [.. compared.Changes.Take(ChangesListed).Select(c => new PublishedChangeJson(
                c.Offset, c.Length, c.NewOffset, c.NewLength,
                Show(before.AsSpan(c.Offset, c.Length), encoding), Show(after.AsSpan(c.NewOffset, c.NewLength), encoding)))],
            [.. strings.OrderBy(s => s.NewOffset).Take(StringsListed)]);
    }

    /// <summary>The changed stretches of the new file with a little around them (a translation may share its first letters with the original), joined where they touch.</summary>
    private static List<(int Start, int End)> Windows(IReadOnlyList<FileChange> changes, int length)
    {
        var windows = new List<(int Start, int End)>();
        var total = 0;
        foreach (var change in changes)
        {
            var start = Math.Max(0, change.NewOffset - Context);
            var end = Math.Min(length, change.NewOffset + change.NewLength + Context);
            if (windows.Count > 0 && start <= windows[^1].End)
            {
                total += end - windows[^1].End;
                windows[^1] = (windows[^1].Start, Math.Max(end, windows[^1].End));
            }
            else
            {
                total += end - start;
                windows.Add((start, end));
            }

            if (total > SearchedBytes)
            {
                windows[^1] = (windows[^1].Start, Math.Max(windows[^1].Start, windows[^1].End - (total - SearchedBytes)));
                break;
            }
        }

        return windows;
    }

    private static int Find(byte[] data, List<(int Start, int End)> windows, byte[] text)
    {
        foreach (var (start, end) in windows)
        {
            var at = data.AsSpan(start, end - start).IndexOf(text);
            if (at >= 0)
            {
                return start + at;
            }
        }

        return -1;
    }

    /// <summary>Texts that tell the encodings apart: with letters outside ASCII, long enough not to turn up by chance.</summary>
    private static IEnumerable<string> Sample(List<KeyValuePair<string, string>> translations) => translations
        .Select(t => t.Value)
        .Where(t => t.Length is >= 4 and <= 200)
        .Distinct(StringComparer.Ordinal)
        .OrderByDescending(t => t.Any(c => c > 0x7F))
        .Take(60);

    private static byte[]? Bytes(Encoding encoding, string text)
    {
        try
        {
            return encoding.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>UTF-8 and UTF-16, then the code pages older games keep the language's script in; each refuses what it can't hold.</summary>
    internal static IReadOnlyList<Encoding> Encodings(string language)
    {
        int[] pages = LanguageKinship.Script(language) switch
        {
            "Cyrl" => [1251, 866, 20866],
            "Grek" => [1253],
            "Arab" => [1256],
            "Thai" => [874],
            "Hans" => [936],
            "Hant" => [950],
            "Jpan" => [932],
            "Kore" => [949],
            _ => [1252, 1250, 1254, 850, 852],
        };
        return
        [
            new UTF8Encoding(false, true),
            new UnicodeEncoding(false, false, true),
            new UnicodeEncoding(true, false, true),
            .. pages.Select(p => CodePagesEncodingProvider.Instance.GetEncoding(p, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)).OfType<Encoding>(),
        ];
    }

    /// <summary>The bytes as text when they read as text, else as hex; the first <see cref="ShownBytes"/>.</summary>
    private static string Show(ReadOnlySpan<byte> bytes, Encoding? encoding)
    {
        var cut = bytes.Length > ShownBytes;
        var shown = cut ? bytes[..ShownBytes] : bytes;
        // Plain ASCII first: a translation can be in another encoding than the original (UTF-16 would read "New Game" as Chinese).
        var text = shown.Contains((byte)0) ? null : Text(shown, Encoding.ASCII);
        text ??= (encoding is null ? null : Text(shown, encoding)) ?? Text(shown, Encoding.ASCII);
        return (text ?? "hex:" + Convert.ToHexStringLower(shown)) + (cut ? "…" : "");
    }

    private static string? Text(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        var lenient = (Encoding)encoding.Clone();
        lenient.DecoderFallback = new DecoderReplacementFallback("\uFFFD");
        var text = lenient.GetString(bytes);
        // A change can start or end in the middle of a letter: one broken letter at either end is fine.
        var inner = text.Length > 2 ? text.AsSpan(1, text.Length - 2) : text;
        foreach (var c in inner)
        {
            if (c == '\uFFFD' || (char.IsControl(c) && c is not ('\n' or '\r' or '\t' or '\0')))
            {
                return null;
            }
        }

        return text;
    }

    private static string PathIn(string folder, string path) => Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));

    private static void WriteJson<T>(string path, T value) => AtomicFile.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, Json.GetTypeInfo(typeof(T))));

    /// <summary>One line per pack for the prompt.</summary>
    public static string Describe(IReadOnlyList<PublishedPack> packs) => string.Join("\n", packs.Select(p =>
        $"- `{p.Folder}/` ({PromptValues.LanguageName(p.Language)}): "
        + string.Join("; ", new[]
        {
            p.Translations > 0 ? $"{Number(p.Translations)} translations in `translations.json`" : null,
            p.Files > 0 ? $"{Number(p.Files)} changed files in `after/`, {Number(p.Changes)} changes in `changes.json`" : null,
            p.Located > 0 ? $"{Number(p.Located)} of the translations found in them, encoded as {string.Join(", ", p.Encodings)}" : null,
        }.OfType<string>()) + "."));

    private static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
}

internal sealed record PublishedTranslationsJson(string Language, IReadOnlyList<PublishedTranslationJson> Strings);

internal sealed record PublishedTranslationJson(string Key, string Translation, string? OriginalHash);

internal sealed record PublishedChangesJson(IReadOnlyList<PublishedFileJson> Files);

internal sealed record PublishedFileJson(
    string File, long Size, long NewSize, int ChangeCount, int StringCount, string? Encoding, string? Note,
    IReadOnlyList<PublishedChangeJson> Changes, IReadOnlyList<PublishedStringJson> Strings);

internal sealed record PublishedChangeJson(int Offset, int Length, int NewOffset, int NewLength, string Before, string After);

internal sealed record PublishedStringJson(int NewOffset, int NewLength, string Key, string Translation);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PublishedTranslationsJson))]
[JsonSerializable(typeof(PublishedChangesJson))]
internal sealed partial class PublishedJsonContext : JsonSerializerContext;
