using System.Collections.Concurrent;

namespace DtwBookPublisher.Core.Services;

public sealed record ExtensionTabSummary(int Id, string Title, string Url, bool Active);

public sealed record ExtensionJobRequest(
    long Id,
    string Action,
    string Prompt,
    string Mode);

public sealed record ExtensionJobResult(
    bool Ok,
    bool Prefilled,
    string Reply,
    string DataUrl,
    int TabsWarmed,
    string Error);

/// <summary>
/// Manages the live heartbeat and job queue for the bundled DTW Browser Bridge Chrome extension,
/// allowing DTW Book Publisher to drive the user's ALREADY-LOGGED-IN Chrome window directly
/// without spawning a separate unauthenticated Chrome instance.
/// </summary>
public sealed class BrowserExtensionBridgeService
{
    private readonly object _stateLock = new();
    private readonly ConcurrentQueue<ExtensionJobRequest> _pendingJobs = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<ExtensionJobResult>> _inflight = new();
    private long _nextJobId;
    private DateTimeOffset _lastHeartbeatUtc = DateTimeOffset.MinValue;
    private string _extensionVersion = string.Empty;
    private IReadOnlyList<ExtensionTabSummary> _tabs = Array.Empty<ExtensionTabSummary>();

    public bool IsConnected
    {
        get
        {
            lock (_stateLock)
            {
                return DateTimeOffset.UtcNow - _lastHeartbeatUtc <= TimeSpan.FromSeconds(10);
            }
        }
    }

    public object GetStatusSnapshot(string extensionFolderPath)
    {
        lock (_stateLock)
        {
            var connected = DateTimeOffset.UtcNow - _lastHeartbeatUtc <= TimeSpan.FromSeconds(10);
            return new
            {
                connected,
                extensionVersion = _extensionVersion,
                lastSeenUtc = _lastHeartbeatUtc == DateTimeOffset.MinValue ? null : _lastHeartbeatUtc.ToString("O"),
                extensionFolder = extensionFolderPath,
                tabCount = _tabs.Count,
                tabs = _tabs
            };
        }
    }

    public void RecordHeartbeat(string? version, IReadOnlyList<ExtensionTabSummary>? tabs)
    {
        lock (_stateLock)
        {
            _lastHeartbeatUtc = DateTimeOffset.UtcNow;
            _extensionVersion = version ?? string.Empty;
            _tabs = tabs ?? Array.Empty<ExtensionTabSummary>();
        }
    }

    public ExtensionJobRequest? DequeueNextJob()
    {
        return _pendingJobs.TryDequeue(out var job) ? job : null;
    }

    public bool CompleteJob(long jobId, ExtensionJobResult result)
    {
        if (_inflight.TryRemove(jobId, out var tcs))
        {
            tcs.TrySetResult(result);
            return true;
        }
        return false;
    }

    public async Task<ExtensionJobResult> ExecuteJobAsync(
        string action,
        string prompt = "",
        string mode = "",
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            return new ExtensionJobResult(false, false, string.Empty, string.Empty, 0, "DTW Browser Bridge extension is not connected in Chrome.");
        }

        var jobId = Interlocked.Increment(ref _nextJobId);
        var tcs = new TaskCompletionSource<ExtensionJobResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inflight[jobId] = tcs;
        _pendingJobs.Enqueue(new ExtensionJobRequest(jobId, action, prompt, mode));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(95));

        try
        {
            return await tcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _inflight.TryRemove(jobId, out _);
            return new ExtensionJobResult(false, false, string.Empty, string.Empty, 0, "Timed out waiting for Chrome extension to complete the job.");
        }
    }
}
