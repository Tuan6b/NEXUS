namespace Nexus.Core.Adapters;

// Every OpenCode process opens one shared database, and two that start at the same moment find it
// locked. So all of them (workers, chats, coordinator) start one after another; once up, they run
// side by side.
internal static class OpenCodeStart
{
    // The first run on a computer installs what plugins need, which can take minutes.
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);
    private static readonly SemaphoreSlim s_one = new(1, 1);

    // Waits for this process's turn. Dispose ends the turn; more than once is fine.
    public static async Task<IDisposable> TurnAsync(string cli, CancellationToken ct)
    {
        var turn = new Turn(cli == "opencode");
        if (cli == "opencode") await s_one.WaitAsync(ct);
        return turn;
    }

    private sealed class Turn(bool holds) : IDisposable
    {
        private int _holds = holds ? 1 : 0;
        public void Dispose() { if (Interlocked.Exchange(ref _holds, 0) == 1) s_one.Release(); }
    }

    // Ends the turn as soon as one of the signs says it is up, or that it never will be.
    public static async Task EndWhenUpAsync(IDisposable turn, CancellationToken ct, params Task[] signs)
    {
        await Task.WhenAny([.. signs, Task.Delay(Limit, ct)]);
        turn.Dispose();
    }
}
