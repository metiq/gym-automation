namespace GymAutomation;

/// <summary>The client every connector hands out; providers only implement the <c>...CoreAsync</c> methods.</summary>
internal sealed class PartnerClient(PartnerConnector connector, TokenSource tokens, object? clientState) : IPartnerClient
{
    private readonly PartnerSession _session = new(connector, tokens, clientState);

    public string Partner => connector.Partner;

    public Task VerifyAccessAsync(CancellationToken cancellationToken = default) =>
        connector.VerifyAccessCoreAsync(_session, cancellationToken);

    public async Task<IReadOnlyList<PartnerCheckIn>> GetCheckInsAsync(DateRange range, CancellationToken cancellationToken = default)
    {
        var items = await connector.GetCheckInsCoreAsync(_session, range, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"{connector.GetType().Name}.GetCheckInsCoreAsync returned null.");

        foreach (var item in items)
        {
            if (item.Partner != Partner)
                throw new InvalidOperationException($"{connector.GetType().Name} returned a check-in for partner '{item.Partner}' instead of '{Partner}'.");
            // Invoices are built from these rows, so a row outside the requested range is an error, not something to keep.
            if (!range.Contains(item.Date))
                throw new PartnerApiException(Partner, $"{Partner} returned a check-in dated {item.Date:yyyy-MM-dd} for the range {range}.");
        }

        return [.. items.OrderBy(i => i.Date).ThenBy(i => i.CheckedInAt).ThenBy(i => i.Id, StringComparer.Ordinal)];
    }
}

/// <summary>Where a client gets its token, and what it does when the partner rejects it.</summary>
internal abstract class TokenSource
{
    public abstract Task<string> GetAsync(CancellationToken cancellationToken);

    /// <summary>Returns true when a new token is available for one retry.</summary>
    public virtual Task<bool> RenewAfterRejectionAsync(string rejectedToken, CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>Token mode: the token is fixed; a rejection is final.</summary>
internal sealed class FixedTokenSource : TokenSource
{
    private readonly string _token;

    public FixedTokenSource(string accessToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        _token = accessToken;
    }

    public override Task<string> GetAsync(CancellationToken cancellationToken) => Task.FromResult(_token);
}

/// <summary>
/// Auto-login mode: the token comes from the store; the client logs in when it is missing, expired or rejected,
/// and overwrites the stored token. It never deletes from the store.
/// </summary>
internal sealed class AutoLoginTokenSource(PartnerConnector connector, PartnerCredentials credentials, ITokenStore store) : TokenSource
{
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private readonly string _account = PartnerConnector.NormalizeAccount(credentials.Username);

    public override async Task<string> GetAsync(CancellationToken cancellationToken)
    {
        var stored = await store.GetAsync(connector.Partner, _account, cancellationToken).ConfigureAwait(false);
        return IsUsable(stored) ? stored!.AccessToken : await LoginAsync(staleToken: stored?.AccessToken, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<bool> RenewAfterRejectionAsync(string rejectedToken, CancellationToken cancellationToken)
    {
        await LoginAsync(rejectedToken, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task<string> LoginAsync(string? staleToken, CancellationToken cancellationToken)
    {
        await _loginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another request may have logged in while this one waited.
            var stored = await store.GetAsync(connector.Partner, _account, cancellationToken).ConfigureAwait(false);
            if (IsUsable(stored) && stored!.AccessToken != staleToken) return stored.AccessToken;

            var fresh = await connector.LoginAsync(credentials.Username, credentials.Password, cancellationToken).ConfigureAwait(false);
            await store.SetAsync(fresh, cancellationToken).ConfigureAwait(false);
            return fresh.AccessToken;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    private bool IsUsable(PartnerToken? token) => token is not null && !token.IsExpired(connector.TimeProvider.GetUtcNow(), ExpiryMargin);
}
