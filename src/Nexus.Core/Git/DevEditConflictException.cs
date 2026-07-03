namespace Nexus.Core.Git;

// Thrown by WorktreeMerger when the project has uncommitted changes since the run started.
// The caller (UC-07 review UI) presents three choices:
//   1. Keep dev's version  2. Take agent's version  3. View both diffs
public sealed class DevEditConflictException : Exception
{
    public string CurrentHash { get; }
    public string BaseHash { get; }
    public IReadOnlyList<string> ConflictingFiles { get; }

    public DevEditConflictException(string currentHash, string baseHash, IReadOnlyList<string> conflictingFiles)
        : base($"Project changed since run started (base: {baseHash[..8]}, now: {currentHash[..8]}). " +
               $"Conflicting files: {string.Join(", ", conflictingFiles)}")
    {
        CurrentHash = currentHash;
        BaseHash = baseHash;
        ConflictingFiles = conflictingFiles;
    }
}
