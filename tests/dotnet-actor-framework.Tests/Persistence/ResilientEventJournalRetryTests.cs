// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
//
// xUnit tests for ResilientEventJournal covering transient classification,
// retry and fallback, circuit breaker opening and cooldown, and passthrough
// of the append, read and delete operations.
// =============================================================================

using DotNetActorFramework.Exceptions;
using DotNetActorFramework.Persistence.Abstractions;
using DotNetActorFramework.Persistence.Abstractions.Resilience;
using FluentAssertions;
using Xunit;

namespace DotNetActorFramework.Tests.Persistence;

public class ResilientEventJournalRetryTests
{
    private readonly Guid _testActorId = Guid.NewGuid();
    private const string TestActorPath = "/test/actor";

    [Fact]
    public async Task AppendEventsAsync_WhenTransientFailureThenSuccess_ShouldReturnAfterTwoCalls()
    {
        // Arrange
        var journal = new ScriptedEventJournal { Outcome = n => n == 1 ? new TimeoutException("Database timeout.") : null };
        var sut = new ResilientEventJournal(journal, CreateOptions());

        // Act
        Func<Task> act = () => AppendAsync(sut);

        // Assert
        await act.Should().NotThrowAsync();
        journal.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenNonTransientFailure_ShouldPropagateWithoutRetry()
    {
        // Arrange
        var journal = new ScriptedEventJournal { Outcome = _ => new InvalidOperationException("Invalid event batch.") };
        var sut = new ResilientEventJournal(journal, CreateOptions(maxRetryAttempts: 3));

        // Act
        Func<Task> act = () => AppendAsync(sut);

        // Assert: the original exception surfaces unwrapped, and neither retries nor the fallback run.
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Invalid event batch.");
        journal.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenMessageContainsConnection_ShouldTreatAsTransient()
    {
        // Arrange: the exception type is not transient, but its message mentions a connection.
        var journal = new ScriptedEventJournal
        {
            Outcome = n => n == 1 ? new InvalidOperationException("Lost connection to the store.") : null
        };
        var sut = new ResilientEventJournal(journal, CreateOptions());

        // Act
        Func<Task> act = () => AppendAsync(sut);

        // Assert: the failure is retried, so the second attempt succeeds.
        await act.Should().NotThrowAsync();
        journal.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenRetriesExhausted_ShouldRunFallback()
    {
        // Arrange: every retry attempt fails, and the fallback (call 4) succeeds.
        var journal = new ScriptedEventJournal
        {
            Outcome = n => n <= 3 ? new TimeoutException("Database timeout.") : null
        };
        var sut = new ResilientEventJournal(journal, CreateOptions(maxRetryAttempts: 3));

        // Act
        Func<Task> act = () => AppendAsync(sut);

        // Assert
        await act.Should().NotThrowAsync();
        journal.CallCount.Should().Be(4);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenFallbackAlsoFails_ShouldThrowPersistenceUnavailableWithInnerException()
    {
        // Arrange
        var journal = new ScriptedEventJournal { Outcome = _ => new TimeoutException("Database timeout.") };
        var sut = new ResilientEventJournal(journal, CreateOptions(maxRetryAttempts: 3));

        // Act
        Func<Task> act = () => AppendAsync(sut);

        // Assert
        var assertion = await act.Should().ThrowAsync<PersistenceUnavailableException>();
        assertion.Which.InnerException.Should().BeOfType<TimeoutException>();
        journal.CallCount.Should().Be(4);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenFailureThresholdReached_ShouldFailFastWithoutCallingInner()
    {
        // Arrange: each logical call makes two inner calls (one attempt plus the fallback).
        var journal = new ScriptedEventJournal { Outcome = _ => new TimeoutException("Database timeout.") };
        var sut = new ResilientEventJournal(journal, CreateOptions(maxRetryAttempts: 1, failureThreshold: 2));

        Func<Task> firstCall = () => AppendAsync(sut);
        Func<Task> secondCall = () => AppendAsync(sut);
        await firstCall.Should().ThrowAsync<PersistenceUnavailableException>();
        await secondCall.Should().ThrowAsync<PersistenceUnavailableException>();
        journal.CallCount.Should().Be(4);

        // Act
        Func<Task> thirdCall = () => AppendAsync(sut);

        // Assert: the circuit is open, so the call is rejected before reaching the inner journal.
        await thirdCall.Should().ThrowAsync<PersistenceUnavailableException>();
        journal.CallCount.Should().Be(4);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenCooldownElapses_ShouldReachInnerJournalAgain()
    {
        // Arrange: a single failed call opens the circuit, and the inner journal recovers afterwards.
        var journal = new ScriptedEventJournal { Outcome = n => n <= 2 ? new TimeoutException("Database timeout.") : null };
        var sut = new ResilientEventJournal(journal, CreateOptions(
            maxRetryAttempts: 1,
            failureThreshold: 1,
            cooldown: TimeSpan.FromMilliseconds(20)));
        Func<Task> openingCall = () => AppendAsync(sut);
        await openingCall.Should().ThrowAsync<PersistenceUnavailableException>();
        journal.CallCount.Should().Be(2);

        await Task.Delay(TimeSpan.FromMilliseconds(200));

        // Act
        Func<Task> act = () => AppendAsync(sut);

        // Assert: the cooldown has elapsed, so the call is admitted and reaches the inner journal.
        await act.Should().NotThrowAsync();
        journal.CallCount.Should().Be(3);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenSuccessFollowsFailures_ShouldResetFailureCount()
    {
        // Arrange: threshold 2, and each logical call makes two inner calls when it fails.
        // Logical call 1 fails (count 1), logical call 2 succeeds (count reset to 0),
        // logical call 3 fails (count 1). The circuit must still be closed.
        var journal = new ScriptedEventJournal
        {
            Outcome = n => n is 1 or 2 or 4 or 5 ? new TimeoutException("Database timeout.") : null
        };
        var sut = new ResilientEventJournal(journal, CreateOptions(maxRetryAttempts: 1, failureThreshold: 2));

        Func<Task> failingCall = () => AppendAsync(sut);
        Func<Task> succeedingCall = () => AppendAsync(sut);
        await failingCall.Should().ThrowAsync<PersistenceUnavailableException>();
        await succeedingCall.Should().NotThrowAsync();
        await failingCall.Should().ThrowAsync<PersistenceUnavailableException>();
        journal.CallCount.Should().Be(5);

        // Act
        Func<Task> act = () => AppendAsync(sut);

        // Assert: the next call reaches the inner journal instead of failing fast.
        await act.Should().NotThrowAsync();
        journal.CallCount.Should().Be(6);
    }

    [Fact]
    public async Task AppendEventsAsync_WhenCalled_ShouldPassEventsToInnerJournal()
    {
        // Arrange
        var journal = new ScriptedEventJournal();
        var sut = new ResilientEventJournal(journal, CreateOptions());
        var events = new[] { new ActorEvent(_testActorId, TestActorPath, 1, DateTime.UtcNow, "created") };

        // Act
        await sut.AppendEventsAsync(_testActorId, TestActorPath, events);

        // Assert
        journal.CallCount.Should().Be(1);
        journal.LastAppend.Should().NotBeNull();
        journal.LastAppend!.Value.ActorId.Should().Be(_testActorId);
        journal.LastAppend.Value.ActorPath.Should().Be(TestActorPath);
        journal.LastAppend.Value.Events.Should().BeSameAs(events);
    }

    [Fact]
    public async Task ReadEventsAsync_WhenCalled_ShouldReturnInnerJournalEvents()
    {
        // Arrange
        var expected = new[] { new ActorEvent(_testActorId, TestActorPath, 3, DateTime.UtcNow, "moved") };
        var journal = new ScriptedEventJournal { ReadResult = expected };
        var sut = new ResilientEventJournal(journal, CreateOptions());

        // Act
        var actual = await sut.ReadEventsAsync(_testActorId, TestActorPath, 1, 5);

        // Assert
        actual.Should().BeSameAs(expected);
        journal.CallCount.Should().Be(1);
        journal.LastRead.Should().Be((_testActorId, TestActorPath, 1L, 5L));
    }

    [Fact]
    public async Task DeleteAllEventsAsync_WhenCalled_ShouldForwardToInnerJournal()
    {
        // Arrange
        var journal = new ScriptedEventJournal();
        var sut = new ResilientEventJournal(journal, CreateOptions());

        // Act
        await sut.DeleteAllEventsAsync(_testActorId, TestActorPath);

        // Assert
        journal.CallCount.Should().Be(1);
        journal.LastDeleteAll.Should().Be((_testActorId, TestActorPath));
    }

    private static ResilienceOptions CreateOptions(
        int maxRetryAttempts = 3,
        int failureThreshold = 5,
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

    /// <summary>
    /// An <see cref="IEventJournal"/> whose per-call outcome is scripted. Each call is numbered from 1; the
    /// <see cref="Outcome"/> callback returns the exception to throw for that call, or null to succeed.
    /// </summary>
    private sealed class ScriptedEventJournal : IEventJournal
    {
        private int _callCount;

        /// <summary>
        /// Gets the number of calls that reached this journal, including failed ones.
        /// </summary>
        public int CallCount => Volatile.Read(ref _callCount);

        /// <summary>
        /// Gets or sets the callback that receives the 1-based call number and returns the exception to throw,
        /// or null for success. The default succeeds on every call.
        /// </summary>
        public Func<int, Exception?> Outcome { get; set; } = _ => null;

        /// <summary>
        /// Gets or sets the events returned by <see cref="ReadEventsAsync"/>.
        /// </summary>
        public IEnumerable<ActorEvent> ReadResult { get; set; } = Array.Empty<ActorEvent>();

        /// <summary>
        /// Gets the arguments of the last successful <see cref="AppendEventsAsync"/> call.
        /// </summary>
        public (Guid ActorId, string ActorPath, IEnumerable<ActorEvent> Events)? LastAppend { get; private set; }

        /// <summary>
        /// Gets the arguments of the last <see cref="ReadEventsAsync"/> call.
        /// </summary>
        public (Guid ActorId, string ActorPath, long From, long To)? LastRead { get; private set; }

        /// <summary>
        /// Gets the arguments of the last <see cref="DeleteAllEventsAsync"/> call.
        /// </summary>
        public (Guid ActorId, string ActorPath)? LastDeleteAll { get; private set; }

        public Task AppendEventsAsync(Guid actorId, string actorPath, IEnumerable<ActorEvent> events)
        {
            Invoke();
            LastAppend = (actorId, actorPath, events);
            return Task.CompletedTask;
        }

        public Task<IEnumerable<ActorEvent>> ReadEventsAsync(Guid actorId, string actorPath, long fromSequenceNr, long toSequenceNr)
        {
            Invoke();
            LastRead = (actorId, actorPath, fromSequenceNr, toSequenceNr);
            return Task.FromResult(ReadResult);
        }

        public Task<IEnumerable<ActorEvent>> ReadEventsBackwardAsync(Guid actorId, string actorPath, long fromSequenceNr, long toSequenceNr)
        {
            Invoke();
            return Task.FromResult<IEnumerable<ActorEvent>>(Array.Empty<ActorEvent>());
        }

        public Task DeleteEventsAsync(Guid actorId, string actorPath, long maxSequenceNr)
        {
            Invoke();
            return Task.CompletedTask;
        }

        public Task DeleteAllEventsAsync(Guid actorId, string actorPath)
        {
            Invoke();
            LastDeleteAll = (actorId, actorPath);
            return Task.CompletedTask;
        }

        private void Invoke()
        {
            var callNumber = Interlocked.Increment(ref _callCount);
            var failure = Outcome(callNumber);
            if (failure is not null)
            {
                throw failure;
            }
        }
    }
}
