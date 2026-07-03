namespace Nexus.Core.Git;

// Minimal glob matching shared by WorktreeMerger (merge-time file selection) and the
// FR-12 scope guard (reject files outside owns_files). Not a full glob implementation —
// covers the only pattern shape NEXUS's coordinator emits: a directory-prefix wildcard
// like "src/auth/**".
public static class GlobMatch
{
    public static bool Matches(string pattern, string filePath)
    {
        var normalizedPath = filePath.Replace('\\', '/');

        // Defense in depth: git normally reports normalized paths, but never treat a path
        // with a parent-traversal segment as in-scope regardless of prefix match.
        if (normalizedPath.Split('/').Any(segment => segment == ".."))
            return false;

        if (normalizedPath == pattern) return true;

        var dir = pattern.TrimEnd('*').TrimEnd('/');
        if (dir.Length == 0) return true; // pattern was "**" / "/**" — matches everything

        // Require a directory boundary after the trimmed prefix and compare case-sensitively
        // (ordinal), matching POSIX/git path semantics — a plain StartsWith would let
        // "src/auth/**" wrongly match "src/authentication/Evil.java" or "src/auth-backup/X.java".
        var prefix = dir + "/";
        return normalizedPath.StartsWith(prefix, StringComparison.Ordinal);
    }
}
