// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using DotNetActorFramework.Caching;
using DotNetActorFramework.Models;
using FluentAssertions;
using Xunit;

namespace DotNetActorFramework.Tests;

/// <summary>
/// Tests for the <see cref="ActorCacheService"/> class, focusing on case-sensitive path keys.
/// </summary>
public class ActorCacheServiceTests
{
    [Fact]
    public void Get_PathsDifferingOnlyByCase_ShouldReturnRefForEachPath()
    {
        // Arrange
        var cache = new ActorCacheService();
        var upperPath = new ActorPath("/user/Worker");
        var lowerPath = new ActorPath("/user/worker");
        var upperRef = new ActorRef(upperPath, Guid.NewGuid());
        var lowerRef = new ActorRef(lowerPath, Guid.NewGuid());

        // Act
        cache.Set(upperPath, upperRef);
        cache.Set(lowerPath, lowerRef);

        // Assert
        cache.Count.Should().Be(2);
        cache.Get(upperPath).Should().BeSameAs(upperRef);
        cache.Get(lowerPath).Should().BeSameAs(lowerRef);
    }

    [Fact]
    public void Invalidate_PathDifferingOnlyByCase_ShouldNotEvictOtherEntry()
    {
        // Arrange
        var cache = new ActorCacheService();
        var upperPath = new ActorPath("/user/Worker");
        var lowerPath = new ActorPath("/user/worker");
        var upperRef = new ActorRef(upperPath, Guid.NewGuid());
        var lowerRef = new ActorRef(lowerPath, Guid.NewGuid());
        cache.Set(upperPath, upperRef);
        cache.Set(lowerPath, lowerRef);

        // Act
        cache.Invalidate(upperPath);

        // Assert
        cache.Get(upperPath).Should().BeNull();
        cache.Get(lowerPath).Should().BeSameAs(lowerRef);
    }
}
