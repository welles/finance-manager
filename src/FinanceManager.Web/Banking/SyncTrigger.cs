using System.Threading.Channels;

namespace FinanceManager.Web.Banking;

/// <summary>Asks the background sync to run now instead of at its next scheduled time.</summary>
public interface ISyncTrigger
{
    void Request();
}

public sealed class SyncTrigger : ISyncTrigger
{
    // One pending request is enough: more while it waits change nothing.
    private readonly Channel<bool> _requests = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Request() => _requests.Writer.TryWrite(true);

    /// <summary>Completes when a sync was requested.</summary>
    public ValueTask<bool> WaitAsync(CancellationToken ct) => _requests.Reader.ReadAsync(ct);
}
