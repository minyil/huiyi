namespace HuiYi.Tests;

/// Meeting ids and screenshot file names come from files people send and from the sync server; none may point
/// outside the folder the app keeps them in.
public sealed class SafeNamesTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "huiyi-safenames-test-" + Guid.NewGuid().ToString("N"));
    private string Store => Path.Combine(root, "Sessions");

    [Theory]
    [InlineData("20261218-101010-ab12")]
    [InlineData("0f8c2d1e9a7b4c3d8e6f5a4b3c2d1e0f")]
    [InlineData("A1B2C3D4-E5F6-4711-8899-AABBCCDDEEFF")]
    [InlineData("a1b2c3d4e5.png")]
    public void PlainNamesAreAccepted(string name) => Assert.True(SafeNames.IsPlain(name));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData("a.")]
    [InlineData(" a")]
    [InlineData("../x")]
    [InlineData("..\\x")]
    [InlineData("a/b")]
    [InlineData("C:\\Users\\v\\id.jpg")]
    [InlineData("C:x.png")]
    [InlineData("/etc/passwd")]
    [InlineData("\\\\attacker.example\\s\\x.png")]
    [InlineData("a\0b")]
    [InlineData("a|b")]
    public void NamesThatCouldLeaveTheFolderAreRefused(string? name)
    {
        Assert.False(SafeNames.IsPlain(name));
        Assert.Null(SafeNames.Child(root, name));
    }

    [Fact]
    public void ChildStaysDirectlyInsideTheFolder() =>
        Assert.Equal(Path.Combine(Path.GetFullPath(root), "x.png"), SafeNames.Child(root + Path.DirectorySeparatorChar, "x.png"));

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a.")]
    public void SyncedMeetingWithAnEscapingIdIsRefused(string id)
    {
        var store = new SessionStore(Store);
        Assert.False(store.UpsertSynced(Completed(id)));
        Assert.Empty(store.All);
        Assert.False(File.Exists(Path.Combine(root, "session.json")));
        Assert.Throws<ArgumentException>(() => store.Folder(id));
    }

    [Fact]
    public void MeetingFileWithAnEscapingIdIsNotLoadedAndCannotDeleteTheDataFolder()
    {
        var planted = Path.Combine(Store, "planted");
        Directory.CreateDirectory(planted);
        File.WriteAllText(Path.Combine(planted, "session.json"),
            System.Text.Json.JsonSerializer.Serialize(Completed(".."), Json.Options));
        var keep = Path.Combine(root, "settings.json");
        File.WriteAllText(keep, "{}");

        var store = new SessionStore(Store);
        Assert.Empty(store.All);
        Assert.False(store.DeleteSynced(".."));
        Assert.True(File.Exists(keep));
    }

    [Fact]
    public void SyncedScreenshotsThatPointElsewhereAreDropped()
    {
        var store = new SessionStore(Store);
        var s = Completed("20261218-101010-ab12");
        s.Snapshots =
        [
            new() { Id = "ok", FileName = "a1b2c3d4e5.png" },
            new() { Id = "up", FileName = "../../settings.json" },
            new() { Id = "abs", FileName = Path.Combine(Path.GetTempPath(), "x.png") },
            new() { Id = "unc", FileName = "\\\\attacker.example\\s\\x.png" },
        ];
        Assert.True(store.UpsertSynced(s));

        var kept = Assert.Single(store.Get(s.Id)!.Snapshots!);
        Assert.Equal("ok", kept.Id);
        Assert.Equal(Path.Combine(store.Folder(s.Id), "snapshots", "a1b2c3d4e5.png"), store.SnapshotPath(s.Id, kept));
        Assert.Single(new SessionStore(Store).Get(s.Id)!.Snapshots!);
    }

    [Fact]
    public void ImportedMeetingKeepsNoScreenshots()
    {
        var store = new SessionStore(Store);
        var s = Completed("ignored");
        s.Snapshots = [new() { Id = "x", FileName = "../../settings.json" }];
        var id = store.Import(s);
        Assert.Null(store.Get(id)!.Snapshots);
    }

    [Fact]
    public void RemovingAScreenshotNeverDeletesAFileOutsideItsFolder()
    {
        var store = new SessionStore(Store);
        var s = Completed("20261218-101010-ab12");
        Assert.True(store.UpsertSynced(s));
        var victim = Path.Combine(root, "settings.json");
        File.WriteAllText(victim, "{}");

        // A screenshot entry that got past loading (say, written by an older version) is still resolved safely.
        var bad = new MeetingSnapshot { Id = "bad", FileName = "../../settings.json" };
        Assert.Null(store.SnapshotPath(s.Id, bad));
        store.Get(s.Id)!.Snapshots = [bad];
        store.RemoveSnapshot(s.Id, "bad");
        Assert.True(File.Exists(victim));
    }

    private static Session Completed(string id)
    {
        var start = new DateTime(2026, 12, 18, 2, 0, 0, DateTimeKind.Utc);
        return new Session
        {
            Id = id, Title = "t", StartedAt = start, EndedAt = start.AddMinutes(5),
            Lines = [new() { Id = "l", T = 1, End = 2, Src = "hello" }],
        };
    }

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch { }
    }
}
