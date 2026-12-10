// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetActorFramework.Configuration;
using DotNetActorFramework.Models;
using DotNetActorFramework.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DotNetActorFramework.Tests;

/// <summary>
/// Tests for <see cref="MailboxService"/> logger wiring into the mailboxes it creates.
/// </summary>
public class MailboxServiceTests
{
    /// <summary>
    /// Verifies that a mailbox created through a logger factory reports high watermark warnings to the factory's logger.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_AboveWatermarkWithLoggerFactory_ShouldLogWarning()
    {
        // Arrange
        var factory = new CapturingLoggerFactory();
        var options = new ActorSystemOptions { DefaultMailboxCapacity = 10 };
        var service = new MailboxService(options, null, factory);
        var actorId = Guid.NewGuid();
        service.CreateMailbox(actorId, capacity: 10);

        // Act - fill the mailbox completely, well past the 80% watermark
        for (int i = 0; i < 10; i++)
        {
            await service.EnqueueAsync(actorId, new Envelope(new ControlMessage("test-command"), CreateActorRef()));
        }

        // Assert
        factory.Warnings.Should().ContainSingle()
            .Which.Should().Contain("high watermark");
    }

    /// <summary>
    /// Verifies that a mailbox created without a logger factory still works and writes nothing to any logger.
    /// </summary>
    /// <returns>A Task representing the asynchronous test execution.</returns>
    [Fact]
    public async Task EnqueueAsync_AboveWatermarkWithoutLoggerFactory_ShouldNotThrow()
    {
        // Arrange
        var service = new MailboxService(new ActorSystemOptions { DefaultMailboxCapacity = 10 });
        var actorId = Guid.NewGuid();
        service.CreateMailbox(actorId, capacity: 10);

        // Act
        Func<Task> act = async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                await service.EnqueueAsync(actorId, new Envelope(new ControlMessage("test-command"), CreateActorRef()));
            }
        };

        // Assert
        await act.Should().NotThrowAsync();
    }

    /// <summary>
    /// Creates an actor reference for a test envelope.
    /// </summary>
    /// <returns>A new actor reference with a random actor ID.</returns>
    private static ActorRef CreateActorRef() =>
        new(new ActorPath("/user/test-actor"), Guid.NewGuid());

    /// <summary>
    /// Logger factory that records warning-level entries from every logger it creates.
    /// </summary>
    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        private readonly object _gate = new();
        private readonly List<string> _warnings = new();

        /// <summary>
        /// Gets the formatted messages of all warning-level entries recorded so far.
        /// </summary>
        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_gate)
                {
                    return _warnings.ToList();
                }
            }
        }

        /// <inheritdoc />
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        /// <inheritdoc />
        public void AddProvider(ILoggerProvider provider)
        {
        }

        /// <inheritdoc />
        public void Dispose()
        {
        }

        /// <summary>
        /// Appends a warning-level message to the recorded list.
        /// </summary>
        /// <param name="message">The formatted message to record.</param>
        private void Record(string message)
        {
            lock (_gate)
            {
                _warnings.Add(message);
            }
        }

        /// <summary>
        /// Logger that forwards warning-level entries to its owning factory.
        /// </summary>
        private sealed class CapturingLogger : ILogger
        {
            private readonly CapturingLoggerFactory _owner;

            /// <summary>
            /// Initializes a new instance of the <see cref="CapturingLogger"/> class.
            /// </summary>
            /// <param name="owner">The factory that records the warnings.</param>
            public CapturingLogger(CapturingLoggerFactory owner)
            {
                _owner = owner;
            }

            /// <inheritdoc />
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            /// <inheritdoc />
            public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

            /// <inheritdoc />
            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    _owner.Record(formatter(state, exception));
                }
            }
        }
    }
}
