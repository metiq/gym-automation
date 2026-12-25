using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace GymAutomation;

/// <summary>
/// Sends requests for a provider without a token (login). Adds the standard and partner headers and turns network
/// failures and timeouts into a transient <see cref="PartnerApiException"/>. Does not throw on error statuses:
/// the provider classifies the <see cref="PartnerResponse"/>.
/// </summary>
public sealed class PartnerAnonymousSession
{
    private readonly PartnerConnector _connector;

    internal PartnerAnonymousSession(PartnerConnector connector) => _connector = connector;

    /// <summary>Partner name.</summary>
    public string Partner => _connector.Partner;

    /// <summary>Sends the request and reads the whole response. The request is disposed.</summary>
    public Task<PartnerResponse> SendAsync(HttpRequestMessage request, string what, CancellationToken cancellationToken) =>
        Transport.SendAsync(_connector, request, what, cancellationToken);

    /// <summary>
    /// A token-mode session for checks right after login (for example that the account can read check-ins).
    /// It never logs in; a rejected token throws <see cref="PartnerTokenRejectedException"/>.
    /// </summary>
    public PartnerSession WithAccessToken(string accessToken) => new(_connector, new FixedTokenSource(accessToken), clientState: null);
}

/// <summary>
/// Sends authorized requests for a provider. Attaches the Bearer token and applies the client's 401 rule:
/// in token mode a 401 throws <see cref="PartnerTokenRejectedException"/>; in auto-login mode the client logs in
/// once more and retries. Any other error status throws <see cref="PartnerApiException"/>.
/// </summary>
public sealed class PartnerSession
{
    private readonly PartnerConnector _connector;
    private readonly TokenSource _tokens;

    internal PartnerSession(PartnerConnector connector, TokenSource tokens, object? clientState)
    {
        _connector = connector;
        _tokens = tokens;
        ClientState = clientState;
    }

    /// <summary>Partner name.</summary>
    public string Partner => _connector.Partner;

    /// <summary>Provider-specific state given to <c>CreateClientWithState</c>, or <see langword="null"/>.</summary>
    public object? ClientState { get; }

    /// <summary>
    /// Sends an authorized request and returns the successful response. <paramref name="buildRequest"/> is called
    /// again for a retry, so it must create a new request (and new content) each time.
    /// </summary>
    public async Task<PartnerResponse> SendAsync(Func<HttpRequestMessage> buildRequest, string what, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buildRequest);
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(cancellationToken).ConfigureAwait(false);
            var request = buildRequest();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await Transport.SendAsync(_connector, request, what, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (attempt == 0 && await _tokens.RenewAfterRejectionAsync(token, cancellationToken).ConfigureAwait(false)) continue;
                throw new PartnerTokenRejectedException(Partner, attempt == 0
                    ? $"{Partner} no longer accepts this token (while reading {what}). Log in again."
                    : $"{Partner} rejected a freshly issued token while reading {what}.");
            }

            if (!response.IsSuccessStatusCode) throw response.ToApiException();
            return response;
        }
    }

    /// <summary>Like <see cref="SendAsync"/>, then parses the body as JSON.</summary>
    public async Task<JsonElement> SendForJsonAsync(Func<HttpRequestMessage> buildRequest, string what, CancellationToken cancellationToken) =>
        (await SendAsync(buildRequest, what, cancellationToken).ConfigureAwait(false)).ReadJson();
}

/// <summary>A partner's answer, fully read.</summary>
public sealed class PartnerResponse
{
    internal PartnerResponse(string partner, string what, HttpStatusCode statusCode, string body)
    {
        Partner = partner;
        What = what;
        StatusCode = statusCode;
        Body = body;
    }

    /// <summary>Partner name.</summary>
    public string Partner { get; }

    /// <summary>What the request was for, as given to <c>SendAsync</c>; used in error messages.</summary>
    public string What { get; }

    /// <summary>HTTP status.</summary>
    public HttpStatusCode StatusCode { get; }

    /// <summary>Whether the status is 2xx.</summary>
    public bool IsSuccessStatusCode => (int)StatusCode is >= 200 and <= 299;

    /// <summary>The response body as text.</summary>
    public string Body { get; }

    /// <summary>Parses the body as JSON.</summary>
    /// <exception cref="PartnerApiException">The body is not JSON.</exception>
    public JsonElement ReadJson()
    {
        try
        {
            using var doc = JsonDocument.Parse(Body);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new PartnerApiException(Partner, $"{Partner} returned something other than JSON for {What}.", StatusCode, innerException: ex);
        }
    }

    /// <summary>A human-readable message from a JSON error body (<c>error_description</c>, <c>message</c>, <c>detail</c> or <c>error</c>), at most 300 characters.</summary>
    public string? ErrorMessage()
    {
        try
        {
            using var doc = JsonDocument.Parse(Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in (string[])["error_description", "message", "detail", "error"])
                if (doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s)
                    return s.Length > 300 ? s[..300] : s;
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>The <see cref="PartnerApiException"/> for this response, transient for 408, 429 and 5xx.</summary>
    public PartnerApiException ToApiException() =>
        new(Partner, $"{Partner} answered {(int)StatusCode} {StatusCode} for {What}" + (ErrorMessage() is { } m ? $": {m}" : "."),
            StatusCode, PartnerApiException.IsTransientStatus(StatusCode));
}

internal static class Transport
{
    private static readonly ProductInfoHeaderValue UserAgent =
        new("GymAutomation", typeof(Transport).Assembly.GetName().Version?.ToString(3) ?? "0");

    public static async Task<PartnerResponse> SendAsync(PartnerConnector connector, HttpRequestMessage request, string what, CancellationToken cancellationToken)
    {
        using (request)
        {
            request.Headers.UserAgent.Add(UserAgent);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            connector.ConfigureRequest(request);
            var partner = connector.Partner;
            try
            {
                using var response = await connector.GetHttpClient().SendAsync(request, cancellationToken).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return new PartnerResponse(partner, what, response.StatusCode, body);
            }
            catch (HttpRequestException ex)
            {
                throw new PartnerApiException(partner, $"Could not reach {partner} for {what}: {ex.Message}", isTransient: true, innerException: ex);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new PartnerApiException(partner, $"{partner} timed out for {what}.", isTransient: true, innerException: ex);
            }
        }
    }
}
