using Savepoint.Core.Api;
using Savepoint.Core.Paths;
using Savepoint.Core.Scanning;
using Savepoint.Core.Sync;

namespace Savepoint.Core.Tests;

public class PathVariableTests
{
    private static readonly string Base = Path.Combine(Path.GetTempPath(), "sp-vars");

    private static VariablePathEnvironment Env(params (string, string)[] vars) =>
        new(new DictionaryPathEnvironment(new Dictionary<string, string> { ["APPDATA"] = Path.Combine(Base, "Roaming") }),
            vars.ToDictionary(v => v.Item1, v => v.Item2));

    [Fact]
    public void UserVariablesResolveAlongsideBuiltIns()
    {
        var env = Env(("GBAROM", Path.Combine(Base, "GBA", "ROMS")), ("n64_2", Path.Combine(Base, "N64")));
        Assert.Equal(Path.Combine(Base, "GBA", "ROMS", "Pokemon Emerald"), PathTemplate.Resolve(@"%GBAROM%\Pokemon Emerald", env));
        Assert.Equal(Path.Combine(Base, "N64"), PathTemplate.Resolve("%N64_2%", env)); // digits, any case
        Assert.Equal(Path.Combine(Base, "Roaming", "x"), PathTemplate.Resolve(@"%APPDATA%\x", env));
    }

    [Fact]
    public void MissingUserVariableIsReportedByName()
    {
        var ex = Assert.Throws<PathTemplateException>(() => PathTemplate.Resolve(@"%GBAROM%\x", Env()));
        Assert.Equal("GBAROM", ex.MissingVariable);
        Assert.Contains("isn't set on this PC", ex.Message);
    }

    [Fact]
    public void VariablesCanBeChangedAtRuntime()
    {
        var env = Env(("GBAROM", Path.Combine(Base, "A")));
        env.SetVariables(new Dictionary<string, string> { ["%gbarom%"] = Path.Combine(Base, "B") });
        Assert.Equal(Path.Combine(Base, "B"), PathTemplate.Resolve("%GBAROM%", env));
    }

    [Fact]
    public void ToTemplateUsesUserVariables()
    {
        var env = Env(("GBAROM", Path.Combine(Base, "GBA", "ROMS")));
        Assert.Equal(@"%GBAROM%\Zelda", PathTemplate.ToTemplate(Path.Combine(Base, "GBA", "ROMS", "Zelda"), env));
    }

    [Theory]
    [InlineData("GBAROM", true)]
    [InlineData("gba_rom2", true)]
    [InlineData("2GBA", false)]
    [InlineData("GBA ROM", false)]
    [InlineData("APPDATA", false)] // built-in
    public void VariableNames(string name, bool ok) => Assert.Equal(ok, PathTemplate.IsValidVariableName(name));

    [Fact]
    public void VariablesIn() =>
        Assert.Equal(new[] { "GBAROM", "APPDATA" }, PathTemplate.VariablesIn(@"%GBAROM%\x\%appdata%\%GBAROM%"));
}

public class FilterAndLimitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sp-filter-" + Guid.NewGuid().ToString("N"));
    public FilterAndLimitTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private void Write(string rel, int size)
    {
        var p = Path.Combine(_dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, new byte[size]);
    }

    [Fact]
    public void IncludesSelectFilesAndExcludesStillApply()
    {
        Write("Pokemon.gba", 10);
        Write("Pokemon.sav", 5);
        Write("Pokemon.ss1", 5);
        Write("Pokemon.ss1.tmp", 5);
        var f = new FileFilter(new[] { "*.sav", "*.ss?" }, new[] { "*.tmp" });
        var m = new Scanner().Scan(new[] { new ResolvedRoot("folder", _dir) }, f, null, null);
        Assert.Equal(new[] { "folder/Pokemon.sav", "folder/Pokemon.ss1" }, m.Entries.Select(e => e.Path));
    }

    [Fact]
    public void FilesOverTheLimitAreSkippedNotHashed()
    {
        Write("small.sav", 100);
        Write("disc.iso", 5000);
        var m = new Scanner().Scan(new[] { new ResolvedRoot("folder", _dir) }, FileFilter.All, null, maxFileSize: 1000);
        Assert.Equal(new[] { "folder/small.sav" }, m.Entries.Select(e => e.Path));
        var s = Assert.Single(m.Skipped);
        Assert.Equal(("folder/disc.iso", 5000L), (s.Path, s.Size));
    }
}

public class CollectionFolderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sp-coll-" + Guid.NewGuid().ToString("N"));
    public CollectionFolderTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void ListsGameFoldersOnly()
    {
        foreach (var d in new[] { "Pokemon Emerald", "Metroid Fusion", ".stfolder" }) Directory.CreateDirectory(Path.Combine(_dir, d));
        File.WriteAllText(Path.Combine(_dir, "loose.gba"), "x");
        Assert.Equal(new[] { "Metroid Fusion", "Pokemon Emerald" }, CollectionFolders.List(_dir));
        Assert.Empty(CollectionFolders.List(Path.Combine(_dir, "missing")));
    }

    [Fact]
    public void FindNewIsCaseInsensitive() =>
        Assert.Equal(new[] { "Zelda" }, CollectionFolders.FindNew(new[] { "pokemon emerald", "Zelda" }, new[] { "Pokemon Emerald" }));

    [Theory]
    [InlineData("Pokemon Emerald", true)]
    [InlineData("Name.", false)]
    [InlineData(" lead", false)]
    [InlineData("a:b", false)]
    public void UsableNames(string name, bool ok) => Assert.Equal(ok, CollectionFolders.IsUsableName(name));
}

/// <summary>A GBA-style collection (one folder per game, ROM next to its saves) on two PCs.</summary>
public class CollectionSyncTests : IDisposable
{
    private readonly FakeServer _server = new();
    private readonly TestMachine _pc;
    private readonly TestMachine _laptop;
    private static readonly DateTime T0 = new(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);

    public CollectionSyncTests()
    {
        _pc = new TestMachine(new FakeApi(_server, "pc"), "pc");
        _laptop = new TestMachine(new FakeApi(_server, "laptop"), "laptop");
    }

    public void Dispose()
    {
        _pc.Dispose();
        _laptop.Dispose();
    }

    // TestMachine's %APPDATA% stands in for each PC's own %GBAROM% folder.
    private Game AddGame(Collection c, string folder) => _server.EnsureCollectionGame(c.Id, folder);

    [Fact]
    public async Task RomAndSavesReachTheOtherPcThenOnlySavesChange()
    {
        var c = _server.AddCollection("GBA", "%APPDATA%");
        _pc.Write("Pokemon Emerald.gba", new string('R', 4000), T0, sub: "Pokemon Emerald");
        _pc.Write("Pokemon Emerald.sav", "badge 1", T0, sub: "Pokemon Emerald");
        var game = AddGame(c, "Pokemon Emerald");

        Assert.Equal(SyncOutcome.Pushed, (await _pc.Engine.PushAsync(game, VersionTypes.Session)).Outcome);
        // The laptop has no folder yet: the pull creates it with the ROM and the save.
        Assert.Equal(SyncOutcome.Restored, (await _laptop.Engine.PullCheckAsync(game)).Outcome);
        Assert.Equal("badge 1", _laptop.Read("Pokemon Emerald.sav", sub: "Pokemon Emerald"));
        Assert.Equal(4000, _laptop.Read("Pokemon Emerald.gba", sub: "Pokemon Emerald")!.Length);

        var uploads = _server.BlobUploads;
        _laptop.Write("Pokemon Emerald.sav", "badge 2", T0.AddHours(1), sub: "Pokemon Emerald");
        await _laptop.Engine.PushAsync(game, VersionTypes.Session);
        Assert.Equal(uploads + 1, _server.BlobUploads); // only the save, not the ROM again
    }

    [Fact]
    public async Task IncludesKeepRestoresAwayFromOtherFiles()
    {
        var c = _server.AddCollection("GBA", "%APPDATA%", "*.sav");
        var game = AddGame(c, "Zelda");
        _pc.Write("Zelda.sav", "pc save", T0, sub: "Zelda");
        await _pc.Engine.PushAsync(game, VersionTypes.Session);

        _laptop.Write("Zelda.gba", "laptop's own ROM dump", T0, sub: "Zelda");
        _laptop.Write("notes.txt", "mine", T0, sub: "Zelda");
        await _laptop.Engine.PullCheckAsync(game);
        Assert.Equal("pc save", _laptop.Read("Zelda.sav", sub: "Zelda"));
        Assert.Equal("laptop's own ROM dump", _laptop.Read("Zelda.gba", sub: "Zelda"));
        Assert.Equal("mine", _laptop.Read("notes.txt", sub: "Zelda"));
        Assert.DoesNotContain(_server.Versions.Values.SelectMany(v => v.Files!), f => f.Path.EndsWith(".gba"));
    }

    [Fact]
    public async Task OversizedFilesAreSkippedReportedAndNeverDeleted()
    {
        _server.MaxFileSize = 1000;
        var c = _server.AddCollection("PS2", "%APPDATA%");
        var game = AddGame(c, "Okami");
        _pc.Write("Okami.iso", new string('I', 5000), T0, sub: "Okami");
        _pc.Write("Okami.mcd", "memory card", T0, sub: "Okami");

        var r = await _pc.Engine.PushAsync(game, VersionTypes.Session);
        Assert.Equal(SyncOutcome.Pushed, r.Outcome);
        var v = _server.Versions[r.Version!.Id];
        Assert.Equal(new[] { "folder/Okami.mcd" }, v.Files!.Select(f => f.Path));
        Assert.Equal("folder/Okami.iso", Assert.Single(v.Skipped).Path);
        var note = Assert.Single(_pc.Notifications, n => n.Kind == NotificationKind.FilesSkipped);
        Assert.Contains("Okami.iso", note.Message);

        // Rescanning with the same big file doesn't notify again.
        _pc.Write("Okami.mcd", "memory card 2", T0.AddHours(1), sub: "Okami");
        await _pc.Engine.PushAsync(game, VersionTypes.Session);
        Assert.Single(_pc.Notifications, n => n.Kind == NotificationKind.FilesSkipped);

        // A restore on this PC leaves the big file alone.
        _server.Promote(r.Version.Id, null);
        await _pc.Engine.PullCheckAsync(game);
        Assert.Equal("memory card", _pc.Read("Okami.mcd", sub: "Okami"));
        Assert.Equal(5000, _pc.Read("Okami.iso", sub: "Okami")!.Length);
    }

    [Fact]
    public async Task SyncManyUsesOneHeadsCallAndOnlyTouchesWhatChanged()
    {
        var c = _server.AddCollection("GBA", "%APPDATA%");
        var games = new List<Game>();
        for (var i = 0; i < 6; i++)
        {
            var name = $"Game {i}";
            _pc.Write($"{name}.sav", "v1", T0, sub: name);
            games.Add(AddGame(c, name));
        }
        var first = await _pc.Engine.SyncManyAsync(games, VersionTypes.Offline);
        Assert.All(first, r => Assert.Equal(SyncOutcome.Pushed, r.Result.Outcome));

        await _laptop.Engine.SyncManyAsync(games, VersionTypes.Offline);
        Assert.Equal("v1", _laptop.Read("Game 3.sav", sub: "Game 3"));

        // Laptop plays two games; the PC picks up exactly those.
        _laptop.Write("Game 1.sav", "v2", T0.AddHours(1), sub: "Game 1");
        _laptop.Write("Game 4.sav", "v2", T0.AddHours(1), sub: "Game 4");
        var laptopRun = await _laptop.Engine.SyncManyAsync(games, VersionTypes.Session);
        Assert.Equal(2, laptopRun.Count(r => r.Result.Outcome == SyncOutcome.Pushed));

        var before = _server.HeadsCalls;
        var pcRun = await _pc.Engine.SyncManyAsync(games, VersionTypes.Checkpoint);
        Assert.Equal(2, pcRun.Count(r => r.Result.Outcome == SyncOutcome.Restored));
        Assert.Equal(4, pcRun.Count(r => r.Result.Outcome == SyncOutcome.NoChange));
        Assert.Equal("v2", _pc.Read("Game 4.sav", sub: "Game 4"));
        // One call for the batch plus one per pulled game; unchanged games cost none.
        Assert.Equal(before + 1 + 2, _server.HeadsCalls);
    }
}
