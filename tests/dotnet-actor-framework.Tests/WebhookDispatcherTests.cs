// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetActorFramework.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DotNetActorFramework.Events;
using DotNetActorFramework.Integration;
using FluentAssertions;
using Xunit;

public class WebhookDispatcherTests : IDisposable
{
    private readonly FakeHttpMessageHandler _handler = new();
    private readonly HttpClient _httpClient;
    private readonly WebhookDispatcher _dispatcher;

    public WebhookDispatcherTests()
    {
        _httpClient = new HttpClient(_handler);
        _dispatcher = new WebhookDispatcher(_httpClient);
    }

    public void Dispose()
    {
        _dispatcher.Dispose();
        _httpClient.Dispose();
    }

    private class TestEvent : DomainEvent
    {
        public override string EventType => "TestEvent";
    }

    private static WebhookConfig CreateWebhook(string? secret = null, int maxRetries = 3)
    {
        var config = new WebhookConfig
        {
            Url = "https://hooks.example.test/events",
            EventType = "*",
            Secret = secret
        };
        return config.WithRetryPolicy(maxRetries, TimeSpan.Zero);
    }

    [Fact]
    public async Task DispatchEventAsync_ClientError400_DoesNotRetry()
    {
        // Arrange
        _handler.Respond(HttpStatusCode.BadRequest);
        _dispatcher.RegisterWebhook(CreateWebhook(maxRetries: 3));

        // Act
        await _dispatcher.DispatchEventAsync(new TestEvent());

        // Assert
        _handler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task DispatchEventAsync_ServiceUnavailable503_RetriesUpToMaxRetries()
    {
        // Arrange
        _handler.Respond(HttpStatusCode.ServiceUnavailable);
        _dispatcher.RegisterWebhook(CreateWebhook(maxRetries: 3));

        // Act
        await _dispatcher.DispatchEventAsync(new TestEvent());

        // Assert
        _handler.Requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task DispatchEventAsync_SecretSet_SignatureHeaderMatchesHmacOfBody()
    {
        // Arrange
        const string secret = "test-signing-secret";
        _handler.Respond(HttpStatusCode.OK);
        _dispatcher.RegisterWebhook(CreateWebhook(secret));

        // Act
        await _dispatcher.DispatchEventAsync(new TestEvent());

        // Assert
        var request = _handler.Requests.Should().ContainSingle().Subject;
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var expected = "sha256=" + Convert.ToHexString(hmac.ComputeHash(request.Body)).ToLowerInvariant();

        request.Headers.Should().ContainKey("X-Webhook-Signature");
        request.Headers["X-Webhook-Signature"].Should().Be(expected);
        request.Headers.Should().ContainKey("X-Webhook-Timestamp");
        long.TryParse(request.Headers["X-Webhook-Timestamp"], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            .Should().BeTrue();
    }

    [Fact]
    public async Task DispatchEventAsync_SecretNull_SendsNoSignatureHeaders()
    {
        // Arrange
        _handler.Respond(HttpStatusCode.OK);
        _dispatcher.RegisterWebhook(CreateWebhook(secret: null));

        // Act
        await _dispatcher.DispatchEventAsync(new TestEvent());

        // Assert
        var request = _handler.Requests.Should().ContainSingle().Subject;
        request.Headers.Should().NotContainKey("X-Webhook-Signature");
        request.Headers.Should().NotContainKey("X-Webhook-Timestamp");
    }

    private sealed record CapturedRequest(IReadOnlyDictionary<string, string> Headers, byte[] Body);

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private HttpStatusCode _status = HttpStatusCode.OK;
        private readonly List<CapturedRequest> _requests = [];

        public IReadOnlyList<CapturedRequest> Requests
        {
            get
            {
                lock (_requests)
                {
                    return _requests.ToList();
                }
            }
        }

        public void Respond(HttpStatusCode status) => _status = status;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? Array.Empty<byte>()
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);

            var headers = request.Headers.ToDictionary(
                h => h.Key,
                h => string.Join(",", h.Value),
                StringComparer.OrdinalIgnoreCase);

            lock (_requests)
            {
                _requests.Add(new CapturedRequest(headers, body));
            }

            return new HttpResponseMessage(_status);
        }
    }
}
