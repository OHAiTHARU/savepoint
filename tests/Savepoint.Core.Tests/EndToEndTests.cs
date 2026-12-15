using Savepoint.Core.Api;
using Savepoint.Core.Paths;
using Savepoint.Core.Sync;

namespace Savepoint.Core.Tests;

/// <summary>
/// Two engines against a real savepoint-server (DESIGN §9 "End to end"). Skipped unless
/// SAVEPOINT_E2E_URL, SAVEPOINT_E2E_KEY_A and SAVEPOINT_E2E_KEY_B are set, e.g.:
///   docker run -p 8080:8080 -e SAVEPOINT_ADMIN_PASSWORD=… savepoint-server
/// then create two machine keys in the web UI.
/// </summary>
public class EndToEndTests
{
    private static readonly string? Url = Environment.GetEnvironmentVariable("SAVEPOINT_E2E_URL");
    private static readonly string? KeyA = Environment.GetEnvironmentVariable("SAVEPOINT_E2E_KEY_A");
    private static readonly string? KeyB = Environment.GetEnvironmentVariable("SAVEPOINT_E2E_KEY_B");

    private static bool Enabled => !string.IsNullOrEmpty(Url) && !string.IsNullOrEmpty(KeyA) && !string.IsNullOrEmpty(KeyB);

    [SkippableFact]
    public async Task TwoMachinesSyncThroughTheRealServer()
    {
        Skip.IfNot(Enabled, "SAVEPOINT_E2E_* not set");
        using var apiA = new SavepointApi(Url!, KeyA!);
        using var apiB = new SavepointApi(Url!, KeyB!);
        using var pc = new TestMachine(apiA, "pc");
        using var laptop = new TestMachine(apiB, "laptop");

        var meA = await apiA.GetMeAsync();
        await apiB.GetMeAsync();
        Assert.True(Math.Abs(apiA.ClockOffset.TotalSeconds) < 30, $"clock offset {apiA.ClockOffset}");

        var game = await apiA.CreateGameAsync(new GameInput
        {
            Name = "E2E " + Guid.NewGuid().ToString("N")[..8],
            Roots = new() { new RootInput("saves", @"%APPDATA%\Game") },
            ExeNames = new() { "e2e.exe" },
            Excludes = new() { "**/*.tmp" },
            SyncMode = SyncModes.Auto,
        });
        // Each machine sees the game with its own resolved roots.
        game = (await apiB.GetGamesAsync()).Single(g => g.Id == game.Id);

        var t0 = DateTime.UtcNow.AddHours(-3);
        pc.Write("ER0000.sl2", new string('s', 300_000), t0);
        pc.Write("nested/profile.dat", "profile", t0);
        pc.Write("junk.tmp", "excluded", t0);
        var push = await pc.Engine.PushAsync(game, VersionTypes.Session);
        Assert.Equal(SyncOutcome.Pushed, push.Outcome);
        Assert.Equal(meA.Id, push.Version!.MachineId);
        Assert.Equal(2, push.Version.FileCount);

        var pull = await laptop.Engine.PullCheckAsync(game);
        Assert.Equal(SyncOutcome.Restored, pull.Outcome);
        Assert.Equal("profile", laptop.Read("nested/profile.dat"));
        Assert.Null(laptop.Read("junk.tmp"));

        // Laptop plays and saves; PC picks it up.
        laptop.Write("ER0000.sl2", new string('t', 300_001), t0.AddHours(1));
        Assert.Equal(SyncOutcome.Pushed, (await laptop.Engine.PushAsync(game, VersionTypes.Checkpoint)).Outcome);
        Assert.Equal(SyncOutcome.Restored, (await pc.Engine.PullCheckAsync(game)).Outcome);
        Assert.Equal(300_001, new FileInfo(Path.Combine(pc.SaveDir(), "ER0000.sl2")).Length);

        // Both change it: a real 409/conflict round trip through the server.
        pc.Write("ER0000.sl2", "pc wins", t0.AddHours(3));
        laptop.Write("ER0000.sl2", "laptop loses", t0.AddHours(2));
        Assert.Equal(SyncOutcome.Pushed, (await pc.Engine.PushAsync(game, VersionTypes.Session)).Outcome);
        var conflict = await laptop.Engine.PushAsync(game, VersionTypes.Session);
        Assert.Equal(SyncOutcome.ConflictResolvedServer, conflict.Outcome);
        Assert.Equal("pc wins", laptop.Read("ER0000.sl2"));

        // Turn the game off on the laptop: the server reports it and refuses its uploads.
        var off = await apiB.SetSyncEnabledAsync(game.Id, false);
        Assert.False(off.SyncEnabled);
        Assert.Contains(meA.Id, off.SyncMachines!);
        Assert.False((await apiB.GetGamesAsync()).Single(g => g.Id == game.Id).SyncEnabled);
        Assert.True((await apiA.GetGamesAsync()).Single(g => g.Id == game.Id).SyncEnabled);
        laptop.Write("ER0000.sl2", "laptop after opt-out", t0.AddHours(4));
        var refused = await laptop.Engine.PushAsync(off, VersionTypes.Manual);
        Assert.Equal(SyncOutcome.Failed, refused.Outcome);
        Assert.Contains("sync on this machine", refused.Message);
        Assert.True((await apiB.SetSyncEnabledAsync(game.Id, true)).SyncEnabled);

        // ---- Emulator collection: one folder per game, ROM next to its saves, and each
        // PC keeps the ROM folder somewhere else (%GBAROM%).
        var coll = await apiA.CreateCollectionAsync(new CollectionInput
        {
            Name = "GBA " + Guid.NewGuid().ToString("N")[..6],
            RootTemplate = "%GBAROM%",
            ExeNames = new() { "mGBA.exe" },
            SyncMode = SyncModes.Auto,
        });
        var pcRoms = PathTemplate.Resolve("%GBAROM%", pc.Paths);
        var emerald = Path.Combine(pcRoms, "Pokemon Emerald");
        Directory.CreateDirectory(emerald);
        File.WriteAllBytes(Path.Combine(emerald, "Pokemon Emerald.gba"), new byte[200_000]);
        File.WriteAllText(Path.Combine(emerald, "Pokemon Emerald.sav"), "8 badges");
        File.WriteAllText(Path.Combine(emerald, "Pokemon Emerald.ss1"), "state");

        foreach (var folder in CollectionFolders.List(pcRoms))
            await apiA.EnsureCollectionGameAsync(coll.Id, folder);
        var child = (await apiA.GetGamesAsync()).Single(g => g.CollectionId == coll.Id);
        Assert.Equal("Pokemon Emerald", child.Name);
        Assert.Equal(@"%GBAROM%\Pokemon Emerald", child.Roots.Single().PathTemplate);
        Assert.True(child.MaxFileSize > 0);
        Assert.Equal(SyncOutcome.Pushed, (await pc.Engine.PushAsync(child, VersionTypes.Session)).Outcome);

        // The laptop has never seen this game: its pull creates the folder under its own %GBAROM%.
        var laptopChild = (await apiB.GetGamesAsync()).Single(g => g.Id == child.Id);
        var many = await laptop.Engine.SyncManyAsync(new[] { laptopChild }, VersionTypes.Offline);
        Assert.Equal(SyncOutcome.Restored, many.Single().Result.Outcome);
        var laptopEmerald = Path.Combine(PathTemplate.Resolve("%GBAROM%", laptop.Paths), "Pokemon Emerald");
        Assert.Equal("8 badges", File.ReadAllText(Path.Combine(laptopEmerald, "Pokemon Emerald.sav")));
        Assert.Equal(200_000, new FileInfo(Path.Combine(laptopEmerald, "Pokemon Emerald.gba")).Length);

        // Laptop saves; only the changed save is new on the server, the ROM isn't re-uploaded.
        File.WriteAllText(Path.Combine(laptopEmerald, "Pokemon Emerald.sav"), "champion");
        var hashes = Directory.GetFiles(laptopEmerald).Select(f => Hashing.Sha256File(f)).ToList();
        Assert.Single(await apiB.CheckBlobsAsync(hashes));
        Assert.Equal(SyncOutcome.Pushed, (await laptop.Engine.PushAsync(laptopChild, VersionTypes.Session)).Outcome);
        var pcRun = await pc.Engine.SyncManyAsync(new[] { child }, VersionTypes.Checkpoint);
        Assert.Equal(SyncOutcome.Restored, pcRun.Single().Result.Outcome);
        Assert.Equal("champion", File.ReadAllText(Path.Combine(emerald, "Pokemon Emerald.sav")));

        // Second heads poll with nothing changed is served from the ETag cache.
        var heads1 = await apiB.GetHeadsAsync();
        var heads2 = await apiB.GetHeadsAsync();
        Assert.Same(heads1, heads2);
    }
}
