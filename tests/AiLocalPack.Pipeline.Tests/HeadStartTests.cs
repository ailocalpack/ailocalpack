using System.Text;
using System.Text.Json;
using AiLocalPack.Agents;
using AiLocalPack.Core.Games;
using AiLocalPack.Core.Generation;
using AiLocalPack.Core.Packs;
using AiLocalPack.Core.Patches;
using AiLocalPack.Core.Storage;
using AiLocalPack.Toolkit.Engines;
using AiLocalPack.Toolkit.Recipes;
using AiLocalPack.Toolkit.Recipes.Agent;

namespace AiLocalPack.Pipeline.Tests;

/// <summary>What an Extract run with the agent's own code starts from (decided 2026-12-31): the scripts of an earlier job of the game, and the changes published translations made.</summary>
public sealed class HeadStartTests : IDisposable
{
    private const string TextFile = "data/text.ltx";

    private readonly StageHarness _h = new();

    public HeadStartTests() => CustomFormatFixture.Create(_h.Copy);

    public void Dispose() => _h.Dispose();

    private Task<GenerationStepResult> RunAsync(ScriptedAgent agent, GenerationOptions? options = null) =>
        new ExtractStage(RecipeTools.Builtin, agent: new PipelineAgent(agent, StageHarness.Server), gameName: "Lantern Tale")
            .RunStepAsync(_h.Context(GenerationStage.Extract, "de", options), TestContext.Current.CancellationToken);

    /// <summary>Another job of the game (into Russian) next to the harness's, past Extract with scripts of its own.</summary>
    private GenerationFiles EarlierJob(string id, GenerationJobStatus status = GenerationJobStatus.Completed, GenerationStage stage = GenerationStage.Done, GameId? game = null, string tool = AgentScriptTool.ToolId)
    {
        var folder = Path.Combine(Path.GetDirectoryName(_h.Folder)!, id);
        var files = new GenerationFiles(folder);
        Directory.CreateDirectory(files.AgentScriptsFolder);
        File.WriteAllText(Path.Combine(files.AgentScriptsFolder, "extract.py"), id);
        File.WriteAllText(files.AgentStringsPath, UnknownEngineExtractTests.Strings);
        SourceStringsFile.Write(files, new SourceStrings(EngineKind.Unknown, tool, new Version(1, 0, 0), [TextFile], [new ExtractedString("data/text.ltx:1", "New Game", null, null, [])]));
        GenerationJobStore.Write(folder, GenerationJobMachine.Create(id, game ?? StageHarness.Game.Id, "Sample Quest", "ru", "fake", GenerationOptions.Default, StageHarness.T0) with { Status = status, Stage = stage });
        return files;
    }

    private string? CopiedScript()
    {
        var path = Path.Combine(_h.Files.AgentScriptsFolder, "extract.py");
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    [Fact]
    public async Task The_scripts_of_an_earlier_job_are_in_the_workspace_and_the_agent_is_told()
    {
        // Arrange
        EarlierJob("j1");
        var agent = UnknownEngineExtractTests.Extracting();

        // Act
        await RunAsync(agent);

        // Assert
        (CopiedScript(), File.Exists(Path.Combine(_h.Files.AgentEarlierFolder, "strings.json")), agent.Runs.Single().Request!.SystemPrompt!.Contains("an earlier translation of this game into Russian", StringComparison.Ordinal))
            .Should().Be(("j1", true, true));
    }

    [Fact]
    public async Task A_completed_job_is_preferred_to_a_newer_cancelled_one()
    {
        // Arrange
        EarlierJob("j1");
        EarlierJob("j2", GenerationJobStatus.Cancelled, GenerationStage.Build);

        // Act
        await RunAsync(UnknownEngineExtractTests.Extracting());

        // Assert
        CopiedScript().Should().Be("j1");
    }

    [Fact]
    public async Task Scripts_already_in_the_workspace_stay_when_the_stage_is_tried_again()
    {
        // Arrange
        EarlierJob("j1");
        Directory.CreateDirectory(_h.Files.AgentScriptsFolder);
        await File.WriteAllTextAsync(Path.Combine(_h.Files.AgentScriptsFolder, "extract.py"), "mine", TestContext.Current.CancellationToken);

        // Act
        await RunAsync(UnknownEngineExtractTests.Extracting());

        // Assert
        CopiedScript().Should().Be("mine");
    }

    [Fact]
    public async Task A_job_that_never_got_past_extract_offers_nothing()
    {
        // Arrange
        EarlierJob("j1", GenerationJobStatus.Cancelled, GenerationStage.Extract);

        // Act
        await RunAsync(UnknownEngineExtractTests.Extracting());

        // Assert
        CopiedScript().Should().BeNull();
    }

    [Fact]
    public async Task A_job_someone_works_on_is_passed_over()
    {
        // Arrange
        using var held = GenerationJobLock.TryAcquire(EarlierJob("j1").Folder);

        // Act
        await RunAsync(UnknownEngineExtractTests.Extracting());

        // Assert
        CopiedScript().Should().BeNull();
    }

    /// <summary>A Russian patch pack that changed "New Game" in the fixture's text file, in this code page.</summary>
    private GenerationOptions PublishedPatch(Encoding encoding, bool sourceMatches = true)
    {
        var original = File.ReadAllBytes(Path.Combine(_h.Copy, "data", "text.ltx"));
        var text = "New Game"u8.ToArray();
        var at = original.AsSpan().IndexOf(text);
        byte[] patched = [.. original[..at], .. encoding.GetBytes("Новая игра"), .. original[(at + text.Length)..]];
        var build = _h.Dir.Combine("patched");
        _h.Dir.File("patched/" + TextFile, patched);
        var archive = _h.Dir.Combine("patch.zip");
        var made = PatchArchiveWriter.Write(archive, path => File.OpenRead(Path.Combine(_h.Copy, path)), build, [TextFile], cancellationToken: TestContext.Current.CancellationToken);
        var originals = sourceMatches ? made.Originals : new Dictionary<string, string> { [TextFile] = new('0', 64) };
        var manifest = new PackManifest(
            "full", StageHarness.Game.Id, "ru", "Full", [new PackAuthor("alice")], [new PackRevision(1, DateTimeOffset.UnixEpoch, "alice")], PackStatus.Verified, null,
            [new PackBuild("1000", originals)], null, new PackStringsFile(PackStringsFile.DefaultPath, new string('e', 64), 10),
            new PackPatch(PackPatch.VcdiffFormat, new Uri("https://example.org/p.zip"), made.Sha256, made.Size, made.Patched),
            [], [], new PackCoverage(1, 1), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var table = new StringTable("ru", new Dictionary<string, string> { ["menu/1"] = "Новая игра" }) { Originals = new Dictionary<string, string> { ["menu/1"] = OriginalHash.Of("New Game") } };
        _h.Files.WriteReferences([new ReferencePack(manifest, table, true, archive)]);
        return new GenerationOptions(References: [new PackReference("ru", "full", 1)]);
    }

    private string Published(string name) => Path.Combine(_h.Files.AgentPublishedFolder, "ru-full", name);

    [Theory]
    [InlineData("utf-8")]
    [InlineData("windows-1251")]
    [InlineData("utf-16")]
    public async Task A_published_patch_shows_where_the_text_is_and_how_it_is_encoded(string encoding)
    {
        // Arrange
        var options = PublishedPatch(CodePagesEncodingProvider.Instance.GetEncoding(encoding) ?? Encoding.GetEncoding(encoding));

        // Act
        await RunAsync(UnknownEngineExtractTests.Extracting(), options);

        // Assert
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Published("changes.json"), TestContext.Current.CancellationToken));
        var file = json.RootElement.GetProperty("files")[0];
        (file.GetProperty("encoding").GetString(), file.GetProperty("changes")[0].GetProperty("before").GetString(), file.GetProperty("changes")[0].GetProperty("after").GetString(), file.GetProperty("strings")[0].GetProperty("key").GetString())
            .Should().Be((encoding, "New Game", "Новая игра", "menu/1"));
    }

    [Fact]
    public async Task The_agent_sees_the_patched_files_while_it_runs_and_they_go_afterwards()
    {
        // Arrange
        var options = PublishedPatch(Encoding.UTF8);
        var seen = false;
        var agent = new ScriptedAgent((run, _, _) =>
        {
            seen = File.Exists(Published("after/" + TextFile)) && run.Request!.SystemPrompt!.Contains("`published/ru-full/`", StringComparison.Ordinal);
            File.WriteAllText(_h.Files.AgentStringsPath, UnknownEngineExtractTests.Strings);
            return Task.FromResult<IReadOnlyList<AgentEvent>>([ScriptedAgent.Done]);
        });

        // Act
        await RunAsync(agent, options);

        // Assert
        (seen, Directory.Exists(Published("after"))).Should().Be((true, false));
    }

    [Fact]
    public async Task A_patch_for_other_files_leaves_its_translations_only()
    {
        // Arrange
        var options = PublishedPatch(Encoding.UTF8, sourceMatches: false);

        // Act
        await RunAsync(UnknownEngineExtractTests.Extracting(), options);

        // Assert
        (File.Exists(Published("translations.json")), File.Exists(Published("changes.json"))).Should().Be((true, false));
    }

    [Fact]
    public async Task The_log_says_how_much_of_the_published_text_was_found()
    {
        // Arrange
        var options = PublishedPatch(Encoding.UTF8);

        // Act
        await RunAsync(UnknownEngineExtractTests.Extracting(), options);

        // Assert
        _h.Log.Should().Contain("Of the 1 texts the published ru/full translates, 1 were found.");
    }
}
