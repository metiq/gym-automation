namespace GymAutomation;

/// <summary>
/// Base class for partner providers. It implements <see cref="IPartnerConnector"/> and owns the shared rules
/// (token mode never logs in, auto-login retries once, outages are never reported as a bad token), so a provider
/// only supplies the partner-specific calls. All HTTP goes through the <see cref="PartnerSession"/> and
/// <see cref="PartnerAnonymousSession"/> passed to the <c>...CoreAsync</c> methods.
/// </summary>
/// <remarks>
/// The <see cref="HttpClient"/> should not keep cookies (so one account's cookies never reach another account's request)
/// and should not follow redirects (a redirect drops the Authorization header). <c>AddGymAutomation()</c> configures this;
/// without DI, create the client with <c>new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })</c>.
/// </remarks>
public abstract class PartnerConnector : IPartnerConnector
{
    private readonly Func<HttpClient> _httpClientFactory;

    /// <summary>Uses one shared <see cref="HttpClient"/>.</summary>
    protected PartnerConnector(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClientFactory = () => httpClient;
    }

    /// <summary>Asks <paramref name="httpClientFactory"/> for a client per request (for <see cref="IHttpClientFactory"/>).</summary>
    protected PartnerConnector(Func<HttpClient> httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _httpClientFactory = httpClientFactory;
    }

    /// <inheritdoc />
    public abstract string Partner { get; }

    /// <inheritdoc />
    public virtual bool SupportsTokenRevocation => false;

    /// <summary>Clock used for token issue and expiry times. Overridable for tests.</summary>
    protected internal virtual TimeProvider TimeProvider => TimeProvider.System;

    /// <summary>How the library normalises a login name for <see cref="PartnerToken.Account"/> and token store keys: trimmed, lower-case.</summary>
    public static string NormalizeAccount(string username)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        return username.Trim().ToLowerInvariant();
    }

    internal HttpClient GetHttpClient() => _httpClientFactory();

    /// <inheritdoc />
    public async Task<PartnerToken> LoginAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        var credentials = new PartnerCredentials(username, password);
        var result = await LoginCoreAsync(new PartnerAnonymousSession(this), credentials, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"{GetType().Name}.LoginCoreAsync returned null.");
        var now = TimeProvider.GetUtcNow();
        return new PartnerToken(Partner, NormalizeAccount(username), result.AccessToken, now, result.ExpiresIn is { } e ? now + e : null);
    }

    /// <inheritdoc />
    public async Task<bool> IsTokenValidAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        try
        {
            await VerifyAccessCoreAsync(CreateSession(accessToken), cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (PartnerTokenRejectedException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task RevokeTokenAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        if (!SupportsTokenRevocation) throw new NotSupportedException($"{Partner} does not support revoking tokens. Delete the stored token; it stays valid at the partner until it expires.");
        try
        {
            await RevokeTokenCoreAsync(CreateSession(accessToken), cancellationToken).ConfigureAwait(false);
        }
        catch (PartnerTokenRejectedException)
        {
            // Already invalid: that is the outcome the caller wants.
        }
    }

    /// <inheritdoc />
    public IPartnerClient CreateClient(string accessToken) => CreateClientWithState(accessToken, clientState: null);

    /// <inheritdoc />
    public IPartnerClient CreateClient(PartnerCredentials credentials, ITokenStore? tokenStore = null) =>
        CreateClientWithState(credentials, tokenStore, clientState: null);

    /// <summary>Token-mode client carrying provider-specific state, available to the provider as <see cref="PartnerSession.ClientState"/>.</summary>
    protected IPartnerClient CreateClientWithState(string accessToken, object? clientState) =>
        new PartnerClient(this, new FixedTokenSource(accessToken), clientState);

    /// <summary>Auto-login client carrying provider-specific state, available to the provider as <see cref="PartnerSession.ClientState"/>.</summary>
    protected IPartnerClient CreateClientWithState(PartnerCredentials credentials, ITokenStore? tokenStore, object? clientState)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        return new PartnerClient(this, new AutoLoginTokenSource(this, credentials, tokenStore ?? new InMemoryTokenStore()), clientState);
    }

    /// <summary>A token-mode session, for provider methods that take an access token directly.</summary>
    protected PartnerSession CreateSession(string accessToken, object? clientState = null) =>
        new(this, new FixedTokenSource(accessToken), clientState);

    /// <summary>
    /// Logs in with the partner. Classify refusals with the specific <see cref="PartnerAuthenticationException"/> subclasses;
    /// anything else becomes a <see cref="PartnerApiException"/> (see <see cref="PartnerResponse.ToApiException"/>).
    /// </summary>
    protected internal abstract Task<PartnerLoginResult> LoginCoreAsync(PartnerAnonymousSession session, PartnerCredentials credentials, CancellationToken cancellationToken);

    /// <summary>One cheap authorized read that proves the token works and the account can read check-ins.</summary>
    protected internal abstract Task VerifyAccessCoreAsync(PartnerSession session, CancellationToken cancellationToken);

    /// <summary>
    /// Reads every check-in in the range (all pages). Throw rather than return a partial list. The base class sorts
    /// the result and checks that each row has this partner's name and a date inside the range.
    /// </summary>
    protected internal abstract Task<IReadOnlyList<PartnerCheckIn>> GetCheckInsCoreAsync(PartnerSession session, DateRange range, CancellationToken cancellationToken);

    /// <summary>Invalidates the session's token at the partner. Override together with <see cref="SupportsTokenRevocation"/>.</summary>
    protected internal virtual Task RevokeTokenCoreAsync(PartnerSession session, CancellationToken cancellationToken) =>
        throw new NotSupportedException($"{Partner} does not support revoking tokens.");

    /// <summary>Adds the headers every request to this partner needs (origin checks and the like). Called for every request.</summary>
    protected internal virtual void ConfigureRequest(HttpRequestMessage request) { }
}
