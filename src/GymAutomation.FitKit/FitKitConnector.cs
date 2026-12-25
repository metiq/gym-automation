using System.Net;
using System.Text;
using System.Text.Json;
using GymAutomation.Internal;

namespace GymAutomation.FitKit;

/// <summary>Endpoints and settings of the FitKit provider portal. The defaults are the production portal.</summary>
public sealed class FitKitOptions
{
    /// <summary>Language for activity names (en, mk, sq, ...). Falls back to English, then to any language.</summary>
    public string Language { get; set; } = "en";

    /// <summary>Base address of the API.</summary>
    public Uri ApiBaseUrl { get; set; } = new("https://fitkit-prod.herokuapp.com/api/v1/");

    /// <summary>The provider web app's public OAuth client id.</summary>
    public string ClientId { get; set; } = "nPiNqg2IgEoCHFLh4yIlt2fVPzmQagzDUO6xfju2";

    /// <summary>Value of the <c>Fitkit-Origin</c> header the web app sends.</summary>
    public string OriginName { get; set; } = "fitkit-web";
}

/// <summary>
/// Reads completed bookings (check-ins) from the FitKit provider portal (provider.fitkit.app), the same data as its
/// "History" screen. Log in with the gym's provider (manager) account.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Tokens: FitKit reports a lifetime of one year (<see cref="PartnerToken.ExpiresAt"/>). There is no refresh.</item>
/// <item>Prices: FitKit bookings carry no price; <see cref="PartnerCheckIn.Price"/> is always null.</item>
/// <item>Subscriptions: a bought monthly subscription is one row with <see cref="PartnerCheckInKind.Subscription"/>.</item>
/// <item>Sites: by default every company site the account manages is read. Use
/// <see cref="CreateClient(string, IEnumerable{string})"/> to read specific sites (ids from <see cref="GetManagedSiteIdsAsync"/>).</item>
/// <item>Revocation: not supported yet (the portal's logout has not been verified).</item>
/// </list>
/// </remarks>
public sealed class FitKitConnector : PartnerConnector
{
    /// <summary>The partner name: <c>fitkit</c>.</summary>
    public const string PartnerName = "fitkit";

    private const int PageSize = 100;
    private const int MaxPages = 1000;

    private readonly FitKitOptions _options;

    /// <summary>Uses one shared <see cref="HttpClient"/> (see <see cref="PartnerConnector"/> for how to configure it).</summary>
    public FitKitConnector(HttpClient httpClient, FitKitOptions? options = null) : base(httpClient) =>
        _options = options ?? new FitKitOptions();

    /// <summary>Asks <paramref name="httpClientFactory"/> for a client per request.</summary>
    public FitKitConnector(Func<HttpClient> httpClientFactory, FitKitOptions? options = null) : base(httpClientFactory) =>
        _options = options ?? new FitKitOptions();

    /// <inheritdoc />
    public override string Partner => PartnerName;

    /// <summary>Token-mode client that reads only the given company sites.</summary>
    public IPartnerClient CreateClient(string accessToken, IEnumerable<string> siteIds) =>
        CreateClientWithState(accessToken, Sites(siteIds));

    /// <summary>Auto-login client that reads only the given company sites.</summary>
    public IPartnerClient CreateClient(PartnerCredentials credentials, ITokenStore? tokenStore, IEnumerable<string> siteIds) =>
        CreateClientWithState(credentials, tokenStore, Sites(siteIds));

    /// <summary>Ids of the company sites the account manages, for example to let the user pick sites when connecting.</summary>
    /// <exception cref="PartnerTokenRejectedException">The token is no longer accepted.</exception>
    /// <exception cref="PartnerAccountNotSupportedException">The account manages no site.</exception>
    public Task<IReadOnlyList<string>> GetManagedSiteIdsAsync(string accessToken, CancellationToken cancellationToken = default) =>
        ReadManagedSiteIdsAsync(CreateSession(accessToken), cancellationToken);

    // The API redirects paths without a trailing slash, and a redirect drops the Authorization header.
    private Uri Api(string path) => new(_options.ApiBaseUrl, path.EndsWith('/') || path.Contains('?') ? path : path + "/");

    /// <inheritdoc />
    protected override void ConfigureRequest(HttpRequestMessage request) =>
        request.Headers.TryAddWithoutValidation("Fitkit-Origin", _options.OriginName);

    /// <inheritdoc />
    protected override async Task<PartnerLoginResult> LoginCoreAsync(PartnerAnonymousSession session, PartnerCredentials credentials, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["username"] = credentials.Username.Trim().ToLowerInvariant(),
            ["password"] = credentials.Password,
            ["client_id"] = _options.ClientId,
            ["grant_type"] = "password",
        });
        // Buffered on purpose: FitKit's server answers 400 to a chunked body (what JsonContent sends).
        var request = new HttpRequestMessage(HttpMethod.Post, Api("auth/token/"))
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        var response = await session.SendAsync(request, "login", cancellationToken).ConfigureAwait(false);

        // FitKit answers a wrong email or password with 401; standard OAuth servers use 400 invalid_grant.
        if (response.StatusCode == HttpStatusCode.Unauthorized ||
            (response.StatusCode == HttpStatusCode.BadRequest && OAuthErrorCode(response) == "invalid_grant"))
            throw new PartnerInvalidCredentialsException(Partner, "FitKit did not accept the email or password.");
        if (!response.IsSuccessStatusCode) throw response.ToApiException();

        var json = response.ReadJson();
        var token = json.Str("access_token") is { Length: > 0 } t ? t : throw PartnerApiException.UnexpectedShape(Partner, "login", "no access_token");
        TimeSpan? lifetime = json.Int("expires_in") is > 0 and var seconds ? TimeSpan.FromSeconds(seconds) : null;

        // Fail at connect time, not at the first nightly read, when the account is not a gym's provider account.
        await ReadManagedSiteIdsAsync(session.WithAccessToken(token), cancellationToken).ConfigureAwait(false);
        return new PartnerLoginResult(token, lifetime);
    }

    /// <inheritdoc />
    protected override async Task VerifyAccessCoreAsync(PartnerSession session, CancellationToken cancellationToken) =>
        await session.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, Api("users/me/")), "account", cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<PartnerCheckIn>> GetCheckInsCoreAsync(PartnerSession session, DateRange range, CancellationToken cancellationToken)
    {
        var sites = session.ClientState as IReadOnlyList<string> ?? await ReadManagedSiteIdsAsync(session, cancellationToken).ConfigureAwait(false);
        var result = new List<PartnerCheckIn>();
        foreach (var site in sites)
            result.AddRange(await ReadSiteAsync(session, site, range, cancellationToken).ConfigureAwait(false));
        return result;
    }

    private async Task<IReadOnlyList<string>> ReadManagedSiteIdsAsync(PartnerSession session, CancellationToken cancellationToken)
    {
        const string what = "managed companies";
        JsonElement json;
        try
        {
            json = await session.SendForJsonAsync(() => new HttpRequestMessage(HttpMethod.Get, Api("companies/manager/")), what, cancellationToken).ConfigureAwait(false);
        }
        catch (PartnerApiException ex) when (ex.StatusCode is HttpStatusCode.Forbidden)
        {
            throw new PartnerAccountNotSupportedException(Partner, "This FitKit account is not a provider (manager) account. Log in with the gym's provider account.", ex);
        }
        if (json.Prop("results") is not { ValueKind: JsonValueKind.Array } companies) throw PartnerApiException.UnexpectedShape(Partner, what, "no results array");

        var ids = companies.EnumerateArray()
            .SelectMany(c => c.Prop("company_sites") is { ValueKind: JsonValueKind.Array } s ? s.EnumerateArray() : [])
            .Select(s => s.Str("id"))
            .OfType<string>()
            .Distinct()
            .ToList();
        return ids.Count > 0
            ? ids
            : throw new PartnerAccountNotSupportedException(Partner, "This FitKit account does not manage any company site. Log in with the gym's provider account.");
    }

    private async Task<List<PartnerCheckIn>> ReadSiteAsync(PartnerSession session, string site, DateRange range, CancellationToken cancellationToken)
    {
        var result = new List<PartnerCheckIn>();
        int? expected = null;
        var read = 0;

        for (var page = 1; ; page++)
        {
            if (page > MaxPages) throw new PartnerApiException(Partner, $"FitKit bookings for {range} ran past {MaxPages} pages.");

            var what = $"bookings {range} page {page}";
            // status=completed is what the web app's History screen asks for: bookings that were checked in.
            var query = $"company_sites/{Uri.EscapeDataString(site)}/bookings/?status=completed" +
                        $"&start_date={range.From:yyyy-MM-dd}&end_date={range.To:yyyy-MM-dd}&page={page}&page_size={PageSize}";
            var json = await session.SendForJsonAsync(() => new HttpRequestMessage(HttpMethod.Get, Api(query)), what, cancellationToken).ConfigureAwait(false);

            if (json.Prop("results") is not { ValueKind: JsonValueKind.Array } items) throw PartnerApiException.UnexpectedShape(Partner, what, "no results array");
            expected ??= json.Int("count");

            foreach (var item in items.EnumerateArray())
            {
                read++;
                // The filter is applied server-side; this guards against it being ignored.
                if (item.Str("status") is { } status && status != "completed") continue;
                result.Add(Map(item, what));
            }

            if (json.Prop("next") is null || items.GetArrayLength() == 0) break;
        }

        // Compare rows read (not rows kept) with the reported count, so filtered rows do not look lost.
        if (expected is { } total && read < total)
            throw new PartnerApiException(Partner, $"FitKit reported {total} bookings for {range} but only {read} could be read.");
        return result;
    }

    private PartnerCheckIn Map(JsonElement item, string what) => new()
    {
        Partner = Partner,
        Id = item.Str("id") ?? throw PartnerApiException.UnexpectedShape(Partner, what, "booking without id"),
        // A bought subscription is listed among the bookings, with this marker; FitKit bills it apart from the visits.
        Kind = item.Str("booking_behavior") == "monthly" ? PartnerCheckInKind.Subscription : PartnerCheckInKind.Visit,
        Date = item.Date("date") ?? throw PartnerApiException.UnexpectedShape(Partner, what, "booking without date"),
        MemberName = item.Str("user_name") ?? "",
        MemberEmail = item.Str("user_email") is { Length: > 0 } email ? email : null,
        Activity = item.Localized("activity", _options.Language),
    };

    private static IReadOnlyList<string> Sites(IEnumerable<string> siteIds)
    {
        ArgumentNullException.ThrowIfNull(siteIds);
        var list = siteIds.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct().ToList();
        return list.Count > 0 ? list : throw new ArgumentException("Give at least one site id.", nameof(siteIds));
    }

    // The OAuth "error" code of a JSON error body, if any.
    private static string? OAuthErrorCode(PartnerResponse response)
    {
        try
        {
            using var doc = JsonDocument.Parse(response.Body);
            return doc.RootElement.Str("error");
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
