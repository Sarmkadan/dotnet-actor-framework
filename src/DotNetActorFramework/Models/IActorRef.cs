// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetActorFramework.Models;

namespace DotNetActorFramework.Models;

/// <summary>
/// Represents a reference to an actor.
/// </summary>
public interface IActorRef
{
    /// <summary>
    /// Gets the path of the actor.
    /// </summary>
    ActorPath Path { get; }

    /// <summary>
    /// Sends a message to the actor asynchronously.
    /// </summary>
    /// <param name="message">The message to send.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    Task TellAsync(Message message, CancellationToken cancellationToken = default);
}
