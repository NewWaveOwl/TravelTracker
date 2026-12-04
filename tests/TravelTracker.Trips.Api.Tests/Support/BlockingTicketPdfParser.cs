using TravelTracker.Trips.Api.Contracts;
using TravelTracker.Trips.Api.TicketImports;

namespace TravelTracker.Trips.Api.Tests.Support;

/** Holds two requests at the parser boundary to prove admission limits without timing-dependent sleeps. */
internal sealed class BlockingTicketPdfParser : ITicketPdfParser, IDisposable
{
    private readonly TaskCompletionSource firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource bothEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int count;

    public BlockingTicketPdfParser()
    {
        // Two-core CI runners start with two minimum worker threads; holding two synchronously would stall admission.
        ThreadPool.GetMinThreads(out var workers, out var completionPorts);
        if (workers < 8)
            ThreadPool.SetMinThreads(8, completionPorts);
    }

    internal Task FirstEntered => firstEntered.Task;
    internal Task BothEntered => bothEntered.Task;

    /**
     * Signals admission, then waits until the test releases both bounded requests.
     * @param content Ignored synthetic PDF bytes.
     * @param cancellationToken Cancels the wait if the test fails to release it.
     * @return A synthetic proposed field.
     */
    public IReadOnlyList<TicketImportFieldResponse> Parse(byte[] content, CancellationToken cancellationToken)
    {
        var calls = Interlocked.Increment(ref count);
        if (calls == 1) firstEntered.TrySetResult();
        if (calls == 2) bothEntered.TrySetResult();
        released.Task.Wait(cancellationToken);
        return [new("operator", "Synthetic operator", "extracted")];
    }

    /** Releases the held parser calls, including on an assertion failure. */
    public void Dispose() => released.TrySetResult();
}
