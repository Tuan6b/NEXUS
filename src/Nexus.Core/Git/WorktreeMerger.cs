using System.Diagnostics;

namespace Nexus.Core.Git;

// UC-08 choice when the dev edited a file the agent is about to merge.
public enum MergeResolution
{
    Guard,      // default: stop and throw DevEditConflictException so the dev can choose
    KeepMine,   // [Giữ bản bạn] merge everything except the conflicting files
    TakeAgent,  // [Lấy bản agent] overwrite the dev's version with the agent's
}

// DevEditedOtherFiles: UC-08 Alt 2a — dev changed unrelated files; merged, but warn lightly.
public sealed record MergeOutcome(
    IReadOnlyList<string> CopiedFiles, IReadOnlyList<string> SkippedConflicts, bool DevEditedOtherFiles);

// FR-28: Copy agent-produced files from a shadow worktree into the real project repo.
// FR-29: Detect developer edits that occurred while the agent was running (base_hash guard).
//
// Merge strategy: copy only the files the agent owns (ownsFiles) plus the coordinator's
// contract files (interface + test), one git commit. NOT a git-merge — avoids
// three-way-merge conflicts on disjoint file sets.
public static class WorktreeMerger
{
    public static async Task<MergeOutcome> MergeAsync(
        string projectRoot,
        string worktreePath,
        IReadOnlyList<string> ownsFiles,
        string? baseCommitHash,
        string commitMessage,
        CancellationToken ct,
        IReadOnlyList<string>? contractFiles = null,
        MergeResolution resolution = MergeResolution.Guard)
    {
        var patterns = ownsFiles.Concat(contractFiles ?? []).ToList();

        // FR-29 dev-edit guard. Counts committed AND uncommitted dev edits — comparing HEAD
        // hashes alone would let File.Copy silently overwrite unsaved-to-git work.
        IReadOnlyList<string> conflicts = [];
        var devEditedOther = false;
        if (baseCommitHash is not null)
        {
            var devChanged = await GetDevChangedFilesAsync(projectRoot, baseCommitHash, ct);
            conflicts = devChanged.Where(f => patterns.Any(p => GlobMatch.Matches(p, f))).ToList();
            devEditedOther = devChanged.Count > conflicts.Count;

            if (conflicts.Count > 0 && resolution == MergeResolution.Guard)
            {
                var currentHash = await GetHeadHashAsync(projectRoot, ct) ?? baseCommitHash;
                throw new DevEditConflictException(currentHash, baseCommitHash, conflicts);
            }
        }

        var copiedFiles = new List<string>();
        var skipped = new List<string>();
        var candidates = new SortedSet<string>(StringComparer.Ordinal);
        // Only what git sees in the worktree, as in the review. A pattern such as "**" also matches
        // the worktree's own .git file and node_modules.
        var seen = (await GitAsync(worktreePath, ["ls-files", "--cached", "--others", "--exclude-standard"], ct))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        foreach (var pattern in patterns)
            foreach (var f in GlobFiles(worktreePath, pattern))
                if (seen.Contains(f)) candidates.Add(f);

        foreach (var relPath in candidates)
        {
            if (resolution == MergeResolution.KeepMine && conflicts.Contains(relPath))
            {
                skipped.Add(relPath);
                continue;
            }

            var src = Path.Combine(worktreePath, relPath);
            var dst = Path.Combine(projectRoot, relPath);

            // Path-traversal guard: destination must stay inside projectRoot.
            var dstFull = Path.GetFullPath(dst);
            var rootFull = Path.GetFullPath(projectRoot) + Path.DirectorySeparatorChar;
            if (!dstFull.StartsWith(rootFull, StringComparison.Ordinal))
                throw new InvalidOperationException($"Agent file path escapes project root: {relPath}");

            Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
            File.Copy(src, dstFull, overwrite: true);
            copiedFiles.Add(relPath);
        }

        if (copiedFiles.Count > 0)
        {
            foreach (var f in copiedFiles)
                await GitAsync(projectRoot, ["add", f], ct);
            await GitAsync(projectRoot, ["commit", "-m", commitMessage, "--allow-empty"], ct);
        }

        return new MergeOutcome(copiedFiles, skipped, devEditedOther);
    }

    // UC-08 [Xem diff cả 2] — the dev's side: base → current working tree for the given files.
    public static async Task<string> GetDevDiffAsync(
        string projectRoot, string baseCommitHash, IReadOnlyList<string> files, CancellationToken ct)
    {
        var diff = await GitAsync(projectRoot, ["diff", baseCommitHash, "--", .. files], ct);
        // Untracked new files don't appear in git diff — list them so the dev sees them.
        var untracked = await GitAsync(projectRoot, ["ls-files", "--others", "--exclude-standard", "--", .. files], ct);
        return untracked.Trim().Length == 0 ? diff : $"{diff}\n# new (untracked) files:\n{untracked}";
    }

    private static async Task<string?> GetHeadHashAsync(string repoRoot, CancellationToken ct)
    {
        try { return (await GitAsync(repoRoot, ["rev-parse", "HEAD"], ct)).Trim(); }
        catch (InvalidOperationException) { return null; }
    }

    // Files changed since baseHash: committed, staged, modified in the working tree, or new.
    private static async Task<IReadOnlyList<string>> GetDevChangedFilesAsync(
        string repoRoot, string baseHash, CancellationToken ct)
    {
        try
        {
            var tracked = await GitAsync(repoRoot, ["diff", "--no-renames", "--name-only", baseHash], ct);
            var untracked = await GitAsync(repoRoot, ["ls-files", "--others", "--exclude-standard"], ct);
            // NEXUS's own earlier merges (another module of the same run) and its .nexus/ state
            // dir are not dev edits — counting them would raise the notice on every approve.
            var nexusMerged = (await GitAsync(repoRoot,
                    ["log", "--format=", "--name-only", "--grep=^nexus: merge", $"{baseHash}..HEAD"], ct))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.Ordinal);
            return (tracked + "\n" + untracked)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(f => !f.StartsWith(".nexus/", StringComparison.Ordinal) && !nexusMerged.Contains(f))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch (InvalidOperationException) { return []; }
    }

    // Expand a pattern to the worktree files it covers: an exact file path, or a directory
    // prefix glob ("src/auth/**") searched recursively and re-checked with GlobMatch.
    private static IEnumerable<string> GlobFiles(string root, string pattern)
    {
        if (File.Exists(Path.Combine(root, pattern)))
            return GlobMatch.Matches(pattern, pattern) ? [pattern.Replace('\\', '/')] : [];

        var sep = Path.DirectorySeparatorChar;
        var prefix = pattern.Replace('/', sep).Split(['*', '?'])[0].TrimEnd(sep);
        var searchDir = prefix.Length > 0 ? Path.Combine(root, prefix) : root;
        if (!Directory.Exists(searchDir))
            return [];

        return Directory.GetFiles(searchDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace(sep, '/'))
            .Where(f => GlobMatch.Matches(pattern, f));
    }

    private static async Task<string> GitAsync(string workDir, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, // file names
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in (string[])["-c", "core.quotepath=off", .. args]) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start git process");

        using var kill = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(" ", args)} failed: {stderr.Trim()}");

        return stdout;
    }
}
