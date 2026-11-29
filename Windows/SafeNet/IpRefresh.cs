namespace SafeNet;

/// <summary>Serializes checks on the UI thread and discards replies from invalidated routes.</summary>
internal sealed class IpRefresh
{
    private CancellationTokenSource? current;

    internal bool IsRunning => current is not null;

    internal void Cancel()
    {
        var request = current;
        current = null;
        request?.Cancel();
    }

    internal async Task RunAsync(Func<CancellationToken, Task<NetworkReport>> check, Action<NetworkReport> publish)
    {
        if (IsRunning)
            return;

        using var request = new CancellationTokenSource();
        current = request;
        try
        {
            var report = await check(request.Token);
            if (!request.IsCancellationRequested)
                publish(report);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // The window was hidden or the network changed.
        }
        finally
        {
            if (ReferenceEquals(current, request))
                current = null;
        }
    }
}
