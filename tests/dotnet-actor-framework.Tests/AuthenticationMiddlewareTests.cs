using DotNetActorFramework.Middleware;
using DotNetActorFramework.Models;
using FluentAssertions;
using System;
using System.Threading.Tasks;
using Xunit;

namespace DotNetActorFramework.Tests;

public class AuthenticationMiddlewareTests
{
    private const string ValidToken = "token-alpha-7731";

    private static ActorRef CreateActorRef(string pathStr)
    {
        return new ActorRef(new ActorPath(pathStr), Guid.NewGuid());
    }

    private static Envelope CreateEnvelopeFrom(string senderPath)
    {
        var recipient = CreateActorRef("/system/target");
        return new Envelope(new ControlMessage("test-command"), recipient, CreateActorRef(senderPath));
    }

    private static async Task<bool> InvokeAsync(AuthenticationMiddleware middleware, Envelope envelope)
    {
        var nextCalled = false;
        var result = await middleware.InvokeAsync(envelope, _ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        result.Should().Be(nextCalled, "next is invoked exactly when authentication succeeds");
        return result;
    }

    [Fact]
    public async Task InvokeAsync_SameLeafNameUnderDifferentParents_AuthenticatesOnlyRegisteredPath()
    {
        // Arrange
        var provider = new TokenAuthenticationProvider(ValidToken);
        provider.RegisterSender("/user/alice/admin", ValidToken);
        var middleware = new AuthenticationMiddleware(provider);

        // Act
        var registeredAllowed = await InvokeAsync(middleware, CreateEnvelopeFrom("/user/alice/admin"));
        var impostorAllowed = await InvokeAsync(middleware, CreateEnvelopeFrom("/user/attacker/admin"));

        // Assert
        registeredAllowed.Should().BeTrue();
        impostorAllowed.Should().BeFalse();
    }

    [Fact]
    public async Task InvokeAsync_SameLeafNameUnderDifferentParents_WhitelistAuthenticatesOnlyListedPath()
    {
        // Arrange
        var provider = new WhitelistAuthenticationProvider("/user/alice/admin");
        var middleware = new AuthenticationMiddleware(provider);

        // Act
        var listedAllowed = await InvokeAsync(middleware, CreateEnvelopeFrom("/user/alice/admin"));
        var impostorAllowed = await InvokeAsync(middleware, CreateEnvelopeFrom("/user/attacker/admin"));

        // Assert
        listedAllowed.Should().BeTrue();
        impostorAllowed.Should().BeFalse();
    }

    [Fact]
    public async Task InvokeAsync_BareLeafNameRegistered_DoesNotAuthenticateFullPath()
    {
        // Arrange
        var provider = new WhitelistAuthenticationProvider("/user/alice/admin");
        var middleware = new AuthenticationMiddleware(provider);

        // Act
        var result = await InvokeAsync(middleware, CreateEnvelopeFrom("/user/admin"));

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public void RegisterSender_WithBareName_ThrowsArgumentException()
    {
        // Arrange
        var provider = new TokenAuthenticationProvider(ValidToken);

        // Act
        var act = () => provider.RegisterSender("admin", ValidToken);

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithParameterName("senderId");
    }

    [Fact]
    public void WhitelistConstructor_WithBareName_ThrowsArgumentException()
    {
        // Act
        var act = () => new WhitelistAuthenticationProvider("admin");

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithParameterName("allowedSenders");
    }

    [Fact]
    public void WhitelistAddSender_WithBareName_ThrowsArgumentException()
    {
        // Arrange
        var provider = new WhitelistAuthenticationProvider("/user/alice/admin");

        // Act
        var act = () => provider.AddSender("admin");

        // Assert
        act.Should().Throw<ArgumentException>()
            .WithParameterName("senderId");
    }

    [Fact]
    public async Task InvokeAsync_RegisteredSenderWithMismatchedToken_IsRejected()
    {
        // Arrange
        var provider = new TokenAuthenticationProvider(ValidToken);
        provider.RegisterSender("/user/alice/admin", "token-wrong-0000");
        var middleware = new AuthenticationMiddleware(provider);

        // Act
        var result = await InvokeAsync(middleware, CreateEnvelopeFrom("/user/alice/admin"));

        // Assert
        result.Should().BeFalse();
    }

    [Theory]
    [InlineData("token-alpha-7731")]
    [InlineData("TOKEN-ALPHA-7731")]
    [InlineData("token-alpha-773")]
    [InlineData("token-alpha-77311")]
    [InlineData("token-alpha-7732")]
    public async Task ValidateTokenAsync_OnlyExactMatchIsAccepted(string candidate)
    {
        // Arrange
        var provider = new TokenAuthenticationProvider("token-alpha-7731");

        // Act
        var result = await provider.ValidateTokenAsync(candidate);

        // Assert
        result.Should().Be(candidate == "token-alpha-7731");
    }

    [Fact]
    public async Task ValidateTokenAsync_WithSecondValidToken_IsAccepted()
    {
        // Arrange
        var provider = new TokenAuthenticationProvider("token-first-1111", "token-second-2222");

        // Act
        var result = await provider.ValidateTokenAsync("token-second-2222");

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateTokenAsync_WithNonAsciiToken_MatchesUtf8Bytes()
    {
        // Arrange
        var provider = new TokenAuthenticationProvider("токен-42");

        // Act
        var accepted = await provider.ValidateTokenAsync("токен-42");
        var rejected = await provider.ValidateTokenAsync("токен-43");

        // Assert
        accepted.Should().BeTrue();
        rejected.Should().BeFalse();
    }
}
