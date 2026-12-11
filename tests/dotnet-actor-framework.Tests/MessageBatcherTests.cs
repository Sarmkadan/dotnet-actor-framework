// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Diagnostics;
using DotNetActorFramework.Models;
using DotNetActorFramework.Utilities;
using FluentAssertions;
using Xunit;

/// <summary>
/// Tests for the MessageBatcher and MessageThrottler utilities.
/// </summary>
public class MessageBatcherTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Creates a simple message with the given command name.
    /// </summary>
    private static Message CreateMessage(string command = "test-command")
        => new ControlMessage(command);

    /// <summary>
    /// Verifies that AddMessage returns null while the batch is below its size and returns the full batch in insertion order once it is reached.
    /// </summary>
    [Fact]
    public void AddMessage_BelowBatchSize_ShouldReturnNullUntilFull()
    {
        using var batcher = new MessageBatcher(batchSize: 3);
        var messages = new[] { CreateMessage("a"), CreateMessage("b"), CreateMessage("c") };

        batcher.AddMessage("key", messages[0]).Should().BeNull();
        batcher.AddMessage("key", messages[1]).Should().BeNull();

        var batch = batcher.AddMessage("key", messages[2]);

        batch.Should().NotBeNull();
        batch.Should().Equal(messages);
    }

    /// <summary>
    /// Verifies that after a batch is returned, the next messages under the same key start a new batch.
    /// </summary>
    [Fact]
    public void AddMessage_AfterBatchIsReturned_ShouldStartNewBatch()
    {
        using var batcher = new MessageBatcher(batchSize: 2);
        var first = new[] { CreateMessage("1"), CreateMessage("2") };
        var second = new[] { CreateMessage("3"), CreateMessage("4") };

        batcher.AddMessage("key", first[0]);
        batcher.AddMessage("key", first[1]).Should().Equal(first);

        batcher.AddMessage("key", second[0]).Should().BeNull();
        batcher.AddMessage("key", second[1]).Should().Equal(second);
    }

    /// <summary>
    /// Verifies that messages with different batch keys are kept in separate batches.
    /// </summary>
    [Fact]
    public void AddMessage_DifferentKeys_ShouldIsolateBatches()
    {
        using var batcher = new MessageBatcher(batchSize: 2);
        var alpha = new[] { CreateMessage("alpha-1"), CreateMessage("alpha-2") };
        var beta = new[] { CreateMessage("beta-1"), CreateMessage("beta-2") };

        batcher.AddMessage("alpha", alpha[0]).Should().BeNull();
        batcher.AddMessage("beta", beta[0]).Should().BeNull();

        batcher.AddMessage("alpha", alpha[1]).Should().Equal(alpha);
        batcher.AddMessage("beta", beta[1]).Should().Equal(beta);
    }

    /// <summary>
    /// Verifies that FlushBatch returns the pending messages for a key and clears that key's batch.
    /// </summary>
    [Fact]
    public void FlushBatch_PendingMessages_ShouldReturnThemAndClearBatch()
    {
        using var batcher = new MessageBatcher(batchSize: 10);
        var messages = new[] { CreateMessage("1"), CreateMessage("2") };
        batcher.AddMessage("key", messages[0]);
        batcher.AddMessage("key", messages[1]);

        var flushed = batcher.FlushBatch("key");

        flushed.Should().NotBeNull();
        flushed.Should().Equal(messages);
        batcher.FlushBatch("key").Should().BeNull();
    }

    /// <summary>
    /// Verifies that FlushBatch returns null for a key that has never been used.
    /// </summary>
    [Fact]
    public void FlushBatch_UnknownKey_ShouldReturnNull()
    {
        using var batcher = new MessageBatcher(batchSize: 10);

        batcher.FlushBatch("missing").Should().BeNull();
    }

    /// <summary>
    /// Verifies that FlushBatch only drains the requested key and leaves other keys untouched.
    /// </summary>
    [Fact]
    public void FlushBatch_OneKey_ShouldLeaveOtherKeysPending()
    {
        using var batcher = new MessageBatcher(batchSize: 10);
        var other = new[] { CreateMessage("other-1"), CreateMessage("other-2") };
        batcher.AddMessage("flushed", CreateMessage("flushed-1"));
        batcher.AddMessage("other", other[0]);
        batcher.AddMessage("other", other[1]);

        batcher.FlushBatch("flushed").Should().HaveCount(1);

        batcher.FlushBatch("other").Should().Equal(other);
    }

    /// <summary>
    /// Verifies that FlushAll returns every pending batch keyed by its batch key and drains all of them.
    /// </summary>
    [Fact]
    public void FlushAll_PendingBatches_ShouldReturnAllKeysAndDrainThem()
    {
        using var batcher = new MessageBatcher(batchSize: 10);
        var alpha = new[] { CreateMessage("alpha-1"), CreateMessage("alpha-2") };
        var beta = new[] { CreateMessage("beta-1") };
        batcher.AddMessage("alpha", alpha[0]);
        batcher.AddMessage("alpha", alpha[1]);
        batcher.AddMessage("beta", beta[0]);

        var result = batcher.FlushAll();

        result.Should().HaveCount(2);
        result["alpha"].Should().Equal(alpha);
        result["beta"].Should().Equal(beta);
        batcher.FlushBatch("alpha").Should().BeNull();
        batcher.FlushBatch("beta").Should().BeNull();
        batcher.FlushAll().Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that the BatchExpired event fires with the key and the pending messages once the batch timeout has elapsed.
    /// </summary>
    [Fact]
    public async Task BatchExpired_TimeoutElapsed_ShouldRaiseWithKeyAndMessages()
    {
        using var batcher = new MessageBatcher(batchSize: 10, batchTimeout: TimeSpan.FromMilliseconds(50));
        var messages = new[] { CreateMessage("1"), CreateMessage("2") };
        var expired = new TaskCompletionSource<(string Key, IReadOnlyList<Message> Messages)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        batcher.BatchExpired += (key, batch) => expired.TrySetResult((key, batch));
        batcher.AddMessage("key", messages[0]);
        batcher.AddMessage("key", messages[1]);

        var (key, batch) = await expired.Task.WaitAsync(WaitLimit);

        key.Should().Be("key");
        batch.Should().Equal(messages);
    }

    /// <summary>
    /// Verifies that a BatchExpired handler that throws does not stop the flush timer, so later expired batches are still delivered.
    /// </summary>
    [Fact]
    public async Task BatchExpired_HandlerThrows_ShouldKeepFlushingLaterBatches()
    {
        using var batcher = new MessageBatcher(batchSize: 10, batchTimeout: TimeSpan.FromMilliseconds(50));
        var invocations = 0;
        var secondDelivery = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDelivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        batcher.BatchExpired += (key, _) =>
        {
            var count = Interlocked.Increment(ref invocations);
            if (count == 1)
            {
                firstDelivered.TrySetResult(true);
                throw new InvalidOperationException("subscriber failure");
            }

            secondDelivery.TrySetResult(key);
        };

        batcher.AddMessage("first", CreateMessage("first"));
        await firstDelivered.Task.WaitAsync(WaitLimit);

        batcher.AddMessage("second", CreateMessage("second"));

        (await secondDelivery.Task.WaitAsync(WaitLimit)).Should().Be("second");
    }

    /// <summary>
    /// Verifies that AddMessage throws ObjectDisposedException after the batcher is disposed.
    /// </summary>
    [Fact]
    public void AddMessage_AfterDispose_ShouldThrowObjectDisposedException()
    {
        var batcher = new MessageBatcher(batchSize: 10);
        batcher.Dispose();

        Action act = () => batcher.AddMessage("key", CreateMessage());

        act.Should().Throw<ObjectDisposedException>();
    }

    /// <summary>
    /// Verifies that FlushBatch throws ObjectDisposedException after the batcher is disposed.
    /// </summary>
    [Fact]
    public void FlushBatch_AfterDispose_ShouldThrowObjectDisposedException()
    {
        var batcher = new MessageBatcher(batchSize: 10);
        batcher.Dispose();

        Action act = () => batcher.FlushBatch("key");

        act.Should().Throw<ObjectDisposedException>();
    }

    /// <summary>
    /// Verifies that the constructor rejects a non-positive batch size.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_NonPositiveBatchSize_ShouldThrowArgumentOutOfRangeException(int batchSize)
    {
        Action act = () => new MessageBatcher(batchSize);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("batchSize");
    }

    /// <summary>
    /// Verifies that the constructor rejects a zero or negative batch timeout.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_NonPositiveBatchTimeout_ShouldThrowArgumentOutOfRangeException(int milliseconds)
    {
        Action act = () => new MessageBatcher(10, TimeSpan.FromMilliseconds(milliseconds));

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("batchTimeout");
    }

    /// <summary>
    /// Verifies that MessageThrottler rejects a non-positive rate.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void MessageThrottler_NonPositiveRate_ShouldThrowArgumentOutOfRangeException(int messagesPerSecond)
    {
        Action act = () => new MessageThrottler(messagesPerSecond);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("messagesPerSecond");
    }

    /// <summary>
    /// Verifies that TryProcess allows the first call and rejects an immediate second call at a low rate.
    /// </summary>
    [Fact]
    public void MessageThrottler_TryProcessAtLowRate_ShouldAllowOnceThenReject()
    {
        var throttler = new MessageThrottler(1);

        throttler.TryProcess().Should().BeTrue();
        throttler.TryProcess().Should().BeFalse();
    }

    /// <summary>
    /// Verifies that ThrottleAsync spaces consecutive calls at least roughly 1/rate apart.
    /// </summary>
    [Fact]
    public async Task MessageThrottler_ThrottleAsync_ShouldSpaceCallsByRate()
    {
        const int rate = 20;
        const int calls = 5;
        var interval = TimeSpan.FromSeconds(1.0 / rate);
        var throttler = new MessageThrottler(rate);

        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < calls; i++)
        {
            await throttler.ThrottleAsync();
        }
        stopwatch.Stop();

        // The first call is immediate; the remaining calls each wait about one interval.
        // A small slack absorbs timer granularity.
        var minimum = interval * (calls - 1) - TimeSpan.FromMilliseconds(20);
        stopwatch.Elapsed.Should().BeGreaterThanOrEqualTo(minimum);
    }
}
