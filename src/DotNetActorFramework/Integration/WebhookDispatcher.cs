// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using DotNetActorFramework.Events;
using DotNetActorFramework.Utilities;
using Microsoft.Extensions.Logging;

namespace DotNetActorFramework.Integration;

/// <summary>
/// Webhook configuration for external event notifications.
/// </summary>
public class WebhookConfig
{
    private const int DefaultMaxRetries = 3;
    private static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Unique identifier of the webhook, used to unregister it.
    /// </summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Endpoint URL that receives the event payloads.
    /// </summary>
    public string Url { get; set; } = null!;

    /// <summary>
    /// Event type to match, e.g., "actor.error"; use "*" to match all events.
    /// </summary>
    public string EventType { get; set; } = null!; // e.g., "actor.error", "*" for all

    /// <summary>
    /// Whether the webhook is currently eligible to receive events.
    /// </summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// UTC timestamp at which the webhook configuration was created.
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Maximum number of delivery attempts for a single event. When null, only one attempt is made.
    /// </summary>
    public int? MaxRetries { get; set; } = DefaultMaxRetries;

    /// <summary>
    /// Delay between delivery attempts. When null, a 1-second delay is used.
    /// </summary>
    public TimeSpan? RetryDelay { get; set; } = DefaultRetryDelay;

    /// <summary>
    /// Shared secret for signing payloads. When set to a non-empty value, each request carries an
    /// <c>X-Webhook-Signature</c> header (<c>sha256=</c> plus the lowercase hex HMAC-SHA256 of the exact
    /// body bytes, keyed with the UTF-8 bytes of this value). When <see langword="null"/> or empty, no
    /// signature headers are sent. Not included in <see cref="ToString"/>.
    /// </summary>
    public string? Secret { get; set; }

    /// <summary>
    /// Returns a string representation of the webhook configuration.
    /// </summary>
    /// <returns>A formatted string containing the key configuration values.</returns>
    public override string ToString()
    {
        return $"WebhookConfig {{ Id = {Id}, Url = {Url}, EventType = {EventType}, IsActive = {IsActive}, CreatedAt = {CreatedAt}, MaxRetries = {MaxRetries} }}";
    }
}

/// <summary>
/// Dispatcher for sending domain events to external webhooks.
/// Enables integration with external systems and event logging services.
/// </summary>
public class WebhookDispatcher : IDisposable
{
    private const int SingleAttempt = 1;
    private static readonly TimeSpan FallbackRetryDelay = TimeSpan.FromSeconds(1);

    private readonly List<WebhookConfig> _webhooks = [];
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ILogger<WebhookDispatcher>? _logger;
    private readonly object _lockObject = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="WebhookDispatcher"/> class with its own <see cref="HttpClient"/>,
    /// which is disposed together with the dispatcher.
    /// </summary>
    public WebhookDispatcher()
    {
        _httpClient = new HttpClient();
        _ownsHttpClient = true;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="WebhookDispatcher"/> class that sends requests through
    /// <paramref name="httpClient"/>.
    /// </summary>
    /// <param name="httpClient">The client used to send webhook requests. It is not disposed by this dispatcher.</param>
    /// <param name="logger">Optional logger that receives the final failure of each undelivered event. When <see langword="null"/>, failures are not logged.</param>
    /// <exception cref="ArgumentNullException"><paramref name="httpClient"/> is <see langword="null"/>.</exception>
    public WebhookDispatcher(HttpClient httpClient, ILogger<WebhookDispatcher>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);

        _httpClient = httpClient;
        _ownsHttpClient = false;
        _logger = logger;
    }

    /// <summary>
    /// Registers a webhook endpoint.
    /// </summary>
    public void RegisterWebhook(WebhookConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.IsNullOrWhiteSpace(config.Url))
            throw new ArgumentException("Webhook URL cannot be empty.", nameof(config));

        lock (_lockObject)
        {
            _webhooks.Add(config);
        }
    }

    /// <summary>
    /// Unregisters a webhook by ID.
    /// </summary>
    public bool UnregisterWebhook(Guid webhookId)
    {
        lock (_lockObject)
        {
            var webhook = _webhooks.FirstOrDefault(w => w.Id == webhookId);
            if (webhook != null)
                return _webhooks.Remove(webhook);
            return false;
        }
    }

    /// <summary>
    /// Dispatches a domain event to all matching webhooks.
    /// Executes asynchronously without blocking the caller.
    /// </summary>
    public async Task DispatchEventAsync(IDomainEvent @event)
    {
        if (@event == null)
            return;

        List<WebhookConfig> matchingWebhooks;
        lock (_lockObject)
        {
            matchingWebhooks = _webhooks
                .Where(w => w.IsActive && (w.EventType == "*" || w.EventType == @event.EventType))
                .ToList();
        }

        var tasks = matchingWebhooks
            .Select(w => SendWebhookAsync(w, @event))
            .ToList();

        await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Gets all registered webhooks.
    /// </summary>
    public IReadOnlyList<WebhookConfig> GetWebhooks()
    {
        lock (_lockObject)
        {
            return _webhooks.ToList().AsReadOnly();
        }
    }

    private async Task SendWebhookAsync(WebhookConfig config, IDomainEvent @event)
    {
        var maxRetries = config.MaxRetries ?? SingleAttempt;
        var retryDelay = config.RetryDelay ?? FallbackRetryDelay;
        var attempts = 0;
        string? failure = null;

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            attempts = attempt;
            try
            {
                var json = @event.ToJson();
                var body = Encoding.UTF8.GetBytes(json);
                using var request = BuildRequest(config, body);

                using var response = await _httpClient.SendAsync(request);

                if (response.IsSuccessStatusCode)
                    return; // Success

                failure = $"HTTP {(int)response.StatusCode}";
                if (!IsRetryableStatus(response.StatusCode))
                    break;
            }
            catch (Exception ex) when (IsTransientException(ex))
            {
                failure = ex.GetType().Name;
            }
            catch (Exception ex)
            {
                failure = ex.GetType().Name;
                break;
            }

            if (attempt < maxRetries)
                await Task.Delay(retryDelay);
        }

        if (failure != null)
        {
            _logger?.LogWarning(
                "Webhook {WebhookId} delivery of event {EventId} failed after {Attempts} attempt(s): {Failure}",
                config.Id, @event.EventId, attempts, failure);
        }
    }

    private static HttpRequestMessage BuildRequest(WebhookConfig config, byte[] body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, config.Url)
        {
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = Encoding.UTF8.WebName };

        if (!string.IsNullOrEmpty(config.Secret))
        {
            var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(config.Secret), body);
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            request.Headers.Add("X-Webhook-Signature", "sha256=" + Convert.ToHexString(signature).ToLowerInvariant());
            request.Headers.Add("X-Webhook-Timestamp", timestamp.ToString(CultureInfo.InvariantCulture));
        }

        return request;
    }

    // Retry only on server errors, request timeouts and rate limiting; other 4xx responses will not change on retry.
    private static bool IsRetryableStatus(HttpStatusCode statusCode) =>
        (int)statusCode >= 500
        || statusCode == HttpStatusCode.RequestTimeout
        || statusCode == HttpStatusCode.TooManyRequests;

    // HttpClient reports its Timeout as TaskCanceledException; no cancellation token is passed here.
    private static bool IsTransientException(Exception ex) =>
        ex is HttpRequestException or TimeoutException or TaskCanceledException;

    /// <summary>
    /// Releases the <see cref="HttpClient"/> if this dispatcher created it. A client passed to the constructor is left open.
    /// </summary>
    public void Dispose()
    {
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
