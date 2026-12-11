// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DotNetActorFramework.BackgroundWorkers;

/// <summary>
/// Interface for background work tasks.
/// Background workers execute asynchronously to handle non-blocking work.
/// </summary>
public interface IBackgroundWorker
{
    /// <summary>
    /// Unique identifier for the worker.
    /// </summary>
    string WorkerId { get; }

    /// <summary>
    /// Executes the background work.
    /// </summary>
    Task ExecuteAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Gets the interval at which this worker should execute.
    /// </summary>
    TimeSpan Interval { get; }

    /// <summary>
    /// Called when the worker is starting.
    /// </summary>
    Task OnStartAsync() => Task.CompletedTask;

    /// <summary>
    /// Called when the worker is stopping.
    /// </summary>
    Task OnStopAsync() => Task.CompletedTask;
}

/// <summary>
/// Service that manages and executes background workers.
/// Handles scheduling, error handling, and lifecycle management.
/// </summary>
public class BackgroundWorkerService : IAsyncDisposable, IDisposable
{
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, WorkerTask> _workers = [];
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellationSources = [];
    private readonly ILogger<BackgroundWorkerService> _logger;
    private bool _isRunning = false;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackgroundWorkerService"/> class without logging.
    /// </summary>
    public BackgroundWorkerService()
        : this(null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="BackgroundWorkerService"/> class.
    /// </summary>
    /// <param name="logger">
    /// Receives worker start, stop and execution errors. When <c>null</c>, errors are not logged but are still
    /// counted and exposed through <see cref="WorkerStatus.LastError"/>.
    /// </param>
    public BackgroundWorkerService(ILogger<BackgroundWorkerService>? logger)
    {
        _logger = logger ?? NullLogger<BackgroundWorkerService>.Instance;
    }

    /// <summary>
    /// Registers a background worker.
    /// </summary>
    public void RegisterWorker(IBackgroundWorker worker)
    {
        ArgumentNullException.ThrowIfNull(worker);

        if (string.IsNullOrWhiteSpace(worker.WorkerId))
            throw new ArgumentException("Worker ID cannot be empty.", nameof(worker));

        var workerTask = new WorkerTask(worker);
        _workers.TryAdd(worker.WorkerId, workerTask);
    }

    /// <summary>
    /// Unregisters a worker by ID.
    /// </summary>
    public bool UnregisterWorker(string workerId)
    {
        if (string.IsNullOrWhiteSpace(workerId))
            return false;

        return _workers.TryRemove(workerId, out _);
    }

    /// <summary>
    /// Starts all registered workers.
    /// </summary>
    public async Task StartAsync()
    {
        if (_isRunning)
            return;

        _isRunning = true;

        foreach (var kvp in _workers)
        {
            var worker = kvp.Value.Worker;
            var cts = new CancellationTokenSource();
            _cancellationSources[kvp.Key] = cts;

            try
            {
                await worker.OnStartAsync();
                kvp.Value.Task = ExecuteWorkerLoop(kvp.Key, worker, cts.Token);
            }
            catch (Exception ex)
            {
                // Log error but continue starting other workers
                _logger.LogError(ex, "Failed to start background worker {WorkerId}.", kvp.Key);
            }
        }
    }

    /// <summary>
    /// Stops all workers.
    /// </summary>
    public async Task StopAsync()
    {
        if (!_isRunning)
            return;

        _isRunning = false;

        foreach (var kvp in _cancellationSources)
        {
            kvp.Value.Cancel();
        }

        // Wait for workers to complete (with timeout)
        var completionTasks = _workers.Values
            .Where(wt => wt.Task != null)
            .Select(wt => Task.WhenAny(wt.Task!, Task.Delay(5000)))
            .ToList();

        if (completionTasks.Count > 0)
            await Task.WhenAll(completionTasks);

        // Call stop handlers
        foreach (var kvp in _workers)
        {
            try
            {
                await kvp.Value.Worker.OnStopAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to stop background worker {WorkerId}.", kvp.Key);
            }
        }

        _cancellationSources.Clear();
    }

    /// <summary>
    /// Gets the status of a worker.
    /// </summary>
    public WorkerStatus? GetWorkerStatus(string workerId)
    {
        ArgumentNullException.ThrowIfNull(workerId);

        if (!_workers.TryGetValue(workerId, out var workerTask))
            return null;

        var isRunning = _isRunning
            && _cancellationSources.TryGetValue(workerId, out var cts)
            && !cts.Token.IsCancellationRequested;

        return new WorkerStatus
        {
            WorkerId = workerId,
            IsRunning = isRunning,
            LastExecutedAt = workerTask.LastExecutedAt,
            ExecutionCount = workerTask.ExecutionCount,
            ErrorCount = workerTask.ErrorCount,
            LastError = workerTask.LastError
        };
    }

    private async Task ExecuteWorkerLoop(string workerId, IBackgroundWorker worker, CancellationToken ct)
    {
        if (!_workers.TryGetValue(workerId, out var workerTask))
            return;

        // Let the caller capture the returned task before the first iteration runs
        await Task.Yield();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await worker.ExecuteAsync(ct);
                workerTask.LastExecutedAt = DateTime.UtcNow;
                workerTask.RecordSuccess();

                await Task.Delay(worker.Interval, ct);
            }
            catch (OperationCanceledException)
            {
                // Expected when cancellation is requested
                break;
            }
            catch (Exception ex)
            {
                // Log before recording, so anyone observing ErrorCount also sees the log entry.
                _logger.LogError(
                    ex,
                    "Background worker {WorkerId} failed; retrying after {Interval}.",
                    workerId,
                    worker.Interval);
                workerTask.RecordError(ex.Message);

                // Wait before retry
                try { await Task.Delay(worker.Interval, ct); }
                catch (OperationCanceledException) { break; }
            }
        }

        workerTask.Task = null;
    }

    /// <summary>
    /// Best-effort synchronous fallback for hosts that cannot await <see cref="DisposeAsync"/>.
    /// </summary>
    /// <remarks>
    /// Never blocks the calling thread. Cancels every worker and starts <see cref="StopAsync"/> in the background,
    /// so <see cref="IBackgroundWorker.OnStopAsync"/> may run after this method returns. Prefer
    /// <see cref="DisposeAsync"/>, which waits for the workers to stop.
    /// </remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var cts in _cancellationSources.Values)
            cts.Cancel();

        _ = StopAsync();
    }

    /// <summary>
    /// Stops all workers, awaiting their completion for up to 10 seconds.
    /// </summary>
    /// <remarks>
    /// If the workers do not stop within the timeout, a warning is logged and the method returns while they
    /// finish in the background.
    /// </remarks>
    /// <returns>A task that completes when the workers have stopped or the timeout has elapsed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            await StopAsync().WaitAsync(DisposeTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("Background workers did not stop within {Timeout}.", DisposeTimeout);
        }
    }

    private class WorkerTask
    {
        private long _executionCount;
        private long _errorCount;
        private string? _lastError;

        public IBackgroundWorker Worker { get; }
        public Task? Task { get; set; }
        public DateTime? LastExecutedAt { get; set; }
        public long ExecutionCount => Interlocked.Read(ref _executionCount);
        public long ErrorCount => Interlocked.Read(ref _errorCount);
        public string? LastError => Volatile.Read(ref _lastError);

        public WorkerTask(IBackgroundWorker worker)
        {
            ArgumentNullException.ThrowIfNull(worker);

            Worker = worker;
        }

        public void RecordSuccess()
        {
            Interlocked.Increment(ref _executionCount);
            Volatile.Write(ref _lastError, null);
        }

        public void RecordError(string message)
        {
            Interlocked.Increment(ref _errorCount);
            Volatile.Write(ref _lastError, message);
        }
    }
}

/// <summary>
/// Status information for a background worker.
/// </summary>
public class WorkerStatus
{
    /// <summary>
    /// Gets or sets the unique identifier of the worker.
    /// </summary>
    public string WorkerId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the worker is currently running.
    /// </summary>
    public bool IsRunning { get; set; }

    /// <summary>
    /// Gets or sets the UTC time of the last successful execution, or <c>null</c> if it has never completed one.
    /// </summary>
    public DateTime? LastExecutedAt { get; set; }

    /// <summary>
    /// Gets or sets the number of successful executions.
    /// </summary>
    public long ExecutionCount { get; set; }

    /// <summary>
    /// Gets or sets the number of executions that failed with an error.
    /// </summary>
    public long ErrorCount { get; set; }

    /// <summary>
    /// Gets or sets the message of the most recent error, or <c>null</c> if the last execution succeeded.
    /// </summary>
    public string? LastError { get; set; }
}
