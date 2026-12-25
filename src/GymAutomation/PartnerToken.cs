using System.Text.Json.Serialization;

namespace GymAutomation;

/// <summary>
/// An access token for one partner account, as returned by <see cref="IPartnerConnector.LoginAsync"/>.
/// Store it (encrypted) instead of the password and pass <see cref="AccessToken"/> to
/// <see cref="IPartnerConnector.CreateClient(string)"/>. Serializes to and from JSON with System.Text.Json.
/// </summary>
public sealed class PartnerToken
{
    /// <summary>Creates a token. Providers and token stores use this; apps get tokens from <see cref="IPartnerConnector.LoginAsync"/>.</summary>
    [JsonConstructor]
    public PartnerToken(string partner, string account, string accessToken, DateTimeOffset issuedAt, DateTimeOffset? expiresAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partner);
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        Partner = partner;
        Account = account;
        AccessToken = accessToken;
        IssuedAt = issuedAt;
        ExpiresAt = expiresAt;
    }

    /// <summary>Partner the token belongs to.</summary>
    public string Partner { get; }

    /// <summary>The login name it was issued for, normalised by <see cref="PartnerConnector.NormalizeAccount"/>.</summary>
    public string Account { get; }

    /// <summary>The secret Bearer token. Treat it like a password: encrypt it at rest and never log it.</summary>
    public string AccessToken { get; }

    /// <summary>When the library received the token.</summary>
    public DateTimeOffset IssuedAt { get; }

    /// <summary>
    /// When the partner said the token expires, or <see langword="null"/> when the partner gives no expiry.
    /// A token can still be rejected earlier (password change, logout); <see cref="PartnerTokenRejectedException"/> reports that.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>Whether the token has expired, or will within <paramref name="margin"/>, at <paramref name="now"/>.</summary>
    public bool IsExpired(DateTimeOffset now, TimeSpan margin = default) => ExpiresAt is { } expires && expires <= now + margin;

    /// <summary>Describes the token without revealing it.</summary>
    public override string ToString() =>
        $"{Partner} token for {Account}, issued {IssuedAt:yyyy-MM-dd HH:mm}Z" + (ExpiresAt is { } e ? $", expires {e:yyyy-MM-dd HH:mm}Z" : ", no expiry reported");
}

/// <summary>A partner username and password, for <see cref="IPartnerConnector.CreateClient(PartnerCredentials, ITokenStore?)"/>.</summary>
public sealed class PartnerCredentials
{
    /// <summary>Creates credentials.</summary>
    /// <exception cref="ArgumentException">The username is blank or the password is empty.</exception>
    public PartnerCredentials(string username, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrEmpty(password);
        Username = username;
        Password = password;
    }

    /// <summary>Login name (usually an email).</summary>
    public string Username { get; }

    /// <summary>The password. Never logged by the library.</summary>
    public string Password { get; }

    /// <summary>Describes the credentials without the password.</summary>
    public override string ToString() => $"{Username} (password hidden)";
}

/// <summary>What a provider's login returns: the token and, when the partner reports it, how long it lasts.</summary>
public sealed class PartnerLoginResult
{
    /// <summary>Creates a login result.</summary>
    public PartnerLoginResult(string accessToken, TimeSpan? expiresIn)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (expiresIn is { } e && e <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(expiresIn), "Must be positive.");
        AccessToken = accessToken;
        ExpiresIn = expiresIn;
    }

    /// <summary>The Bearer token.</summary>
    public string AccessToken { get; }

    /// <summary>Lifetime reported by the partner, or <see langword="null"/> when it reports none.</summary>
    public TimeSpan? ExpiresIn { get; }

    /// <summary>Describes the result without revealing the token.</summary>
    public override string ToString() => ExpiresIn is { } e ? $"token, expires in {e}" : "token, no expiry reported";
}
