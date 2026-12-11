// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetActorFramework.Configuration;
using DotNetActorFramework.Messaging;
using DotNetActorFramework.Models;
using DotNetActorFramework.Services;
using FluentAssertions;
using Xunit;

namespace DotNetActorFramework.Tests;

/// <summary>
/// Verifies that the ask pattern is bounded by its timeout for the whole operation, including the send phase.
/// </summary>
public class AskExtensionsTests
{
    /// <summary>
    /// Asking an actor whose Wait-policy mailbox is full must fault with <see cref="AskTimeoutException"/>
    /// close to the configured timeout instead of blocking until the mailbox drains.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskAsync_WithFullWaitMailbox_ThrowsAskTimeoutExceptionWithinTimeout()
    {
        // Arrange
        var options = new ActorSystemOptions();
        var mailboxes = new MailboxService(options);
        var registry = new ActorRegistry();
        var dispatcher = new MessageDispatcher(mailboxes, registry, new ActorSystem("ask-timeout-tests"));

        var recipient = new ActorRef(new ActorPath("/user/full-mailbox"), Guid.NewGuid());
        registry.Register(recipient);
        var mailbox = mailboxes.CreateMailbox(recipient.Id, capacity: 1, overflowPolicy: Enums.MailboxOverflowPolicy.Wait);
        await mailbox.EnqueueAsync(new Envelope(new ControlMessage("filler"), recipient));
        mailbox.IsFull.Should().BeTrue();

        var timeout = TimeSpan.FromMilliseconds(100);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // Act
        var act = () => dispatcher.AskAsync<ControlMessage, ControlMessage>(
            recipient,
            new ControlMessage("request"),
            timeout);

        // Assert
        await act.Should().ThrowAsync<AskTimeoutException>();
        stopwatch.Stop();
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5),
            "the ask must give up near its timeout rather than wait for the full mailbox to drain");
    }

    /// <summary>
    /// A <see cref="ResponseMessage{T}"/> whose <see cref="Message.CorrelationId"/> matches the request's
    /// <see cref="Message.MessageId"/> completes the ask with the typed payload.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskAsync_WithTypedResponseCorrelatedToRequest_CompletesWithPayload()
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");
        var ask = dispatcher.AskAsync<ControlMessage, OrderResult>(recipient, request, TimeSpan.FromSeconds(5));

        // Act
        var delivered = await dispatcher.DispatchAsync(
            new Envelope(new ResponseMessage<OrderResult>(new OrderResult("A-1"), request.MessageId), recipient));
        var result = await ask;

        // Assert
        delivered.Should().BeTrue("a reply correlated to a pending ask is consumed by the registry");
        result.Should().Be(new OrderResult("A-1"));
    }

    /// <summary>
    /// An untyped successful response whose payload matches <typeparamref name="TResponse"/> completes the ask.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskAsync_WithUntypedSuccessfulResponseOfMatchingType_CompletesWithPayload()
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");
        var ask = dispatcher.AskAsync<ControlMessage, OrderResult>(recipient, request, TimeSpan.FromSeconds(5));

        // Act
        await dispatcher.DispatchAsync(new Envelope(
            new ResponseMessage(new OrderResult("B-2"), isSuccess: true, errorMessage: null, correlationId: request.MessageId),
            recipient));
        var result = await ask;

        // Assert
        result.Should().Be(new OrderResult("B-2"));
    }

    /// <summary>
    /// A response with <c>IsSuccess = false</c> faults the ask with the reply's error message.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskAsync_WithUnsuccessfulResponse_ThrowsAskFailedExceptionWithErrorMessage()
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");
        var ask = dispatcher.AskAsync<ControlMessage, OrderResult>(recipient, request, TimeSpan.FromSeconds(5));

        // Act
        await dispatcher.DispatchAsync(new Envelope(
            new ResponseMessage(null, isSuccess: false, errorMessage: "order rejected", correlationId: request.MessageId),
            recipient));

        // Assert
        var act = () => ask;
        var exception = await act.Should().ThrowAsync<AskFailedException>();
        exception.Which.Message.Should().Be("order rejected");
        exception.Which.ExceptionType.Should().BeNull();
    }

    /// <summary>
    /// A <see cref="FailureMessage"/> faults the ask with its reason and exception type.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskAsync_WithFailureMessage_ThrowsAskFailedExceptionWithReasonAndExceptionType()
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");
        var ask = dispatcher.AskAsync<ControlMessage, OrderResult>(recipient, request, TimeSpan.FromSeconds(5));

        // Act
        await dispatcher.DispatchAsync(new Envelope(
            new FailureMessage("handler crashed") { CorrelationId = request.MessageId, ExceptionType = "System.InvalidOperationException" },
            recipient));

        // Assert
        var act = () => ask;
        var exception = await act.Should().ThrowAsync<AskFailedException>();
        exception.Which.Message.Should().Be("handler crashed");
        exception.Which.ExceptionType.Should().Be("System.InvalidOperationException");
    }

    /// <summary>
    /// A reply whose payload is not assignable to the expected response type faults the ask with <see cref="InvalidCastException"/>.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskAsync_WithPayloadOfWrongType_ThrowsInvalidCastException()
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");
        var ask = dispatcher.AskAsync<ControlMessage, OrderResult>(recipient, request, TimeSpan.FromSeconds(5));

        // Act
        await dispatcher.DispatchAsync(new Envelope(
            new ResponseMessage<Receipt>(new Receipt("R-9"), request.MessageId),
            recipient));

        // Assert
        var act = () => ask;
        await act.Should().ThrowAsync<InvalidCastException>();
    }

    /// <summary>
    /// When no reply arrives before the timeout, the ask faults with <see cref="AskTimeoutException"/>.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskAsync_WithNoReply_ThrowsAskTimeoutException()
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");

        // Act
        var act = () => dispatcher.AskAsync<ControlMessage, OrderResult>(recipient, request, TimeSpan.FromMilliseconds(50));

        // Assert
        var exception = await act.Should().ThrowAsync<AskTimeoutException>();
        exception.Which.RequestType.Should().Be(typeof(ControlMessage));
        exception.Which.Timeout.Should().Be(TimeSpan.FromMilliseconds(50));
    }

    /// <summary>
    /// Canceling the caller's token while waiting faults the ask with <see cref="OperationCanceledException"/>, not a timeout.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskAsync_WhenCallerTokenCanceled_ThrowsOperationCanceledExceptionNotAskTimeout()
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        // Act
        var act = () => dispatcher.AskAsync<ControlMessage, OrderResult>(
            recipient,
            request,
            TimeSpan.FromSeconds(5),
            cancellation.Token);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// A zero or negative timeout is rejected before the request is registered or sent.
    /// </summary>
    /// <param name="milliseconds">The non-positive timeout, in milliseconds, passed to the ask.</param>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AskAsync_WithNonPositiveTimeout_ThrowsArgumentException(int milliseconds)
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");

        // Act
        var act = () => dispatcher.AskAsync<ControlMessage, OrderResult>(
            recipient,
            request,
            TimeSpan.FromMilliseconds(milliseconds));

        // Assert
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("timeout");
    }

    /// <summary>
    /// Asking with a message whose id is still pending throws <see cref="InvalidOperationException"/>
    /// and leaves the original ask pending.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskAsync_WithMessageIdAlreadyPending_ThrowsInvalidOperationException()
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");
        var first = dispatcher.AskAsync<ControlMessage, OrderResult>(recipient, request, TimeSpan.FromSeconds(5));

        // Act
        var duplicate = () => dispatcher.AskAsync<ControlMessage, OrderResult>(recipient, request, TimeSpan.FromSeconds(5));

        // Assert
        await duplicate.Should().ThrowAsync<InvalidOperationException>();

        await dispatcher.DispatchAsync(new Envelope(
            new ResponseMessage<OrderResult>(new OrderResult("first"), request.MessageId),
            recipient));
        (await first).Should().Be(new OrderResult("first"));
    }

    /// <summary>
    /// After an ask times out, a late reply with its correlation id is not claimed by the registry.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskRegistry_LateReplyAfterTimeout_IsNotCompleted()
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");
        var act = () => dispatcher.AskAsync<ControlMessage, OrderResult>(recipient, request, TimeSpan.FromMilliseconds(50));
        await act.Should().ThrowAsync<AskTimeoutException>();

        // Act
        var late = new ResponseMessage<OrderResult>(new OrderResult("late"), request.MessageId);

        // Assert
        AskRegistry.TryComplete(late).Should().BeFalse();
    }

    /// <summary>
    /// After an ask completes, a duplicate reply with its correlation id is not claimed by the registry.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task AskRegistry_DuplicateReplyAfterCompletion_IsNotCompleted()
    {
        // Arrange
        var (dispatcher, recipient) = CreateAskTarget();
        var request = new ControlMessage("request");
        var ask = dispatcher.AskAsync<ControlMessage, OrderResult>(recipient, request, TimeSpan.FromSeconds(5));
        await dispatcher.DispatchAsync(new Envelope(
            new ResponseMessage<OrderResult>(new OrderResult("first"), request.MessageId),
            recipient));
        await ask;

        // Act
        var duplicate = new ResponseMessage<OrderResult>(new OrderResult("second"), request.MessageId);

        // Assert
        AskRegistry.TryComplete(duplicate).Should().BeFalse();
    }

    private static (MessageDispatcher Dispatcher, ActorRef Recipient) CreateAskTarget()
    {
        var mailboxes = new MailboxService(new ActorSystemOptions());
        var registry = new ActorRegistry();
        var dispatcher = new MessageDispatcher(mailboxes, registry, new ActorSystem("ask-tests"));

        var recipient = new ActorRef(new ActorPath("/user/ask-target"), Guid.NewGuid());
        registry.Register(recipient);
        mailboxes.CreateMailbox(recipient.Id, capacity: 16);

        return (dispatcher, recipient);
    }

    private sealed record OrderResult(string OrderId);

    private sealed record Receipt(string Code);
}
