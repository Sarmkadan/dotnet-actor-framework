// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Diagnostics;
using DotNetActorFramework.BackgroundWorkers;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DotNetActorFramework.Tests;

/// <summary>
/// Contains unit tests for BackgroundWorkerService lifecycle, error handling and logging.
/// </summary>
public class BackgroundWorkerServiceTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Tests that DisposeAsync cancels a running worker, runs its stop handler, and returns promptly.
    /// </summary>
    [Fact]
    public async Task DisposeAsync_WhenWorkerIsRunning_StopsItWithoutBlocking()
    {
        var worker = new TestWorker("ticker");
        var service = new BackgroundWorkerService();
        service.RegisterWorker(worker);
        await service.StartAsync();
        await WaitUntilAsync(() => service.GetWorkerStatus("ticker")!.ExecutionCount >= 2);

        var stopwatch = Stopwatch.StartNew();
        await service.DisposeAsync();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));

        service.GetWorkerStatus("ticker")!.IsRunning.Should().BeFalse();
        worker.StopCalls.Should().Be(1);
    }

    /// <summary>
    /// Tests that a worker whose ExecuteAsync throws increments ErrorCount, records LastError,
    /// and logs the failure with the worker id.
    /// </summary>
    [Fact]
    public async Task ExecuteWorkerLoop_WhenWorkerThrows_IncrementsErrorCountAndLogsWorkerId()
    {
        var logger = new CapturingLogger<BackgroundWorkerService>();
        var worker = new TestWorker("failing", _ => throw new InvalidOperationException("boom"));
        var service = new BackgroundWorkerService(logger);
        service.RegisterWorker(worker);
        await service.StartAsync();
        await WaitUntilAsync(() => service.GetWorkerStatus("failing")!.ErrorCount >= 1);
        await service.DisposeAsync();

        var status = service.GetWorkerStatus("failing")!;
        status.LastError.Should().Be("boom");
        logger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Error
            && e.Message.Contains("failing")
            && e.Exception is InvalidOperationException);
    }

    /// <summary>
    /// Tests that the worker loop keeps executing after an error instead of exiting.
    /// </summary>
    [Fact]
    public async Task ExecuteWorkerLoop_AfterError_KeepsRunning()
    {
        var calls = 0;
        var worker = new TestWorker("flaky", _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new InvalidOperationException("first run fails");

            return Task.CompletedTask;
        });
        var service = new BackgroundWorkerService();
        service.RegisterWorker(worker);
        await service.StartAsync();
        await WaitUntilAsync(() => service.GetWorkerStatus("flaky")!.ExecutionCount >= 2);
        await service.DisposeAsync();

        var status = service.GetWorkerStatus("flaky")!;
        status.ErrorCount.Should().Be(1);
        status.LastError.Should().BeNull();
        status.ExecutionCount.Should().BeGreaterThanOrEqualTo(2);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condition was not met within the wait timeout.");

            await Task.Delay(5);
        }
    }

    private sealed class TestWorker : IBackgroundWorker
    {
        private readonly Func<CancellationToken, Task> _work;
        private int _stopCalls;

        public TestWorker(string workerId, Func<CancellationToken, Task>? work = null)
        {
            WorkerId = workerId;
            _work = work ?? (_ => Task.CompletedTask);
        }

        public string WorkerId { get; }

        public TimeSpan Interval { get; } = TimeSpan.FromMilliseconds(10);

        public int StopCalls => Volatile.Read(ref _stopCalls);

        public Task ExecuteAsync(CancellationToken cancellationToken) => _work(cancellationToken);

        public Task OnStopAsync()
        {
            Interlocked.Increment(ref _stopCalls);
            return Task.CompletedTask;
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));
        }
    }
}
