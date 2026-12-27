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

        // -z: names come as they are, not quoted, whatever characters they have.
        foreach (var file in (await GitAsync(worktreePath, ["diff", "--no-renames", "--name-only", "-z", baselineHash, "HEAD"], ct)).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            changed.Add(file);

        // --untracked-files=all: without it, git collapses a wholly-new directory into one
        // line (e.g. "?? src/main/") instead of listing each file inside it.
        // A rename is a deleted and a new file here: under its new name alone nobody would see that the old one is gone.
        foreach (var entry in (await GitAsync(worktreePath, ["status", "--porcelain", "-z", "--no-renames", "--untracked-files=all"], ct)).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            changed.Add(entry[3..]); // "XY path"

        return changed.ToList();
    }

    // The changed files and those .gitignore files that git doesn't list because one of them says so:
    // with such a file an agent could hide what it wrote.
    public static async Task<IReadOnlyList<string>> GetAgentFilesAsync(string worktreePath, string baselineHash, CancellationToken ct) =>
        (await GetChangedFilesAsync(worktreePath, baselineHash, ct)).Union(await SelfHiddenAsync(worktreePath, ct)).ToList();

    // After NEXUS ran commands: removes everything that is new since agentFiles were listed, and returns
    // what could not be removed. Test tools hide their folders the same way (.pytest_cache, venv), so
    // those must not stay and look like the agent's.
    public static async Task<IReadOnlyList<string>> CleanUpAsync(string worktreePath, string baselineHash, IReadOnlyList<string> agentFiles, CancellationToken ct)
    {
        for (var round = 0; ; round++) // a removed .gitignore can bring more to light
        {
            var left = (await GetAgentFilesAsync(worktreePath, baselineHash, ct)).Except(agentFiles).ToList();
            if (left.Count == 0 || round == 5) return left;
            foreach (var file in await SelfHiddenAsync(worktreePath, ct))
            {
                var folder = file[..(file.LastIndexOf('/') + 1)];
                // All of it at once, unless something in it is the agent's or the project's
                if (folder.Length > 0 && !agentFiles.Any(f => f.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                    && (await GitAsync(worktreePath, ["ls-files", "--", $":(literal){folder}"], ct)).Length == 0)
                {
                    Remove(worktreePath, folder.TrimEnd('/'));
                    left.RemoveAll(f => f.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
                }
            }
            await RestoreAsync(worktreePath, baselineHash, left, ct);
        }
    }

    // .gitignore files that git ignores, although no rule hides the folder they are in: those hide something
    // themselves. In an ignored folder, such as node_modules, they do nothing, and git names only the folder.
    private static async Task<IReadOnlyList<string>> SelfHiddenAsync(string worktreePath, CancellationToken ct) =>
        (await GitAsync(worktreePath, ["status", "--porcelain", "-z", "--untracked-files=all", "--ignored=matching"], ct)).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(e => e.StartsWith("!! ", StringComparison.Ordinal) && Path.GetFileName(e[3..]).Equals(".gitignore", StringComparison.OrdinalIgnoreCase))
            .Select(e => e[3..]).ToList();

    // Puts files back to how they were at the baseline; the ones that did not exist then are deleted.
    public static async Task RestoreAsync(string worktreePath, string baselineHash, IReadOnlyList<string> files, CancellationToken ct)
    {
        foreach (var f in files)
        {
            try { await GitAsync(worktreePath, ["checkout", baselineHash, "--", $":(literal){f}"], ct); }
            catch (InvalidOperationException) { Remove(worktreePath, f); }
        }
    }

    // A file or folder of the worktree. A link on the way is removed itself, and what it leads to stays.
    // What can't be removed stays too: the callers look again.
    private static void Remove(string worktreePath, string name)
    {
        var path = worktreePath;
        foreach (var part in name.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            path = Path.Combine(path, part);
            if (new FileInfo(path).LinkTarget is not null) break;
        }
        try
        {
            if (!Directory.Exists(path)) File.Delete(path);
            else if (new FileInfo(path).LinkTarget is not null) Directory.Delete(path);
            else
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    File.SetAttributes(file, FileAttributes.Normal); // read-only ones can't be deleted on Windows
                Directory.Delete(path, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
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
