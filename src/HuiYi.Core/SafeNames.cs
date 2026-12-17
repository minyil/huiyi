namespace HuiYi;

/// Names read from a file someone sent, from an imported package or from the sync server, that become one path
/// segment under a folder the app owns (a meeting's id, a screenshot's file name). Such a name must never be able to
/// point anywhere else: "..", a rooted path or a UNC share would let a crafted meeting delete, read or upload any file.
public static class SafeNames
{
    // Windows' rules on every platform, so a name that works on the Mac also works on a synced PC.
    private static readonly char[] Forbidden = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    /// True when `name` is a single plain file or folder name: no separators, no drive or share, not "." or "..".
    public static bool IsPlain(string? name, int maxLength = 128)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > maxLength) return false;
        // Windows drops trailing dots and spaces, so "..." or "a." would name some other folder.
        if (name.Trim() != name || name.EndsWith('.')) return false;
        foreach (var c in name)
            if (c < 32 || Array.IndexOf(Forbidden, c) >= 0) return false;
        return true;
    }

    /// The full path of `name` directly inside `folder`, or null when `name` would leave it.
    public static string? Child(string folder, string? name)
    {
        if (!IsPlain(name)) return null;
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var full = Path.GetFullPath(Path.Combine(parent, name!));
        return string.Equals(Path.GetDirectoryName(full), parent, StringComparison.Ordinal) ? full : null;
    }
}
