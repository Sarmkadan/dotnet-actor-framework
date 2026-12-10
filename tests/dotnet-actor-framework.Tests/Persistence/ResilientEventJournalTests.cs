// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
//
// xUnit tests for ResilientEventJournal covering failure accounting, caller
// cancellation, and half-open circuit breaker probing.
// =============================================================================

using DotNetActorFramework.Exceptions;
using DotNetActorFramework.Persistence.Abstractions;
using DotNetActorFramework.Persistence.Abstractions.Resilience;
using FluentAssertions;
using Xunit;

namespace DotNetActorFramework.Tests.Persistence;

public class ResilientEventJournalTests
{
    private readonly Guid _testActorId = Guid.NewGuid();
    private const string TestActorPath = "/test/actor";

    [Fact]
    public async Task AppendEventsAsync_WhenRetriesAndFallbackFail_ShouldRecordOneFailure()
    {
        // Arrange
        var journal = new FakeEventJournal { OnCall = _ => throw new TimeoutException("Database timeout.") };
        var sut = new ResilientEventJournal(journal, CreateOptions(failureThreshold: 2));

        // Act
        Func<Task> firstCall = () => AppendAsync(sut);
        await firstCall.Should().ThrowAsync<PersistenceUnavailableException>();

        // Assert: one logical failure must not open a circuit with threshold 2,
        // so the second call still reaches the inner journal instead of failing fast.
        Func<Task> secondCall = () => AppendAsync(sut);
        await secondCall.Should().ThrowAsync<PersistenceUnavailableException>();
        journal.CallCount.Should().Be(4);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenCallerCancels_ShouldNotRetry()
    {
        // Arrange
        var journal = new FakeEventJournal { OnCall = _ => throw new OperationCanceledException() };
        var sut = new ResilientEventJournal(journal, CreateOptions(maxRetryAttempts: 3));

        // Act
        Func<Task> act = () => AppendAsync(sut);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
        journal.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenCircuitHalfOpen_ShouldAdmitSingleProbe()
    {
        // Arrange
        var journal = new FakeEventJournal();
        var sut = new ResilientEventJournal(journal, CreateOptions(cooldown: TimeSpan.FromMilliseconds(10)));
        await OpenCircuitAsync(sut, journal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));

        var probeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        journal.OnCall = async _ =>
        {
            probeEntered.TrySetResult(true);
            await releaseProbe.Task;
        };

        // Act: the probe is held inside the inner journal while a second caller arrives.
        var probe = AppendAsync(sut);
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: the concurrent caller is rejected without touching the inner journal.
        Func<Task> concurrentCall = () => AppendAsync(sut);
        await concurrentCall.Should().ThrowAsync<PersistenceUnavailableException>();
        journal.CallCount.Should().Be(3);

        // Once the probe succeeds the circuit closes and calls flow again.
        releaseProbe.SetResult(true);
        await probe;
        await AppendAsync(sut);
        journal.CallCount.Should().Be(4);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenHalfOpenProbeFails_ShouldReopenCircuit()
    {
        // Arrange
        var journal = new FakeEventJournal();
        var sut = new ResilientEventJournal(journal, CreateOptions(cooldown: TimeSpan.FromMilliseconds(10)));
        await OpenCircuitAsync(sut, journal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));

        // Act: the probe fails (attempt and fallback), which must reopen the circuit.
        journal.OnCall = _ => throw new TimeoutException("Database timeout.");
        Func<Task> probe = () => AppendAsync(sut);
        await probe.Should().ThrowAsync<PersistenceUnavailableException>();
        journal.CallCount.Should().Be(4);

        // Assert: the next call fails fast without reaching the inner journal.
        Func<Task> nextCall = () => AppendAsync(sut);
        await nextCall.Should().ThrowAsync<PersistenceUnavailableException>();
        journal.CallCount.Should().Be(4);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenHalfOpenProbeCancelled_ShouldAllowNextProbe()
    {
        // Arrange
        var journal = new FakeEventJournal();
        var sut = new ResilientEventJournal(journal, CreateOptions(cooldown: TimeSpan.FromMilliseconds(10)));
        await OpenCircuitAsync(sut, journal);
        await Task.Delay(TimeSpan.FromMilliseconds(100));

        // Act: the probe is cancelled by the caller, which records no outcome.
        journal.OnCall = _ => throw new OperationCanceledException();
        Func<Task> cancelledProbe = () => AppendAsync(sut);
        await cancelledProbe.Should().ThrowAsync<OperationCanceledException>();

        // Assert: the probe slot is free again, so the next call is admitted and can close the circuit.
        journal.OnCall = null;
        Func<Task> nextProbe = () => AppendAsync(sut);
        await nextProbe.Should().NotThrowAsync();
        journal.CallCount.Should().Be(4);
    }

    private static ResilienceOptions CreateOptions(
        int maxRetryAttempts = 1,
        int failureThreshold = 1,
        TimeSpan? cooldown = null)
    {
        return new ResilienceOptions
        {
            MaxRetryAttempts = maxRetryAttempts,
            BaseDelayMilliseconds = 1,
            MaxDelayMilliseconds = 1,
            CircuitBreakerFailureThreshold = failureThreshold,
            CircuitBreakerCooldownPeriod = cooldown ?? TimeSpan.FromHours(1)
        };
    }

    private Task AppendAsync(ResilientEventJournal sut)
    {
        return sut.AppendEventsAsync(_testActorId, TestActorPath, Array.Empty<ActorEvent>());
    }

    private async Task OpenCircuitAsync(ResilientEventJournal sut, FakeEventJournal journal)
    {
        journal.OnCall = _ => throw new TimeoutException("Database timeout.");
        Func<Task> act = () => AppendAsync(sut);
        await act.Should().ThrowAsync<PersistenceUnavailableException>();
        journal.OnCall = null;
    }

    /// <summary>
    /// An <see cref="IEventJournal"/> that counts calls and runs <see cref="OnCall"/> for each one.
    /// Throwing from the callback fails the call; returning a pending task holds it.
    /// </summary>
    private sealed class FakeEventJournal : IEventJournal
    {
        private int _callCount;

        /// <summary>
        /// Gets the number of calls that reached this journal, including failed ones.
        /// </summary>
        public int CallCount => Volatile.Read(ref _callCount);

        /// <summary>
        /// Gets or sets the callback invoked with the 1-based call number. Null means calls succeed immediately.
        /// </summary>
        public Func<int, Task>? OnCall { get; set; }

        public Task AppendEventsAsync(Guid actorId, string actorPath, IEnumerable<ActorEvent> events) => InvokeAsync();

        public async Task<IEnumerable<ActorEvent>> ReadEventsAsync(Guid actorId, string actorPath, long fromSequenceNr, long toSequenceNr)
        {
            await InvokeAsync();
            return Array.Empty<ActorEvent>();
        }

        public async Task<IEnumerable<ActorEvent>> ReadEventsBackwardAsync(Guid actorId, string actorPath, long fromSequenceNr, long toSequenceNr)
        {
            await InvokeAsync();
            return Array.Empty<ActorEvent>();
        }

        public Task DeleteEventsAsync(Guid actorId, string actorPath, long maxSequenceNr) => InvokeAsync();

        public Task DeleteAllEventsAsync(Guid actorId, string actorPath) => InvokeAsync();

        private async Task InvokeAsync()
        {
            var callNumber = Interlocked.Increment(ref _callCount);
            if (OnCall is not null)
            {
                await OnCall(callNumber);
            }
        }
    }
}
