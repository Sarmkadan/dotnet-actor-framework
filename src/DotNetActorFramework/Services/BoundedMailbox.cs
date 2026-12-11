// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Threading.Channels;
using DotNetActorFramework.Enums;
using DotNetActorFramework.Exceptions;
using DotNetActorFramework.Models;
using Microsoft.Extensions.Logging;

namespace DotNetActorFramework.Services;

/// <summary>
/// A bounded mailbox implementation that uses Channel&lt;T&gt; with configurable overflow policies.
/// This mailbox provides backpressure capabilities to prevent out-of-memory situations when
/// producers outpace consumers.
/// </summary>
public class BoundedMailbox : IMailbox
{
    /// <summary>The default percentage at which high-watermark warnings begin.</summary>
    private const int DefaultHighWatermarkThreshold = 80;

    /// <summary>The minimum valid high-watermark percentage.</summary>
    private const int MinThresholdPercent = 0;

    /// <summary>The maximum valid high-watermark percentage.</summary>
    private const int MaxThresholdPercent = 100;

    /// <summary>The divisor used to convert between percentages and load factors.</summary>
    private const double PercentageDivisor = 100.0;

    /// <summary>The minimum number of messages a bounded mailbox can hold.</summary>
    private const int MinimumCapacity = 1;

    /// <summary>The message count of an empty mailbox.</summary>
    private const int EmptyMailboxSize = 0;

    private readonly Channel<Envelope> _channel;
    private readonly MailboxOverflowPolicy _overflowPolicy;
    private readonly int _capacity;
    private readonly int _highWatermarkThreshold;
    private readonly ILogger<BoundedMailbox>? _logger;
    private int _droppedMessageCount;
    private int _highWatermarkWarned; // 1 while a warning is outstanding; set/cleared with Interlocked
    private bool _disposed;

    /// <summary>
    /// Gets the unique identifier of the actor this mailbox belongs to.
    /// </summary>
    public Guid ActorId { get; }

    /// <summary>
    /// Gets the maximum capacity of this mailbox.
    /// </summary>
    public int Capacity => _capacity;

    /// <summary>
    /// Gets the overflow policy that determines behavior when the mailbox is full.
    /// </summary>
    public MailboxOverflowPolicy OverflowPolicy => _overflowPolicy;

    /// <summary>
    /// Gets the high watermark warning threshold as a percentage (0-100).
    /// When the load factor exceeds this threshold, a warning is logged once until it drops below.
    /// </summary>
    public int HighWatermarkWarningThreshold => _highWatermarkThreshold;

    /// <summary>
    /// Gets a value indicating whether the mailbox is full.
    /// </summary>
    public bool IsFull => GetSize() >= _capacity;

    /// <summary>
    /// Gets the number of messages that have been dropped due to overflow.
    /// </summary>
    public int DroppedMessageCount => _droppedMessageCount;

    /// <summary>
    /// Initializes a new instance of the <see cref="BoundedMailbox"/> class.
    /// </summary>
    /// <param name="actorId">The unique identifier of the actor.</param>
    /// <param name="capacity">The maximum number of messages the mailbox can hold.</param>
    /// <param name="overflowPolicy">The policy to apply when the mailbox is full.</param>
    /// <param name="highWatermarkThreshold">The percentage (0-100) at which to log a warning when exceeded.</param>
    /// <param name="logger">Optional logger for diagnostics.</param>
    /// <exception cref="ArgumentException">Thrown if actorId is empty, capacity is not positive, or overflowPolicy is invalid.</exception>
    public BoundedMailbox(
        Guid actorId,
        int capacity,
        MailboxOverflowPolicy overflowPolicy = MailboxOverflowPolicy.DropNewest,
        int highWatermarkThreshold = DefaultHighWatermarkThreshold,
        ILogger<BoundedMailbox>? logger = null)
    {
        if (actorId == Guid.Empty)
            throw new ArgumentException("Actor ID cannot be empty.", nameof(actorId));

        if (capacity < MinimumCapacity)
            throw new MailboxConfigurationException("Mailbox capacity must be greater than zero.");

        if (highWatermarkThreshold < MinThresholdPercent || highWatermarkThreshold > MaxThresholdPercent)
            throw new MailboxConfigurationException(
                $"High watermark threshold must be between {MinThresholdPercent} and {MaxThresholdPercent}.");

        ActorId = actorId;
        _capacity = capacity;
        _overflowPolicy = overflowPolicy;
        _highWatermarkThreshold = highWatermarkThreshold;
        _logger = logger;

        // Create bounded channel with the specified overflow policy
        // Note: Fail policy is handled manually in EnqueueAsync to throw MailboxFullException
        // instead of using the channel's Wait mode which would block indefinitely
        var boundedChannelOptions = new BoundedChannelOptions(capacity)
        {
            FullMode = overflowPolicy switch
            {
                MailboxOverflowPolicy.DropNewest => BoundedChannelFullMode.DropNewest,
                MailboxOverflowPolicy.DropOldest => BoundedChannelFullMode.DropOldest,
                MailboxOverflowPolicy.Fail => BoundedChannelFullMode.Wait, // TryWrite returns false when full
                MailboxOverflowPolicy.Wait => BoundedChannelFullMode.Wait,
                _ => BoundedChannelFullMode.DropNewest // Default to DropNewest for unknown policies
            }
        };

        // itemDropped fires for every message evicted by DropOldest/DropNewest, so overflow drops are counted
        _channel = Channel.CreateBounded<Envelope>(boundedChannelOptions, OnItemDropped);
    }

    /// <summary>
    /// Records a message evicted by the channel's overflow policy.
    /// </summary>
    /// <param name="envelope">The envelope that was evicted from the mailbox.</param>
    private void OnItemDropped(Envelope envelope)
    {
        Interlocked.Increment(ref _droppedMessageCount);
        _logger?.LogDebug(
            "Dropped message {EnvelopeId} from mailbox for actor {ActorId} due to overflow policy {OverflowPolicy}",
            envelope.EnvelopeId,
            ActorId,
            _overflowPolicy);
    }

    /// <summary>
    /// Enqueues a message into this mailbox.
    /// </summary>
    /// <param name="envelope">The message envelope to enqueue.</param>
    /// <returns>
    /// A task that represents the asynchronous enqueue operation.
    /// Returns true if the message was successfully enqueued, false if it was dropped.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown if envelope is null.</exception>
    /// <exception cref="MailboxFullException">Thrown if the Fail policy is used and the mailbox is full.</exception>
    public async Task<bool> EnqueueAsync(Envelope envelope)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(BoundedMailbox));

        ArgumentNullException.ThrowIfNull(envelope);

        try
        {
            // For Fail policy, use TryWrite to atomically check capacity and enqueue
            if (_overflowPolicy == MailboxOverflowPolicy.Fail)
            {
                if (!_channel.Writer.TryWrite(envelope))
                {
                    throw new MailboxFullException(
                        ActorId,
                        _capacity,
                        GetSize(),
                        $"Mailbox is full for actor {ActorId} with Fail policy. Capacity: {_capacity}, Current: {GetSize()}");
                }
            }
            else
            {
                await _channel.Writer.WriteAsync(envelope);
            }

            // Warn once per crossing of the high watermark threshold; re-armed in DequeueAsync
            var currentLoadFactor = GetLoadFactor();
            if (currentLoadFactor >= _highWatermarkThreshold / PercentageDivisor && GetSize() > EmptyMailboxSize
                && Interlocked.CompareExchange(ref _highWatermarkWarned, 1, 0) == 0)
            {
                _logger?.LogWarning(
                    "Mailbox for actor {ActorId} has reached high watermark: {CurrentLoadPercent}% full (threshold: {Threshold}%)",
                    ActorId,
                    (int)(currentLoadFactor * PercentageDivisor),
                    _highWatermarkThreshold);
            }

            return true;
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(BoundedMailbox), "Mailbox has been disposed.");
        }
        catch (MailboxFullException)
        {
            throw; // Re-throw MailboxFullException for Fail policy
        }
        catch (Exception ex) when (ex is not MailboxFullException)
        {
            Interlocked.Increment(ref _droppedMessageCount);
            _logger?.LogError(ex, "Failed to enqueue message to mailbox for actor {ActorId}", ActorId);
            return false;
        }
    }

    /// <summary>
    /// Dequeues the next message from this mailbox.
    /// </summary>
    /// <returns>
    /// A task that represents the asynchronous dequeue operation.
    /// Returns the dequeued envelope, or null if the mailbox is empty.
    /// </returns>
    public async Task<Envelope?> DequeueAsync()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(BoundedMailbox));

        try
        {
            if (_channel.Reader.TryRead(out var envelope))
            {
                // Re-arm the high watermark warning once load has dropped below threshold
                var currentLoadFactor = GetLoadFactor();
                if (currentLoadFactor < _highWatermarkThreshold / PercentageDivisor)
                {
                    Interlocked.Exchange(ref _highWatermarkWarned, 0);
                }

                return envelope;
            }

            return null;
        }
        catch (ChannelClosedException)
        {
            throw new ObjectDisposedException(nameof(BoundedMailbox), "Mailbox has been disposed.");
        }
    }

    /// <summary>
    /// Gets the number of messages currently in this mailbox.
    /// </summary>
    /// <returns>The number of messages in the mailbox.</returns>
    public int GetSize() => _channel.Reader.Count;

    /// <summary>
    /// Gets the load factor of this mailbox as a value between 0 and 1.
    /// </summary>
    /// <returns>The load factor (0 = empty, 1 = full).</returns>
    public double GetLoadFactor() => (double)GetSize() / _capacity;

    /// <summary>
    /// Disposes the mailbox and releases all resources.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes the managed resources used by the mailbox.
    /// </summary>
    /// <param name="disposing">True if called from Dispose, false if called from finalizer.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _channel.Writer.Complete();
                _channel.Reader.TryRead(out _); // Drain the channel
            }

            _disposed = true;
        }
    }

    /// <summary>
    /// Finalizer to ensure resources are released if Dispose is not called.
    /// </summary>
    ~BoundedMailbox()
    {
        Dispose(false);
    }
}

/// <summary>
/// A priority-based bounded mailbox with configurable overflow policies.
/// Messages with a higher <see cref="Message.Priority"/> are dequeued first; messages with equal priority
/// are dequeued in arrival order.
/// </summary>
public class BoundedPriorityMailbox : IMailbox
{
    /// <summary>The default percentage at which high-watermark warnings begin.</summary>
    private const int DefaultHighWatermarkThreshold = 80;

    /// <summary>The minimum valid high-watermark percentage.</summary>
    private const int MinThresholdPercent = 0;

    /// <summary>The maximum valid high-watermark percentage.</summary>
    private const int MaxThresholdPercent = 100;

    /// <summary>The divisor used to convert between percentages and load factors.</summary>
    private const double PercentageDivisor = 100.0;

    /// <summary>The minimum number of messages a bounded mailbox can hold.</summary>
    private const int MinimumCapacity = 1;

    /// <summary>The message count of an empty mailbox.</summary>
    private const int EmptyMailboxSize = 0;

    /// <summary>
    /// Orders queued messages by descending priority, then by ascending arrival sequence (FIFO within a priority).
    /// </summary>
    private static readonly IComparer<(int Priority, long Sequence)> DequeueOrder =
        Comparer<(int Priority, long Sequence)>.Create(static (a, b) =>
            a.Priority != b.Priority ? b.Priority.CompareTo(a.Priority) : a.Sequence.CompareTo(b.Sequence));

    private readonly object _sync = new();
    private readonly MailboxOverflowPolicy _overflowPolicy;
    private readonly int _capacity;
    private readonly int _highWatermarkThreshold;
    private readonly ILogger<BoundedPriorityMailbox>? _logger;
    private readonly SemaphoreSlim _freeSlots;
    private readonly CancellationTokenSource _disposeCts = new();
    private PriorityQueue<Envelope, (int Priority, long Sequence)> _queue = new(DequeueOrder);
    private long _nextSequence;
    private int _droppedMessageCount;
    private bool _disposed;

    /// <summary>
    /// Gets the unique identifier of the actor this mailbox belongs to.
    /// </summary>
    public Guid ActorId { get; }

    /// <summary>
    /// Gets the maximum capacity of this mailbox.
    /// </summary>
    public int Capacity => _capacity;

    /// <summary>
    /// Gets the overflow policy that determines behavior when the mailbox is full.
    /// </summary>
    public MailboxOverflowPolicy OverflowPolicy => _overflowPolicy;

    /// <summary>
    /// Gets the high watermark warning threshold as a percentage (0-100).
    /// </summary>
    public int HighWatermarkWarningThreshold => _highWatermarkThreshold;

    /// <summary>
    /// Gets a value indicating whether the mailbox is full.
    /// </summary>
    public bool IsFull => GetSize() >= _capacity;

    /// <summary>
    /// Gets the number of messages that have been dropped due to overflow.
    /// </summary>
    public int DroppedMessageCount => Volatile.Read(ref _droppedMessageCount);

    /// <summary>
    /// Initializes a new instance of the <see cref="BoundedPriorityMailbox"/> class.
    /// </summary>
    /// <param name="actorId">The unique identifier of the actor.</param>
    /// <param name="capacity">The maximum number of messages the mailbox can hold.</param>
    /// <param name="overflowPolicy">The policy to apply when the mailbox is full.</param>
    /// <param name="highWatermarkThreshold">The percentage (0-100) at which to log a warning when exceeded.</param>
    /// <param name="logger">Optional logger for diagnostics.</param>
    /// <exception cref="ArgumentException">Thrown if actorId is empty, capacity is not positive, or overflowPolicy is invalid.</exception>
    public BoundedPriorityMailbox(
        Guid actorId,
        int capacity,
        MailboxOverflowPolicy overflowPolicy = MailboxOverflowPolicy.DropNewest,
        int highWatermarkThreshold = DefaultHighWatermarkThreshold,
        ILogger<BoundedPriorityMailbox>? logger = null)
    {
        if (actorId == Guid.Empty)
            throw new ArgumentException("Actor ID cannot be empty.", nameof(actorId));

        if (capacity < MinimumCapacity)
            throw new MailboxConfigurationException("Mailbox capacity must be greater than zero.");

        if (highWatermarkThreshold < MinThresholdPercent || highWatermarkThreshold > MaxThresholdPercent)
            throw new MailboxConfigurationException(
                $"High watermark threshold must be between {MinThresholdPercent} and {MaxThresholdPercent}.");

        ActorId = actorId;
        _capacity = capacity;
        _overflowPolicy = overflowPolicy;
        _highWatermarkThreshold = highWatermarkThreshold;
        _logger = logger;

        // One slot per message; only the Wait policy blocks on it, and every removal returns a slot
        _freeSlots = new SemaphoreSlim(capacity, capacity);
    }

    /// <summary>
    /// Enqueues a message into this priority mailbox.
    /// </summary>
    /// <param name="envelope">The message envelope to enqueue.</param>
    /// <returns>
    /// A task that represents the asynchronous enqueue operation.
    /// Returns true if the message was successfully enqueued, false if it was dropped.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown if envelope is null.</exception>
    /// <exception cref="MailboxFullException">Thrown if the Fail policy is used and the mailbox is full.</exception>
    public async Task<bool> EnqueueAsync(Envelope envelope)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(BoundedPriorityMailbox));

        ArgumentNullException.ThrowIfNull(envelope);

        try
        {
            if (_overflowPolicy == MailboxOverflowPolicy.Wait)
            {
                await WaitForFreeSlotAsync();
            }

            bool accepted;
            int size;
            lock (_sync)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(BoundedPriorityMailbox), "Mailbox has been disposed.");

                accepted = true;
                if (_queue.Count >= _capacity)
                {
                    switch (_overflowPolicy)
                    {
                        case MailboxOverflowPolicy.Fail:
                            throw new MailboxFullException(
                                ActorId,
                                _capacity,
                                _queue.Count,
                                $"Mailbox is full for actor {ActorId} with Fail policy. Capacity: {_capacity}, Current: {_queue.Count}");

                        case MailboxOverflowPolicy.DropOldest:
                            EvictOldestLowestPriority();
                            break;

                        default:
                            // DropNewest (and unknown policies): reject the incoming message
                            // Wait never reaches here because it holds a free slot
                            Interlocked.Increment(ref _droppedMessageCount);
                            accepted = false;
                            break;
                    }
                }

                if (accepted)
                {
                    _queue.Enqueue(envelope, (envelope.Message.Priority, _nextSequence++));
                }

                size = _queue.Count;
            }

            if (!accepted)
                return false;

            // Check if we've crossed the high watermark threshold and issue warning if needed
            var currentLoadFactor = (double)size / _capacity;
            if (currentLoadFactor >= _highWatermarkThreshold / PercentageDivisor && size > EmptyMailboxSize)
            {
                _logger?.LogWarning(
                    "Priority mailbox for actor {ActorId} has reached high watermark: {CurrentLoadPercent}% full (threshold: {Threshold}%)",
                    ActorId,
                    (int)(currentLoadFactor * PercentageDivisor),
                    _highWatermarkThreshold);
            }

            return true;
        }
        catch (MailboxFullException)
        {
            throw; // Re-throw MailboxFullException for Fail policy
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _droppedMessageCount);
            _logger?.LogError(ex, "Failed to enqueue message to priority mailbox for actor {ActorId}", ActorId);
            return false;
        }
    }

    /// <summary>
    /// Dequeues the next message from this priority mailbox.
    /// </summary>
    /// <returns>
    /// A task that represents the asynchronous dequeue operation.
    /// Returns the highest-priority envelope (oldest first among equal priorities), or null if the mailbox is empty.
    /// </returns>
    public async Task<Envelope?> DequeueAsync()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(BoundedPriorityMailbox));

        Envelope? envelope = null;
        lock (_sync)
        {
            if (_queue.Count > 0)
            {
                envelope = _queue.Dequeue();
            }
        }

        if (envelope != null && _overflowPolicy == MailboxOverflowPolicy.Wait)
        {
            _freeSlots.Release();
        }

        return envelope;
    }

    /// <summary>
    /// Gets the number of messages currently in this priority mailbox.
    /// </summary>
    /// <returns>The number of messages in the mailbox.</returns>
    public int GetSize()
    {
        lock (_sync)
        {
            return _queue.Count;
        }
    }

    /// <summary>
    /// Gets the load factor of this priority mailbox as a value between 0 and 1.
    /// </summary>
    /// <returns>The load factor (0 = empty, 1 = full).</returns>
    public double GetLoadFactor() => (double)GetSize() / _capacity;

    /// <summary>
    /// Waits until a slot is free so that a message can be accepted under the Wait policy.
    /// </summary>
    /// <returns>A task that completes once a slot has been reserved.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the mailbox is disposed while waiting.</exception>
    private async Task WaitForFreeSlotAsync()
    {
        try
        {
            await _freeSlots.WaitAsync(_disposeCts.Token);
        }
        catch (OperationCanceledException)
        {
            throw new ObjectDisposedException(nameof(BoundedPriorityMailbox), "Mailbox has been disposed.");
        }
    }

    /// <summary>
    /// Removes the oldest message among those with the lowest priority. Must be called while holding <c>_sync</c>
    /// on a full mailbox.
    /// </summary>
    private void EvictOldestLowestPriority()
    {
        var victim = default((int Priority, long Sequence));
        var found = false;
        foreach (var item in _queue.UnorderedItems)
        {
            var key = item.Priority;
            if (!found || key.Priority < victim.Priority
                || (key.Priority == victim.Priority && key.Sequence < victim.Sequence))
            {
                victim = key;
                found = true;
            }
        }

        // PriorityQueue has no removal, so rebuild the heap without the evicted entry
        var survivors = _queue.UnorderedItems
            .Where(item => item.Priority.Sequence != victim.Sequence)
            .ToList();
        _queue = new PriorityQueue<Envelope, (int Priority, long Sequence)>(survivors, DequeueOrder);
        Interlocked.Increment(ref _droppedMessageCount);
    }

    /// <summary>
    /// Disposes the mailbox and releases all resources.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes the managed resources used by the mailbox. Discards queued messages and wakes producers
    /// blocked by the Wait policy, which then throw <see cref="ObjectDisposedException"/>.
    /// </summary>
    /// <param name="disposing">True if called from Dispose, false if called from finalizer.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                lock (_sync)
                {
                    _disposed = true;
                    _queue.Clear();
                }

                _disposeCts.Cancel();
            }

            _disposed = true;
        }
    }

    /// <summary>
    /// Finalizer to ensure resources are released if Dispose is not called.
    /// </summary>
    ~BoundedPriorityMailbox()
    {
        Dispose(false);
    }
}
