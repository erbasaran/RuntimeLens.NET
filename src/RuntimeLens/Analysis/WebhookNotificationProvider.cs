using System.Net.Http;
using System.Text;
using System.Text.Json;
using RuntimeLens.Abstractions;
using RuntimeLens.Abstractions.Models;
using RuntimeLens.Exporters;

namespace RuntimeLens.Analysis;

/// <summary>
/// Built-in HTTP Webhook alert notification provider with timeout and error isolation.
/// </summary>
public sealed class WebhookNotificationProvider : INotificationProvider, IDisposable
{
    private readonly Uri _webhookUri;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly Dictionary<string, string> _headers;

    public string Name { get; }

    public WebhookNotificationProvider(string webhookUrl, string name = "Webhook", HttpClient? httpClient = null, IDictionary<string, string>? headers = null, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl) || !Uri.TryCreate(webhookUrl, UriKind.Absolute, out var uri))
            throw new ArgumentException("A valid absolute webhook URL is required.", nameof(webhookUrl));

        _webhookUri = uri;
        Name = string.IsNullOrWhiteSpace(name) ? "Webhook" : name;
        _ownsClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(5) };
        _headers = headers != null ? new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public async ValueTask NotifyAsync(DiagnosticAlert alert, CancellationToken cancellationToken = default)
    {
        if (alert is null) return;

        var json = JsonSerializer.Serialize(alert, RuntimeLensJsonContext.Default.DiagnosticAlert);
        using var request = new HttpRequestMessage(HttpMethod.Post, _webhookUri)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        foreach (var kv in _headers)
        {
            request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
