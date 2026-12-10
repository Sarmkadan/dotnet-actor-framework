// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Security.Cryptography;
using System.Text;
using DotNetActorFramework.Models;

namespace DotNetActorFramework.Middleware;

/// <summary>
/// Middleware for authenticating message senders.
/// Validates that messages come from authorized sources before passing them to subsequent
/// middleware or the target actor.
/// </summary>
/// <remarks>
/// <para>
/// Authentication is delegated to the <see cref="IAuthenticationProvider"/> supplied
/// at construction time. Built-in providers include:
/// <list type="bullet">
///   <item><see cref="TokenAuthenticationProvider"/> – validates sender-to-token mappings.</item>
///   <item><see cref="WhitelistAuthenticationProvider"/> – allows only explicitly listed senders.</item>
///   <item><see cref="NoOpAuthenticationProvider"/> – allows all senders (testing/development).</item>
/// </list>
/// </para>
/// <para>
/// The sender identity passed to the provider is the sender's full <see cref="ActorPath.Path"/>
/// (for example <c>/user/admin</c>), not its leaf name. Providers must therefore be configured
/// with full paths; actors that share a leaf name under different parents are distinct senders.
/// </para>
/// <para>
/// When authentication fails or the sender identity is absent, <see cref="InvokeAsync"/>
/// returns <c>false</c> and the pipeline is short-circuited — <c>next</c> is not called.
/// </para>
/// </remarks>
public class AuthenticationMiddleware : IActorMiddleware
{
    /// <summary>
    /// Gets the display name of this middleware.
    /// </summary>
    public string Name => "AuthenticationMiddleware";

    /// <summary>
    /// Gets the execution order of this middleware; lower values run earlier in the pipeline.
    /// </summary>
    public int Order => 10; // Run early in the pipeline

    private readonly IAuthenticationProvider _authProvider;

    /// <summary>
    /// Initializes a new instance of <see cref="AuthenticationMiddleware"/>.
    /// </summary>
    /// <param name="authProvider">The provider used to authenticate sender identities.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="authProvider"/> is <c>null</c>.</exception>
    public AuthenticationMiddleware(IAuthenticationProvider authProvider)
    {
        _authProvider = authProvider ?? throw new ArgumentNullException(nameof(authProvider));
    }

    /// <summary>
    /// Throws when a sender identifier is not an absolute actor path. Sender identities are full
    /// paths (<see cref="ActorPath.Path"/>), so a bare leaf name could never match a real sender.
    /// </summary>
    internal static void ValidateSenderPath(string senderId, string paramName)
    {
        if (string.IsNullOrEmpty(senderId) || senderId[0] != '/')
            throw new ArgumentException(
                "Sender must be a full actor path such as \"/user/name\"; bare names are not supported.", paramName);
    }

    /// <summary>
    /// Authenticates the envelope's sender before forwarding to the next pipeline stage.
    /// Returns <c>false</c> without calling <paramref name="next"/> when the sender is
    /// absent or authentication fails.
    /// </summary>
    /// <param name="envelope">The envelope to authenticate.</param>
    /// <param name="next">The next stage of the pipeline, invoked only on success.</param>
    /// <returns><c>true</c> when the sender is authenticated; <c>false</c> otherwise.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="envelope"/> is <c>null</c>.</exception>
    public async Task<bool> InvokeAsync(Envelope envelope, Func<Envelope, Task> next)
    {
        if (envelope == null)
            throw new ArgumentNullException(nameof(envelope));

        // Check if sender is authenticated
        var senderId = envelope.Sender?.Path.ToString();
        if (string.IsNullOrEmpty(senderId))
            return false; // No sender info

        var isAuthenticated = await _authProvider.AuthenticateAsync(senderId);
        if (!isAuthenticated)
            return false; // Authentication failed

        await next(envelope);
        return true;
    }
}

/// <summary>
/// Interface for authentication providers.
/// </summary>
public interface IAuthenticationProvider
{
    /// <summary>
    /// Authenticates a sender ID.
    /// </summary>
    Task<bool> AuthenticateAsync(string senderId);

    /// <summary>
    /// Validates an authentication token.
    /// </summary>
    Task<bool> ValidateTokenAsync(string token);
}

/// <summary>
/// Simple token-based authentication provider.
/// </summary>
public class TokenAuthenticationProvider : IAuthenticationProvider
{
    private readonly byte[][] _validTokens;
    private readonly Dictionary<string, string> _senderTokens = [];
    private readonly object _lockObject = new();

    /// <summary>
    /// Initializes a new instance of <see cref="TokenAuthenticationProvider"/> with the set of valid tokens.
    /// </summary>
    /// <param name="validTokens">The tokens considered valid. At least one must be provided.</param>
    /// <exception cref="ArgumentException">Thrown when no tokens are provided.</exception>
    public TokenAuthenticationProvider(params string[] validTokens)
    {
        if (validTokens == null || validTokens.Length == 0)
            throw new ArgumentException("At least one valid token must be provided.", nameof(validTokens));

        _validTokens = validTokens
            .Where(token => !string.IsNullOrWhiteSpace(token))
            .Select(token => Encoding.UTF8.GetBytes(token))
            .ToArray();
    }

    /// <summary>
    /// Registers a sender with an authentication token.
    /// </summary>
    /// <param name="senderId">The full actor path of the sender, for example <c>/user/admin</c>.
    /// Bare names such as <c>admin</c> are rejected because they do not match any message sender.</param>
    /// <param name="token">The token the sender presents; it must be one of the valid tokens.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="senderId"/> or <paramref name="token"/> is empty,
    /// or when <paramref name="senderId"/> is not an absolute actor path.</exception>
    public void RegisterSender(string senderId, string token)
    {
        if (string.IsNullOrWhiteSpace(senderId) || string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Sender ID and token cannot be empty.");

        AuthenticationMiddleware.ValidateSenderPath(senderId, nameof(senderId));

        lock (_lockObject)
        {
            _senderTokens[senderId] = token;
        }
    }

    /// <summary>
    /// Authenticates a sender by checking that its registered token is still valid.
    /// </summary>
    /// <param name="senderId">The sender identifier to authenticate.</param>
    /// <returns><c>true</c> when the sender has a registered, valid token; <c>false</c> otherwise.</returns>
    public Task<bool> AuthenticateAsync(string senderId)
    {
        if (string.IsNullOrWhiteSpace(senderId))
            return Task.FromResult(false);

        lock (_lockObject)
        {
            if (_senderTokens.TryGetValue(senderId, out var token))
                return Task.FromResult(IsValidToken(token));
        }

        return Task.FromResult(false);
    }

    /// <summary>
    /// Checks whether the given token is among the configured valid tokens.
    /// </summary>
    /// <param name="token">The token to validate.</param>
    /// <returns><c>true</c> when the token is valid; <c>false</c> otherwise.</returns>
    public Task<bool> ValidateTokenAsync(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return Task.FromResult(false);

        return Task.FromResult(IsValidToken(token));
    }

    /// <summary>
    /// Compares the token against every valid token in constant time over its UTF-8 bytes.
    /// </summary>
    private bool IsValidToken(string token)
    {
        var candidate = Encoding.UTF8.GetBytes(token);
        var matched = false;
        foreach (var valid in _validTokens)
            matched |= CryptographicOperations.FixedTimeEquals(candidate, valid);

        return matched;
    }
}

/// <summary>
/// Whitelist-based authentication provider.
/// Only allows messages from whitelisted senders.
/// </summary>
public class WhitelistAuthenticationProvider : IAuthenticationProvider
{
    private readonly HashSet<string> _whitelist;
    private readonly object _lockObject = new();

    /// <summary>
    /// Initializes a new instance of <see cref="WhitelistAuthenticationProvider"/> with the allowed senders.
    /// </summary>
    /// <param name="allowedSenders">The full actor paths to allow, for example <c>/user/admin</c>.
    /// Bare names are rejected. At least one must be provided.</param>
    /// <exception cref="ArgumentException">Thrown when no senders are provided, or when any entry is not an absolute actor path.</exception>
    public WhitelistAuthenticationProvider(params string[] allowedSenders)
    {
        if (allowedSenders == null || allowedSenders.Length == 0)
            throw new ArgumentException("At least one allowed sender must be provided.", nameof(allowedSenders));

        foreach (var senderId in allowedSenders)
            AuthenticationMiddleware.ValidateSenderPath(senderId, nameof(allowedSenders));

        _whitelist = new HashSet<string>(allowedSenders);
    }

    /// <summary>
    /// Adds a sender to the whitelist.
    /// </summary>
    /// <param name="senderId">The full actor path of the sender, for example <c>/user/admin</c>.
    /// Bare names such as <c>admin</c> are rejected because they do not match any message sender.</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="senderId"/> is empty or not an absolute actor path.</exception>
    public void AddSender(string senderId)
    {
        if (string.IsNullOrWhiteSpace(senderId))
            throw new ArgumentException("Sender ID cannot be empty.", nameof(senderId));

        AuthenticationMiddleware.ValidateSenderPath(senderId, nameof(senderId));

        lock (_lockObject)
        {
            _whitelist.Add(senderId);
        }
    }

    /// <summary>
    /// Removes a sender from the whitelist.
    /// </summary>
    public void RemoveSender(string senderId)
    {
        lock (_lockObject)
        {
            _whitelist.Remove(senderId);
        }
    }

    /// <summary>
    /// Authenticates a sender by checking whether it is on the whitelist.
    /// </summary>
    /// <param name="senderId">The sender identifier to authenticate.</param>
    /// <returns><c>true</c> when the sender is whitelisted; <c>false</c> otherwise.</returns>
    public Task<bool> AuthenticateAsync(string senderId)
    {
        if (string.IsNullOrWhiteSpace(senderId))
            return Task.FromResult(false);

        lock (_lockObject)
        {
            return Task.FromResult(_whitelist.Contains(senderId));
        }
    }

    /// <summary>
    /// Always returns <c>false</c>; token validation is not used by this provider.
    /// </summary>
    /// <param name="token">The token to validate (ignored).</param>
    /// <returns>Always <c>false</c>.</returns>
    public Task<bool> ValidateTokenAsync(string token)
    {
        // Not used by whitelist provider
        return Task.FromResult(false);
    }
}

/// <summary>
/// No-op authentication provider that allows all messages.
/// Useful for testing and development environments.
/// </summary>
public class NoOpAuthenticationProvider : IAuthenticationProvider
{
    /// <summary>
    /// Always succeeds, regardless of the sender identifier.
    /// </summary>
    /// <param name="senderId">The sender identifier (ignored).</param>
    /// <returns>Always <c>true</c>.</returns>
    public Task<bool> AuthenticateAsync(string senderId)
    {
        return Task.FromResult(true);
    }

    /// <summary>
    /// Always succeeds, regardless of the token.
    /// </summary>
    /// <param name="token">The token to validate (ignored).</param>
    /// <returns>Always <c>true</c>.</returns>
    public Task<bool> ValidateTokenAsync(string token)
    {
        return Task.FromResult(true);
    }
}
