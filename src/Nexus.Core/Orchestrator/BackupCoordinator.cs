namespace Nexus.Core.Orchestrator;

// Without a plan nothing starts, so when one coordinator fails or takes too long the next one is asked.
// The one that answered stays for the rest of the run.
public sealed class BackupCoordinator(IReadOnlyList<(string Name, ICoordinator Coordinator)> all, Action<string> moved, TimeSpan? limit = null) : ICoordinator
{
    private readonly TimeSpan _limit = limit ?? TimeSpan.FromMinutes(10);
    private int _current;

    public Task<IReadOnlyList<SubTask>> DecomposeAsync(string instruction, CancellationToken ct) =>
        AskAsync((c, t) => c.DecomposeAsync(instruction, t), ct);

    public Task<ContractGenerationResult?> GenerateContractAsync(SubTask subTask, CancellationToken ct) =>
        AskAsync((c, t) => c.GenerateContractAsync(subTask, t), ct);

    private async Task<T> AskAsync<T>(Func<ICoordinator, CancellationToken, Task<T>> ask, CancellationToken ct)
    {
        while (true)
        {
            var at = _current;
            var (name, coordinator) = all[at];
            using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
            time.CancelAfter(_limit);
            try { return await ask(coordinator, time.Token); }
            catch (Exception ex) when (!ct.IsCancellationRequested && at + 1 < all.Count)
            {
                // Contracts are asked for side by side: only the first to fail moves on.
                if (Interlocked.CompareExchange(ref _current, at + 1, at) == at) moved($"{name} {(ex is OperationCanceledException ? "did not respond" : "could not plan this")}, so {all[at + 1].Name} plans it now.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"{name} did not answer within {_limit.TotalMinutes:0} minutes.");
            }
        }
    }
}
