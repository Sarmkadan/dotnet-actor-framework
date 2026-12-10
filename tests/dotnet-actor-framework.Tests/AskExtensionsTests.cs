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
}
