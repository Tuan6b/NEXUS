using System.Diagnostics;

namespace Nexus.Core.Git;

// FR-28: Copy agent-produced files from a shadow worktree into the real project repo.
// FR-29: Detect developer edits that occurred while the agent was running (base_hash guard).
//
// Merge strategy: copy only the files the agent owns (ownsFiles), one git commit.
// NOT a git-merge — avoids three-way-merge conflicts on disjoint file sets.
public static class WorktreeMerger
{
    public static async Task MergeAsync(
        string projectRoot,
        string worktreePath,
        IReadOnlyList<string> ownsFiles,
        string? baseCommitHash,
        string commitMessage,
        CancellationToken ct)
    {
        // FR-29 dev-edit guard.
        if (baseCommitHash is not null)
        {
            var currentHash = await GetHeadHashAsync(projectRoot, ct);
            if (currentHash is not null && !string.Equals(currentHash, baseCommitHash, StringComparison.OrdinalIgnoreCase))
            {
                var changed = await GetChangedFilesSinceAsync(projectRoot, baseCommitHash, ownsFiles, ct);
                if (changed.Count > 0)
                    throw new DevEditConflictException(currentHash, baseCommitHash, changed);
            }
        }

        // Copy owned files from worktree → project root.
        var copiedFiles = new List<string>();
        foreach (var pattern in ownsFiles)
        {
            var files = await GlobFilesAsync(worktreePath, pattern, ct);
            foreach (var relPath in files)
            {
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
        }

        if (copiedFiles.Count == 0)
            return;

        // Stage + commit in the real project repo.
        foreach (var f in copiedFiles)
            await GitAsync(projectRoot, ["add", f], ct);

        await GitAsync(projectRoot, ["commit", "-m", commitMessage, "--allow-empty"], ct);
    }

    private static async Task<string?> GetHeadHashAsync(string repoRoot, CancellationToken ct)
    {
        try { return (await GitAsync(repoRoot, ["rev-parse", "HEAD"], ct)).Trim(); }
        catch { return null; }
    }

    private static async Task<IReadOnlyList<string>> GetChangedFilesSinceAsync(
        string repoRoot, string baseHash, IReadOnlyList<string> ownsFiles, CancellationToken ct)
    {
        string diff;
        try { diff = await GitAsync(repoRoot, ["diff", "--name-only", baseHash, "HEAD"], ct); }
        catch { return Array.Empty<string>(); }

        var changed = diff.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return changed
            .Where(f => ownsFiles.Any(pattern => GlobMatch.Matches(pattern, f)))
            .ToList();
    }

    private static Task<IReadOnlyList<string>> GlobFilesAsync(
        string root, string pattern, CancellationToken ct)
    {
        // Expand glob by treating the non-wildcard prefix as the search directory.
        // This covers all files the agent wrote, committed or not.
        var sep = Path.DirectorySeparatorChar;
        var normalized = pattern.Replace('/', sep);
        var prefix = normalized.Split(['*', '?'])[0].TrimEnd(sep);
        var searchDir = prefix.Length > 0 ? Path.Combine(root, prefix) : root;

        if (!Directory.Exists(searchDir))
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        var files = Directory.GetFiles(searchDir, "*", SearchOption.AllDirectories);
        var relative = files
            .Select(f => Path.GetRelativePath(root, f).Replace(sep, '/'))
            .ToList();

        return Task.FromResult<IReadOnlyList<string>>(relative);
    }

    private static async Task<string> GitAsync(string workDir, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start git process");

        using var kill = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });

        var stdout = await process.StandardOutput.ReadToEndAsync(ct);
        var stderr = await process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"git {string.Join(" ", args)} failed: {stderr.Trim()}");

        return stdout;
    }
}
