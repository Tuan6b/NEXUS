using System.Diagnostics;

namespace Nexus.Core.Git;

// FR-12: reject a task if the agent touched files outside its owns_files glob.
// The baseline is the worktree HEAD right after contract files (interface + test) were
// committed — NexusOrchestrator commits those before spawning the agent, so they never
// show up as "agent-touched" here.
public static class WorktreeScopeGuard
{
    // Commits whatever is currently sitting in the worktree (the just-written contract
    // files) and returns the resulting commit hash to use as the scope-check baseline.
    public static async Task<string> CommitBaselineAsync(string worktreePath, string message, CancellationToken ct)
    {
        await GitAsync(worktreePath, ["add", "-A"], ct);
        await GitWithIdentityAsync(worktreePath, ["commit", "-m", message, "--allow-empty"], ct);
        return (await GitAsync(worktreePath, ["rev-parse", "HEAD"], ct)).Trim();
    }

    // FR-15: bring a finished dependency's commit into this worktree. Owned files are disjoint,
    // so a conflict means the decomposition overlapped — abort and surface it.
    public static async Task<string> MergeAsync(string worktreePath, string commit, string message, CancellationToken ct)
    {
        try
        {
            await GitWithIdentityAsync(worktreePath, ["merge", "--no-ff", "--no-edit", "-m", message, commit], ct);
        }
        catch (InvalidOperationException)
        {
            try { await GitAsync(worktreePath, ["merge", "--abort"], CancellationToken.None); } catch { /* nothing to abort */ }
            throw;
        }
        return (await GitAsync(worktreePath, ["rev-parse", "HEAD"], ct)).Trim();
    }

    // Returns the files the agent touched (committed or still pending) that fall outside ownsFiles.
    public static async Task<IReadOnlyList<string>> GetOutOfScopeFilesAsync(
        string worktreePath, string baselineHash, IReadOnlyList<string> ownsFiles, CancellationToken ct)
    {
        var changed = await GetAgentFilesAsync(worktreePath, baselineHash, ct);
        return changed
            .Where(f => !ownsFiles.Any(pattern => GlobMatch.Matches(pattern, f)))
            .ToList();
    }

    // Every file that differs from the baseline: committed since, staged, modified or untracked.
    // Files excluded via the shadow repo's info/exclude (build output, adapter config) don't count.
    public static async Task<IReadOnlyList<string>> GetChangedFilesAsync(
        string worktreePath, string baselineHash, CancellationToken ct)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);

        var committed = await GitAsync(worktreePath, ["diff", "--no-renames", "--name-only", baselineHash, "HEAD"], ct);
        foreach (var line in committed.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            changed.Add(line.Trim());

        // --untracked-files=all: without it, git collapses a wholly-new directory into one
        // line (e.g. "?? src/main/") instead of listing each file inside it.
        var uncommitted = await GitAsync(worktreePath, ["status", "--porcelain", "--no-renames", "--untracked-files=all"], ct);
        foreach (var line in uncommitted.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // "XY path". A rename is a deleted and a new file here: under its new name alone nobody
            // would see that the old one is gone.
            var path = line.Length > 3 ? line[3..] : line;
            changed.Add(path.Trim().Trim('"'));
        }

        changed.Remove("");
        return changed.ToList();
    }

    // The changed files and those .gitignore files that git doesn't list because one of them says so:
    // with such a file an agent could hide what it wrote.
    public static async Task<IReadOnlyList<string>> GetAgentFilesAsync(string worktreePath, string baselineHash, CancellationToken ct) =>
        (await GetChangedFilesAsync(worktreePath, baselineHash, ct)).Union(await SelfHiddenAsync(worktreePath, ct)).ToList();

    // After NEXUS ran commands: removes everything that is new since agentFiles were listed. Test tools
    // hide their folders the same way (.pytest_cache, venv), so those must not stay and look like the agent's.
    public static async Task CleanUpAsync(string worktreePath, string baselineHash, IReadOnlyList<string> agentFiles, CancellationToken ct)
    {
        for (var round = 0; round < 5; round++) // a removed .gitignore can bring more to light
        {
            foreach (var file in (await SelfHiddenAsync(worktreePath, ct)).Except(agentFiles))
            {
                var folder = file.Contains('/') ? file[..(file.LastIndexOf('/') + 1)] : "";
                var whole = folder.Length > 0 && !agentFiles.Any(f => f.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                    && (await GitAsync(worktreePath, ["ls-files", "--", $":(literal){folder}"], ct)).Trim().Length == 0;
                try
                {
                    if (whole) Directory.Delete(Path.Combine(worktreePath, folder), true);
                    else File.Delete(Path.Combine(worktreePath, file));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // still in use: the next check reports it
            }
            var left = (await GetChangedFilesAsync(worktreePath, baselineHash, ct)).Except(agentFiles).ToList();
            if (left.Count == 0) return;
            await RestoreAsync(worktreePath, baselineHash, left, ct);
        }
    }

    // .gitignore files that are hidden by a hidden one, mostly themselves. Those in node_modules and the
    // like are hidden by a rule everybody can see.
    private static async Task<IReadOnlyList<string>> SelfHiddenAsync(string worktreePath, CancellationToken ct)
    {
        var hidden = (await GitAsync(worktreePath, ["-c", "core.quotePath=false", "ls-files", "--others", "--ignored", "--exclude-standard", "--", ":(glob,icase)**/.gitignore"], ct))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<string>();
        foreach (var some in hidden.Chunk(100)) // Windows limits the arguments
            foreach (var line in (await GitAsync(worktreePath, ["-c", "core.quotePath=false", "check-ignore", "-v", "--", .. some], ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                // "<file with the rule>:<line>:<rule>\t<path>"
                if (line.LastIndexOf('\t') is > 0 and var tab && System.Text.RegularExpressions.Regex.Match(line[..tab], @"^(.+?):\d+:") is { Success: true } rule && hidden.Contains(rule.Groups[1].Value))
                    found.Add(line[(tab + 1)..].Trim());
        return found;
    }

    // Puts files back to how they were at the baseline; the ones that did not exist then are deleted.
    public static async Task RestoreAsync(string worktreePath, string baselineHash, IReadOnlyList<string> files, CancellationToken ct)
    {
        foreach (var f in files)
        {
            try { await GitAsync(worktreePath, ["checkout", baselineHash, "--", f], ct); }
            catch (InvalidOperationException) { File.Delete(Path.Combine(worktreePath, f)); }
        }
    }

    // Unified diff of everything the agent produced since the baseline, untracked files
    // included (UC-07 review, §13 resume_hint work_done). Stages the worktree to see new
    // files — harmless, the index of a shadow worktree is NEXUS-private.
    public static async Task<string> GetDiffAsync(
        string worktreePath, string baselineHash, IReadOnlyList<string>? paths, CancellationToken ct)
    {
        await GitAsync(worktreePath, ["add", "-A"], ct);
        string[] args = ["diff", "--cached", baselineHash];
        if (paths is { Count: > 0 }) args = [.. args, "--", .. paths];
        return await GitAsync(worktreePath, args, ct);
    }

    private static Task<string> GitAsync(string workDir, string[] args, CancellationToken ct) =>
        RunGitAsync(workDir, args, withIdentity: false, ct);

    private static Task<string> GitWithIdentityAsync(string workDir, string[] args, CancellationToken ct) =>
        RunGitAsync(workDir, args, withIdentity: true, ct);

    private static async Task<string> RunGitAsync(string workDir, string[] args, bool withIdentity, CancellationToken ct)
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

        if (withIdentity)
        {
            psi.Environment["GIT_AUTHOR_NAME"] = "nexus";
            psi.Environment["GIT_AUTHOR_EMAIL"] = "nexus@local";
            psi.Environment["GIT_COMMITTER_NAME"] = "nexus";
            psi.Environment["GIT_COMMITTER_EMAIL"] = "nexus@local";
        }

        foreach (var a in (string[])["-c", "core.quotepath=off", .. args]) psi.ArgumentList.Add(a);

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
