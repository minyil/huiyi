namespace HuiYi.Tests;

/// Meeting ids come from files people send and from the sync server; none may point outside the folder the app
/// keeps meetings in.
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
