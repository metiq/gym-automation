using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace GymAutomation.Testing;

/// <summary>A request as <see cref="FakePartnerHttp"/> saw it. The body is read before the request is disposed.</summary>
public sealed record FakeRequest(HttpMethod Method, Uri Uri, HttpRequestHeaders Headers, string Body, long? ContentLength)
{
    /// <summary>The Bearer token sent, or <see langword="null"/>.</summary>
    public string? BearerToken => Headers.Authorization is { Scheme: "Bearer" } auth ? auth.Parameter : null;
}

/// <summary>An <see cref="HttpMessageHandler"/> that answers from a callback and records every request. Thread-safe.</summary>
public sealed class FakePartnerHttp : HttpMessageHandler
{
    private readonly ConcurrentQueue<FakeRequest> _requests = new();
    private readonly Func<FakeRequest, HttpResponseMessage> _respond;

    /// <summary>Creates a handler that answers every request with <paramref name="respond"/>.</summary>
    public FakePartnerHttp(Func<FakeRequest, HttpResponseMessage> respond) => _respond = respond ?? throw new ArgumentNullException(nameof(respond));

    /// <summary>Every request received so far, in order.</summary>
    public IReadOnlyList<FakeRequest> Requests => [.. _requests];

    /// <summary>An <see cref="HttpClient"/> over this handler. Disposing it does not dispose the handler.</summary>
    public HttpClient CreateClient() => new(this, disposeHandler: false);

    /// <summary>A JSON response.</summary>
    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>An empty response with the given status.</summary>
    public static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent("") };

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var seen = new FakeRequest(request.Method, request.RequestUri!, request.Headers, body, request.Content?.Headers.ContentLength);
        _requests.Enqueue(seen);
        var response = _respond(seen);
        response.RequestMessage = request;
        return response;
    }
}
