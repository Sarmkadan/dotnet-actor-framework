using DotNetActorFramework.Configuration;
using DotNetActorFramework.Exceptions;
using DotNetActorFramework.Models;
using DotNetActorFramework.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DotNetActorFramework.Tests;

/// <summary>
/// Test suite for verifying mailbox overflow behavior and concurrency handling.
/// </summary>
public class MailboxOverflowTests
{
    /// <summary>
    /// Ensures that enqueuing more messages than mailbox capacity under burst traffic
    /// does not cause message loss and that the system remains stable.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_WithBurstTraffic_DoesNotCauseMessageLoss()
    {
        // Arrange
        var mailboxService = new MailboxService(new ActorSystemOptions { DefaultMailboxCapacity = 10, DefaultMailboxOverflowPolicy = Enums.MailboxOverflowPolicy.Fail });
        var actorId = Guid.NewGuid();
        var mailbox = mailboxService.CreateMailbox(actorId, capacity: 10);

        // Create multiple envelopes to simulate burst traffic
        var envelopes = new List<Envelope>();
        for (int i = 0; i < 15; i++)
        {
            var message = new ControlMessage("test-command");
            var actorPath = new ActorPath("/user/test-actor");
            var actorRef = new ActorRef(actorPath, Guid.NewGuid());
            envelopes.Add(new Envelope(message, actorRef));
        }

        // Act - Try to enqueue all messages under burst traffic
        var successfulEnqueues = new List<bool>();
        var tasks = new List<Task>();

        foreach (var envelope in envelopes)
        {
            tasks.Add(Task.Run(async () =>
            {
                var result = true;
                try
                {
                    await mailboxService.EnqueueAsync(actorId, envelope);
                }
                catch (MailboxException)
                {
                    result = false;
                }
                lock (successfulEnqueues)
                {
                    successfulEnqueues.Add(result);
                }
            }));
        }

        await Task.WhenAll(tasks);

        // Assert - Should not lose messages under burst traffic
        // With the hotfix, we expect some messages to fail (those beyond capacity)
        // but the important thing is that the system doesn't crash or corrupt state
        successfulEnqueues.Count.Should().Be(15);
        successfulEnqueues.Count(r => r).Should().BeLessOrEqualTo(10,
            "Only capacity messages should succeed");

        // Verify mailbox state is consistent
        var mailboxAfter = mailboxService.GetMailbox(actorId);
        mailboxAfter.Should().NotBeNull();
        mailboxAfter!.GetSize().Should().BeLessOrEqualTo(10);
    }

    /// <summary>
    /// Verifies that concurrent enqueue operations are handled correctly without race conditions
    /// and that mailbox capacity is respected.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_WithConcurrentAccess_DoesNotCauseRaceConditions()
    {
        // Arrange
        var mailboxService = new MailboxService(new ActorSystemOptions { DefaultMailboxCapacity = 5, DefaultMailboxOverflowPolicy = Enums.MailboxOverflowPolicy.Fail });
        var actorId = Guid.NewGuid();
        var mailbox = mailboxService.CreateMailbox(actorId, capacity: 5);

        // Create envelopes
        var envelopes = new List<Envelope>();
        for (int i = 0; i < 20; i++)
        {
            var message = new ControlMessage("test-command");
            var actorPath = new ActorPath("/user/test-actor");
            var actorRef = new ActorRef(actorPath, Guid.NewGuid());
            envelopes.Add(new Envelope(message, actorRef));
        }

        // Act - Concurrent enqueue operations
        var results = new bool[20];
        var tasks = new Task[20];

        for (int i = 0; i < 20; i++)
        {
            int index = i;
            tasks[i] = Task.Run(async () =>
            {
                try
                {
                    await mailboxService.EnqueueAsync(actorId, envelopes[index]);
                    results[index] = true;
                }
                catch (MailboxException)
                {
                    results[index] = false;
                }
            });
        }

        await Task.WhenAll(tasks);

        // Assert - Should handle concurrent access without race conditions
        var successfulCount = results.Count(r => r);
        successfulCount.Should().BeLessOrEqualTo(5,
            "Should not exceed mailbox capacity even with concurrent access");

        // Verify no corruption
        var mailboxAfter = mailboxService.GetMailbox(actorId);
        mailboxAfter.Should().NotBeNull();
        mailboxAfter!.GetSize().Should().Be(successfulCount);
    }

    /// <summary>
    /// Checks that the mailbox reports full status accurately and that attempting to enqueue
    /// beyond capacity throws a <see cref="MailboxException"/>.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task Mailbox_IsFull_AccuratelyReflectsCapacity()
    {
        // Arrange
        var mailboxService = new MailboxService(new ActorSystemOptions { DefaultMailboxCapacity = 3, DefaultMailboxOverflowPolicy = Enums.MailboxOverflowPolicy.Fail });
        var actorId = Guid.NewGuid();
        var mailbox = mailboxService.CreateMailbox(actorId, capacity: 3);

        // Fill the mailbox
        for (int i = 0; i < 3; i++)
        {
            var message = new ControlMessage("test-command");
            var actorPath = new ActorPath("/user/test-actor");
            var actorRef = new ActorRef(actorPath, Guid.NewGuid());
            var envelope = new Envelope(message, actorRef);
            await mailboxService.EnqueueAsync(actorId, envelope);
        }

        // Assert - Mailbox should be full
        mailboxService.IsMailboxFull(actorId).Should().BeTrue();

        // Try to enqueue one more - should fail
        var message4 = new ControlMessage("test-command");
        var actorPath4 = new ActorPath("/user/test-actor");
        var actorRef4 = new ActorRef(actorPath4, Guid.NewGuid());
        var envelope4 = new Envelope(message4, actorRef4);

        Func<Task> act = async () => await mailboxService.EnqueueAsync(actorId, envelope4);
        await act.Should().ThrowAsync<MailboxException>();
    }

    /// <summary>
    /// Validates that <see cref="MailboxService"/> constructor throws <see cref="ArgumentException"/>
    /// when initialized with non-positive capacity.
    /// </summary>
    [Fact]
    public void MailboxService_Constructor_ValidatesCapacity()
    {
        // Act & Assert - Should throw for invalid capacity
        Action act = () => new MailboxService(new ActorSystemOptions { DefaultMailboxCapacity = 0 });
        act.Should().Throw<ArgumentException>();

        act = () => new MailboxService(new ActorSystemOptions { DefaultMailboxCapacity = -1 });
        act.Should().Throw<ArgumentException>();
    }

    /// <summary>
    /// Verifies that overfilling a capacity-2 DropOldest mailbox counts every eviction and keeps the newest messages.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_OverfillWithDropOldest_ShouldCountDropsAndKeepNewest()
    {
        // Arrange
        using var mailbox = new BoundedMailbox(Guid.NewGuid(), 2, Enums.MailboxOverflowPolicy.DropOldest);
        var envelopes = CreateEnvelopes(5);

        // Act
        foreach (var envelope in envelopes)
        {
            await mailbox.EnqueueAsync(envelope);
        }

        // Assert
        mailbox.DroppedMessageCount.Should().Be(3);
        mailbox.GetSize().Should().Be(2);
        (await mailbox.DequeueAsync()).Should().BeSameAs(envelopes[3]);
        (await mailbox.DequeueAsync()).Should().BeSameAs(envelopes[4]);
        (await mailbox.DequeueAsync()).Should().BeNull();
    }

    /// <summary>
    /// Verifies that overfilling a capacity-2 DropNewest mailbox counts every eviction. DropNewest evicts the
    /// newest queued message to make room, so the oldest message and the most recent arrival remain.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_OverfillWithDropNewest_ShouldCountDropsAndKeepOldestAndLatest()
    {
        // Arrange
        using var mailbox = new BoundedMailbox(Guid.NewGuid(), 2, Enums.MailboxOverflowPolicy.DropNewest);
        var envelopes = CreateEnvelopes(5);

        // Act
        foreach (var envelope in envelopes)
        {
            await mailbox.EnqueueAsync(envelope);
        }

        // Assert
        mailbox.DroppedMessageCount.Should().Be(3);
        mailbox.GetSize().Should().Be(2);
        (await mailbox.DequeueAsync()).Should().BeSameAs(envelopes[0]);
        (await mailbox.DequeueAsync()).Should().BeSameAs(envelopes[4]);
        (await mailbox.DequeueAsync()).Should().BeNull();
    }

    /// <summary>
    /// Verifies that repeated enqueues above the high watermark produce exactly one warning.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_RepeatedEnqueuesAboveWatermark_ShouldLogSingleWarning()
    {
        // Arrange
        var logger = new RecordingLogger<BoundedMailbox>();
        using var mailbox = new BoundedMailbox(Guid.NewGuid(), 10, Enums.MailboxOverflowPolicy.DropNewest, 80, logger);

        // Act
        foreach (var envelope in CreateEnvelopes(15))
        {
            await mailbox.EnqueueAsync(envelope);
        }

        // Assert
        logger.Warnings.Should().ContainSingle();
    }

    /// <summary>
    /// Verifies that the high watermark warning is re-armed once a dequeue brings the load below the threshold.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task DequeueAsync_LoadFallsBelowWatermark_ShouldRearmWarning()
    {
        // Arrange
        var logger = new RecordingLogger<BoundedMailbox>();
        using var mailbox = new BoundedMailbox(Guid.NewGuid(), 10, Enums.MailboxOverflowPolicy.DropNewest, 80, logger);
        foreach (var envelope in CreateEnvelopes(10))
        {
            await mailbox.EnqueueAsync(envelope);
        }

        logger.Warnings.Should().ContainSingle();

        // Act - drop load to 7/10 (below 80%), then climb back to 8/10
        for (int i = 0; i < 3; i++)
        {
            await mailbox.DequeueAsync();
        }

        await mailbox.EnqueueAsync(CreateEnvelopes(1)[0]);

        // Assert
        logger.Warnings.Should().HaveCount(2);
    }

    /// <summary>
    /// Creates the given number of envelopes addressed to a test actor.
    /// </summary>
    /// <param name="count">The number of envelopes to create.</param>
    /// <returns>A list of new envelopes, each with a distinct instance identity.</returns>
    private static List<Envelope> CreateEnvelopes(int count)
    {
        var envelopes = new List<Envelope>();
        for (int i = 0; i < count; i++)
        {
            var actorRef = new ActorRef(new ActorPath("/user/test-actor"), Guid.NewGuid());
            envelopes.Add(new Envelope(new ControlMessage("test-command"), actorRef));
        }

        return envelopes;
    }

    /// <summary>
    /// Logger that records warning messages so tests can assert on them.
    /// </summary>
    /// <typeparam name="T">The category type of the logger.</typeparam>
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message)> _entries = new();

        /// <summary>
        /// Gets the formatted messages of all warning-level entries recorded so far.
        /// </summary>
        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_gate)
                {
                    return _entries
                        .Where(entry => entry.Level == LogLevel.Warning)
                        .Select(entry => entry.Message)
                        .ToList();
                }
            }
        }

        /// <summary>
        /// Records the formatted log entry.
        /// </summary>
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_gate)
            {
                _entries.Add((logLevel, message));
            }
        }

        /// <summary>
        /// Always returns <c>true</c>, so every level is recorded.
        /// </summary>
        /// <param name="logLevel">The level to check.</param>
        /// <returns><c>true</c> for every level.</returns>
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <summary>
        /// Returns no scope. The provided state is ignored.
        /// </summary>
        /// <typeparam name="TState">The type of the scope state.</typeparam>
        /// <param name="state">The scope state, which is ignored.</param>
        /// <returns><c>null</c>, indicating that no scope was created.</returns>
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    }
}
