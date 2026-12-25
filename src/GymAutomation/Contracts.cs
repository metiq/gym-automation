namespace GymAutomation;

/// <summary>
/// Entry point for one partner. Stateless and thread-safe: register one instance per partner (singleton) and use it
/// for every account. Implementations derive from <see cref="PartnerConnector"/>, which enforces the rules below.
/// </summary>
public interface IPartnerConnector
{
    /// <summary>Partner name, lower-case (for example <c>sportmaster</c>). Used as the DI key and in <see cref="PartnerCheckIn.Partner"/>.</summary>
    string Partner { get; }

    /// <summary>Whether <see cref="RevokeTokenAsync"/> is available for this partner.</summary>
    bool SupportsTokenRevocation { get; }

    /// <summary>
    /// Logs in once and returns the token. The password is used for this request only; it is never stored or logged.
    /// Store the returned token, not the password.
    /// </summary>
    /// <exception cref="PartnerInvalidCredentialsException">The partner refused the username or password.</exception>
    /// <exception cref="PartnerTwoFactorRequiredException">The account needs a second login step.</exception>
    /// <exception cref="PartnerAccountNotSupportedException">The account cannot read check-ins.</exception>
    /// <exception cref="PartnerApiException">The partner is unreachable or answered unexpectedly.</exception>
    /// <exception cref="ArgumentException">The username is blank or the password is empty.</exception>
    Task<PartnerToken> LoginAsync(string username, string password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks a stored token with one cheap read. Never logs in. Returns <see langword="false"/> only when the partner
    /// rejects the token; an outage throws instead, so an app never asks a user to log in again because the partner was down.
    /// </summary>
    /// <exception cref="PartnerApiException">The partner is unreachable or answered unexpectedly.</exception>
    Task<bool> IsTokenValidAsync(string accessToken, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the partner to invalidate the token, for when a user disconnects the account. A token that is already
    /// invalid counts as revoked. Delete the stored token afterwards either way.
    /// </summary>
    /// <exception cref="NotSupportedException"><see cref="SupportsTokenRevocation"/> is <see langword="false"/>.</exception>
    /// <exception cref="PartnerApiException">The partner is unreachable or answered unexpectedly.</exception>
    Task RevokeTokenAsync(string accessToken, CancellationToken cancellationToken = default);

    /// <summary>
    /// Token mode: a client that uses <paramref name="accessToken"/> as given. It never logs in and never touches storage.
    /// When the partner rejects the token, calls throw <see cref="PartnerTokenRejectedException"/>.
    /// </summary>
    IPartnerClient CreateClient(string accessToken);

    /// <summary>
    /// Auto-login mode, for unattended jobs that own the credentials: the client takes a token from
    /// <paramref name="tokenStore"/>, logs in when there is none or it has expired or been rejected, and saves the new
    /// token to the store. Without a store, tokens are kept in memory for this client only.
    /// </summary>
    IPartnerClient CreateClient(PartnerCredentials credentials, ITokenStore? tokenStore = null);
}

/// <summary>Reads check-ins for one partner account. Created by <see cref="IPartnerConnector.CreateClient(string)"/>.</summary>
public interface IPartnerClient
{
    /// <summary>Partner name, same as the connector's.</summary>
    string Partner { get; }

    /// <summary>Makes one cheap authorized call to confirm the account can be used.</summary>
    /// <exception cref="PartnerAuthenticationException">The token or credentials are not accepted (see the subclasses).</exception>
    /// <exception cref="PartnerApiException">The partner is unreachable or answered unexpectedly.</exception>
    Task VerifyAccessAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Every check-in in the range, all pages, ordered by date. Throws rather than returning a partial list:
    /// when the partner reports more rows than could be read, or a row outside the range.
    /// </summary>
    /// <exception cref="PartnerAuthenticationException">The token or credentials are not accepted (see the subclasses).</exception>
    /// <exception cref="PartnerApiException">The partner is unreachable or answered unexpectedly.</exception>
    Task<IReadOnlyList<PartnerCheckIn>> GetCheckInsAsync(DateRange range, CancellationToken cancellationToken = default);
}
