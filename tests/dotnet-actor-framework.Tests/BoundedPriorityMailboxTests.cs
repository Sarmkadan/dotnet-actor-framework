// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetActorFramework.Exceptions;
using DotNetActorFramework.Models;
using DotNetActorFramework.Services;
using FluentAssertions;
using Xunit;

namespace DotNetActorFramework.Tests;

/// <summary>
/// Test suite for <see cref="BoundedPriorityMailbox"/> ordering and overflow behavior.
/// </summary>
public class BoundedPriorityMailboxTests
{
    /// <summary>
    /// Verifies that messages with mixed priorities are dequeued from highest to lowest priority,
    /// regardless of arrival order.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task DequeueAsync_MixedPriorities_ShouldDequeueHighestPriorityFirst()
    {
        // Arrange
        using var mailbox = new BoundedPriorityMailbox(Guid.NewGuid(), 10, Enums.MailboxOverflowPolicy.DropNewest);
        var low = CreateEnvelope(priority: 1, label: "low");
        var high = CreateEnvelope(priority: 9, label: "high");
        var medium = CreateEnvelope(priority: 5, label: "medium");
        var negative = CreateEnvelope(priority: -3, label: "negative");

        // Act
        await mailbox.EnqueueAsync(low);
        await mailbox.EnqueueAsync(high);
        await mailbox.EnqueueAsync(negative);
        await mailbox.EnqueueAsync(medium);

        // Assert
        (await mailbox.DequeueAsync()).Should().BeSameAs(high);
        (await mailbox.DequeueAsync()).Should().BeSameAs(medium);
        (await mailbox.DequeueAsync()).Should().BeSameAs(low);
        (await mailbox.DequeueAsync()).Should().BeSameAs(negative);
        (await mailbox.DequeueAsync()).Should().BeNull();
    }

    /// <summary>
    /// Verifies that messages sharing a priority are dequeued in the order they arrived.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task DequeueAsync_EqualPriorities_ShouldKeepFifoOrder()
    {
        // Arrange
        using var mailbox = new BoundedPriorityMailbox(Guid.NewGuid(), 10, Enums.MailboxOverflowPolicy.DropNewest);
        var envelopes = Enumerable.Range(0, 5).Select(i => CreateEnvelope(priority: 4, label: $"m{i}")).ToList();

        // Act
        foreach (var envelope in envelopes)
        {
            await mailbox.EnqueueAsync(envelope);
        }

        // Assert
        foreach (var expected in envelopes)
        {
            (await mailbox.DequeueAsync()).Should().BeSameAs(expected);
        }
    }

    /// <summary>
    /// Verifies that the DropNewest policy rejects the incoming message at capacity and keeps the queued ones.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_DropNewestAtCapacity_ShouldRejectIncomingMessage()
    {
        // Arrange
        using var mailbox = new BoundedPriorityMailbox(Guid.NewGuid(), 2, Enums.MailboxOverflowPolicy.DropNewest);
        var first = CreateEnvelope(priority: 1, label: "first");
        var second = CreateEnvelope(priority: 1, label: "second");
        var rejected = CreateEnvelope(priority: 100, label: "rejected");
        await mailbox.EnqueueAsync(first);
        await mailbox.EnqueueAsync(second);

        // Act
        var accepted = await mailbox.EnqueueAsync(rejected);

        // Assert
        accepted.Should().BeFalse();
        mailbox.DroppedMessageCount.Should().Be(1);
        mailbox.GetSize().Should().Be(2);
        mailbox.IsFull.Should().BeTrue();
        (await mailbox.DequeueAsync()).Should().BeSameAs(first);
        (await mailbox.DequeueAsync()).Should().BeSameAs(second);
        (await mailbox.DequeueAsync()).Should().BeNull();
    }

    /// <summary>
    /// Verifies that the DropOldest policy evicts the oldest message among the lowest-priority messages at capacity.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_DropOldestAtCapacity_ShouldEvictOldestLowestPriorityMessage()
    {
        // Arrange
        using var mailbox = new BoundedPriorityMailbox(Guid.NewGuid(), 3, Enums.MailboxOverflowPolicy.DropOldest);
        var highest = CreateEnvelope(priority: 5, label: "highest");
        var evicted = CreateEnvelope(priority: 1, label: "oldest-lowest");
        var survivor = CreateEnvelope(priority: 1, label: "newer-lowest");
        var incoming = CreateEnvelope(priority: 3, label: "incoming");
        await mailbox.EnqueueAsync(highest);
        await mailbox.EnqueueAsync(evicted);
        await mailbox.EnqueueAsync(survivor);

        // Act
        var accepted = await mailbox.EnqueueAsync(incoming);

        // Assert
        accepted.Should().BeTrue();
        mailbox.DroppedMessageCount.Should().Be(1);
        mailbox.GetSize().Should().Be(3);
        (await mailbox.DequeueAsync()).Should().BeSameAs(highest);
        (await mailbox.DequeueAsync()).Should().BeSameAs(incoming);
        (await mailbox.DequeueAsync()).Should().BeSameAs(survivor);
        (await mailbox.DequeueAsync()).Should().BeNull();
    }

    /// <summary>
    /// Verifies that the Fail policy throws <see cref="MailboxFullException"/> at capacity and leaves the queue unchanged.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_FailAtCapacity_ShouldThrowMailboxFullException()
    {
        // Arrange
        using var mailbox = new BoundedPriorityMailbox(Guid.NewGuid(), 2, Enums.MailboxOverflowPolicy.Fail);
        var first = CreateEnvelope(priority: 1, label: "first");
        await mailbox.EnqueueAsync(first);
        await mailbox.EnqueueAsync(CreateEnvelope(priority: 1, label: "second"));

        // Act
        var act = () => mailbox.EnqueueAsync(CreateEnvelope(priority: 9, label: "overflow"));

        // Assert
        await act.Should().ThrowAsync<MailboxFullException>();
        mailbox.GetSize().Should().Be(2);
        (await mailbox.DequeueAsync()).Should().BeSameAs(first);
    }

    /// <summary>
    /// Verifies that the Wait policy blocks the producer at capacity until a message is dequeued.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_WaitAtCapacity_ShouldCompleteOnlyAfterDequeue()
    {
        // Arrange
        using var mailbox = new BoundedPriorityMailbox(Guid.NewGuid(), 1, Enums.MailboxOverflowPolicy.Wait);
        var first = CreateEnvelope(priority: 1, label: "first");
        var waiting = CreateEnvelope(priority: 1, label: "waiting");
        await mailbox.EnqueueAsync(first);
        var pending = mailbox.EnqueueAsync(waiting);

        // Act
        await Task.Delay(50);
        var completedBeforeDequeue = pending.IsCompleted;
        var dequeued = await mailbox.DequeueAsync();
        var accepted = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        completedBeforeDequeue.Should().BeFalse();
        dequeued.Should().BeSameAs(first);
        accepted.Should().BeTrue();
        mailbox.DroppedMessageCount.Should().Be(0);
        (await mailbox.DequeueAsync()).Should().BeSameAs(waiting);
    }

    /// <summary>
    /// Verifies that GetLoadFactor reports the queued fraction of capacity as messages are enqueued and dequeued.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task GetLoadFactor_AfterEnqueueAndDequeue_ShouldReflectQueuedFraction()
    {
        // Arrange
        using var mailbox = new BoundedPriorityMailbox(Guid.NewGuid(), 4, Enums.MailboxOverflowPolicy.DropNewest);

        // Act
        await mailbox.EnqueueAsync(CreateEnvelope(priority: 1, label: "a"));
        await mailbox.EnqueueAsync(CreateEnvelope(priority: 2, label: "b"));
        var loadWhenHalfFull = mailbox.GetLoadFactor();
        await mailbox.DequeueAsync();

        // Assert
        loadWhenHalfFull.Should().Be(0.5);
        mailbox.GetLoadFactor().Should().Be(0.25);
        mailbox.IsFull.Should().BeFalse();
    }

    /// <summary>
    /// Creates an envelope whose message carries the given priority and a label for identification.
    /// </summary>
    /// <param name="priority">The message priority.</param>
    /// <param name="label">A label stored as the message payload.</param>
    /// <returns>A new envelope.</returns>
    private static Envelope CreateEnvelope(int priority, string label)
    {
        var actorRef = new ActorRef(new ActorPath("/user/test-actor"), Guid.NewGuid());
        return new Envelope(new Message<string>(label) { Priority = priority }, actorRef);
    }
}
