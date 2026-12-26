using System.Text;

namespace Nexus.Core.Workspace;

public sealed record ChangedFile(string Path, int Added, int Deleted);
public sealed record DiffLine(char Kind, int? Number, string Text); // ' ' '+' '-' '@'

// Git for a session's own folder. The per-subtask worktrees of a run are ShadowRepo's.
public static class SessionGit
{
    private static async Task<string> GitAsync(string dir, CancellationToken ct, params string[] args)
    {
        var (exit, o, e) = await Shell.RunAsync("git", ["-c", "core.quotepath=off", .. args], dir, ct);
        return exit == 0 ? o : throw new InvalidOperationException($"git {args[0]} failed: {(e.Length > 0 ? e : o).Trim()}");
    }

    public static async Task<bool> HasCommitsAsync(string dir, CancellationToken ct = default)
    {
        try { await GitAsync(dir, ct, "rev-parse", "--verify", "HEAD"); return true; }
        catch (InvalidOperationException) { return false; }
    }

    // Agents get a copy of the whole repository, so a run has to start at its top. "" = it does.
    public static async Task<string> PrefixAsync(string dir, CancellationToken ct = default) =>
        (await GitAsync(dir, ct, "rev-parse", "--show-prefix")).Trim();

    // Projects inside this folder that have a git of their own, for example because an agent made one.
    // ponytail: looks two folders deep; a repository further down would be committed as an empty folder.
    public static IReadOnlyList<string> InnerRepositories(string dir)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var all = Directory.EnumerateFileSystemEntries(dir, ".git", options).Select(g => Path.GetDirectoryName(g)!)
            .Where(d => d != dir && !Path.GetRelativePath(dir, d).Split('\\', '/').Any(p => p is ".nexus" or "node_modules")).Order(StringComparer.Ordinal).ToList();
        return all.Where(d => !all.Any(o => d.StartsWith(o + Path.DirectorySeparatorChar, StringComparison.Ordinal))).ToList();
    }

    // Makes the folder a repository, if it is none, with everything in it as the first commit. Keys stay out.
    public static async Task SetUpAsync(string dir, CancellationToken ct = default)
    {
        dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if (Path.GetPathRoot(dir) == dir || dir.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This folder holds much more than one project. Open the project's own folder instead.");
        if (!Path.Exists(Path.Combine(dir, ".git"))) await GitAsync(dir, ct, "init", "--quiet");
        var exclude = Path.Combine(dir, ".git", "info", "exclude");
        if (Directory.Exists(Path.Combine(dir, ".git")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
            await File.AppendAllTextAsync(exclude, "\n# Added by NEXUS\n.nexus/\nnode_modules/\n__pycache__/\n.venv/\n.env\n.env.*\n!.env.example\n*.pem\n*.key\n*.pfx\nid_rsa*\nid_ed25519*\n", ct);
        }
        var (known, _, _) = await Shell.RunAsync("git", ["config", "user.email"], dir, ct);
        if (known != 0)
        {
            await GitAsync(dir, ct, "config", "user.name", "nexus");
            await GitAsync(dir, ct, "config", "user.email", "nexus@local");
        }
        await GitAsync(dir, ct, "add", "-A");
        await GitAsync(dir, ct, "commit", "--quiet", "--allow-empty", "-m", "Before NEXUS");
    }

    // Current branch first.
    public static async Task<IReadOnlyList<string>> BranchesAsync(string dir, CancellationToken ct = default)
    {
        try
        {
            var current = (await GitAsync(dir, ct, "branch", "--show-current")).Trim();
            var all = (await GitAsync(dir, ct, "for-each-ref", "--sort=-committerdate", "--format=%(refname:short)", "refs/heads"))
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return all.OrderByDescending(b => b == current).ToList();
        }
        catch (InvalidOperationException) { return []; }
    }

    // "Add link expiry!" -> "nexus/add-link-expiry". Never empty, never a leading dash.
    public static string BranchName(string title)
    {
        var sb = new StringBuilder();
        foreach (var c in title.Normalize(NormalizationForm.FormD).ToLowerInvariant().Replace('đ', 'd'))
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 32) break;
        }
        var slug = sb.ToString().Trim('-');
        return "nexus/" + (slug.Length == 0 ? "session" : slug);
    }

    private static readonly SemaphoreSlim s_naming = new(1, 1); // two at once must not pick the same free name

    // Returns the branch and folder actually used (a number is added when the name is taken).
    public static async Task<(string Branch, string Dir)> CreateWorktreeAsync(
        string project, string root, string title, string baseRef, CancellationToken ct = default)
    {
        await s_naming.WaitAsync(ct);
        try
        {
            var taken = (await BranchesAsync(project, ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var name = BranchName(title);
            string branch = name, dir = "";
            for (var i = 1; ; i++)
            {
                branch = i == 1 ? name : $"{name}-{i}";
                dir = Path.Combine(root, Path.GetFileName(Path.TrimEndingDirectorySeparator(project)), branch["nexus/".Length..]);
                if (!taken.Contains(branch) && !Directory.Exists(dir)) break;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
            await GitAsync(project, ct, "worktree", "add", "-b", branch, dir, baseRef);
            return (branch, dir);
        }
        finally { s_naming.Release(); }
    }

    // Refuses when there is uncommitted work, unless force. The branch is always kept.
    public static Task RemoveWorktreeAsync(string project, string dir, bool force, CancellationToken ct = default) =>
        force ? GitAsync(project, ct, "worktree", "remove", "--force", dir) : GitAsync(project, ct, "worktree", "remove", dir);

    // Git-ignored files a fresh worktree lacks (.env, local config). Never overwrites, never
    // leaves the two folders.
    public static IReadOnlyList<string> CopyFiles(string project, string dir, IEnumerable<string> patterns)
    {
        var copied = new List<string>();
        foreach (var pattern in patterns.Select(p => p.Trim().Replace('\\', '/')).Where(p => p.Length > 0))
        {
            if (Path.IsPathRooted(pattern) || pattern.Split('/').Contains("..")) continue;
            IEnumerable<string> files = [];
            if (pattern.IndexOfAny(['*', '?']) < 0) files = File.Exists(Path.Combine(project, pattern)) ? [pattern] : [];
            else
            {
                var start = Path.Combine(project, pattern[..pattern.IndexOfAny(['*', '?'])].TrimEnd('/'));
                if (!Directory.Exists(start)) start = Path.GetDirectoryName(start)!;
                if (Directory.Exists(start))
                    files = Directory.EnumerateFiles(start, "*", SearchOption.AllDirectories)
                        .Select(f => Path.GetRelativePath(project, f).Replace('\\', '/'))
                        .Where(f => !f.StartsWith(".git/", StringComparison.Ordinal) && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, f));
            }
            foreach (var f in files)
            {
                var target = Path.Combine(dir, f);
                if (File.Exists(target)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(Path.Combine(project, f), target);
                copied.Add(f);
            }
        }
        return copied;
    }

    // Where the session started from: the fork point for a worktree, HEAD for the project folder.
    private static async Task<string> BaseAsync(string dir, string? baseRef, CancellationToken ct)
    {
        if (baseRef is null) return "HEAD";
        try { return (await GitAsync(dir, ct, "merge-base", baseRef, "HEAD")).Trim(); }
        catch (InvalidOperationException) { return "HEAD"; }
    }

    private static async Task<HashSet<string>> UntrackedAsync(string dir, CancellationToken ct) =>
        (await GitAsync(dir, ct, "ls-files", "--others", "--exclude-standard"))
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(f => !f.StartsWith(".nexus/", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);

    public static async Task<IReadOnlyList<ChangedFile>> ChangesAsync(string dir, string? baseRef, CancellationToken ct = default)
    {
        var from = await BaseAsync(dir, baseRef, ct);
        var files = new List<ChangedFile>();
        foreach (var line in (await GitAsync(dir, ct, "diff", "--numstat", "--no-renames", from)).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var p = line.TrimEnd('\r').Split('\t', 3);
            if (p.Length == 3) files.Add(new(p[2], int.TryParse(p[0], out var a) ? a : 0, int.TryParse(p[1], out var d) ? d : 0));
        }
        foreach (var f in await UntrackedAsync(dir, ct))
            files.Add(new(f, IsText(Path.Combine(dir, f)) ? File.ReadLines(Path.Combine(dir, f)).Count() : 0, 0));
        return files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
    }

    public static async Task<IReadOnlyList<DiffLine>> DiffAsync(string dir, string? baseRef, string file, CancellationToken ct = default)
    {
        if ((await UntrackedAsync(dir, ct)).Contains(file))
        {
            var path = Path.Combine(dir, file);
            return IsText(path) ? File.ReadLines(path).Take(5000).Select((t, i) => new DiffLine('+', i + 1, t)).ToList()
                                : [new('@', null, "Binary file")];
        }
        return ParseDiff(await GitAsync(dir, ct, "diff", "--no-renames", await BaseAsync(dir, baseRef, ct), "--", file));
    }

    private static bool IsText(string path)
    {
        var buffer = new byte[4096];
        using var s = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return s.Length < 2_000_000 && !buffer.AsSpan(0, s.Read(buffer)).Contains((byte)0);
    }

    public static IReadOnlyList<DiffLine> ParseDiff(string diff)
    {
        var lines = new List<DiffLine>();
        int oldNo = 0, newNo = 0;
        var inHunk = false;
        foreach (var raw in diff.Split('\n'))
        {
            var l = raw.TrimEnd('\r');
            if (l.StartsWith("diff --git", StringComparison.Ordinal)) { inHunk = false; continue; }
            if (l.StartsWith("Binary files", StringComparison.Ordinal)) { lines.Add(new('@', null, "Binary file")); continue; }
            if (l.StartsWith("@@", StringComparison.Ordinal))
            {
                var p = l.Split(' ');
                oldNo = int.Parse(p[1].TrimStart('-').Split(',')[0]);
                newNo = int.Parse(p[2].TrimStart('+').Split(',')[0]);
                inHunk = true;
                if (lines.Count > 0) lines.Add(new('@', null, "⋯"));
                continue;
            }
            if (!inHunk || l.Length == 0) continue;
            switch (l[0])
            {
                case '+': lines.Add(new('+', newNo++, l[1..])); break;
                case '-': lines.Add(new('-', oldNo++, l[1..])); break;
                case ' ': lines.Add(new(' ', newNo++, l[1..])); oldNo++; break;
            }
        }
        return lines;
    }

    // Returns false when there was nothing to commit. .nexus/ holds a run's worktrees, never commit it.
    public static async Task<bool> CommitAllAsync(string dir, string message, CancellationToken ct = default)
    {
        await GitAsync(dir, ct, "add", "-A", "--", ".", ":(exclude).nexus");
        if ((await GitAsync(dir, ct, "diff", "--cached", "--name-only")).Trim().Length == 0) return false;
        await GitAsync(dir, ct, "commit", "-m", message);
        return true;
    }

    // Pushes the session's branch and opens a pull request with gh. Returns gh's output (the URL).
    public static async Task<string> CreatePullRequestAsync(string dir, string branch, string title, CancellationToken ct = default)
    {
        await GitAsync(dir, ct, "push", "-u", "origin", branch);
        var (exit, o, e) = await Shell.RunAsync("gh", ["pr", "create", "--title", title, "--body", "", "--head", branch], dir, ct);
        return exit == 0 ? o.Trim() : throw new InvalidOperationException($"gh pr create failed: {e.Trim()}");
    }
}
