using System.Text.Json;
using GymAutomation.Internal;

namespace GymAutomation.Sportmaster;

/// <summary>Endpoints of the Sportmaster portal. The defaults are the production portal.</summary>
public sealed class SportmasterOptions
{
    /// <summary>Base address of the API.</summary>
    public Uri ApiBaseUrl { get; set; } = new("https://api-rest-web-v1.sportmaster.mk/api/");

    /// <summary>The web app's address. The API refuses requests (403) that do not carry it as Origin.</summary>
    public Uri WebAppUrl { get; set; } = new("https://app.sportmaster.mk/");
}

/// <summary>
/// Reads visits from the Sportmaster facility portal (app.sportmaster.mk), the same data as its "Visits" screen.
/// Log in with the gym's facility account.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Tokens: Sportmaster reports no expiry (<see cref="PartnerToken.ExpiresAt"/> is null). Tokens observed so far stay
/// valid for days, and logging in again does not invalidate earlier tokens. There is no refresh.</item>
/// <item>Prices: <see cref="PartnerCheckIn.Price"/> is the per-visit amount in MKD.</item>
/// <item>Revocation: not supported yet (the portal's logout has not been verified to affect only one token).</item>
/// </list>
/// </remarks>
public sealed class SportmasterConnector : PartnerConnector
{
    /// <summary>The partner name: <c>sportmaster</c>.</summary>
    public const string PartnerName = "sportmaster";

    private const int MaxPages = 1000;
    private const int FacilityAccountType = 2;

    // Wrong email or password: HTTP 500 with this message (English with Accept-Language: en, Macedonian otherwise).
    private static readonly string[] InvalidCredentialsMessages = ["credentials do not match", "не се совпаѓаат"];

    private readonly SportmasterOptions _options;

    /// <summary>Uses one shared <see cref="HttpClient"/> (see <see cref="PartnerConnector"/> for how to configure it).</summary>
    public SportmasterConnector(HttpClient httpClient, SportmasterOptions? options = null) : base(httpClient) =>
        _options = options ?? new SportmasterOptions();

    /// <summary>Asks <paramref name="httpClientFactory"/> for a client per request.</summary>
    public SportmasterConnector(Func<HttpClient> httpClientFactory, SportmasterOptions? options = null) : base(httpClientFactory) =>
        _options = options ?? new SportmasterOptions();

    /// <inheritdoc />
    public override string Partner => PartnerName;

    private Uri Api(string path) => new(_options.ApiBaseUrl, path);

    /// <inheritdoc />
    protected override void ConfigureRequest(HttpRequestMessage request)
    {
        request.Headers.TryAddWithoutValidation("Origin", _options.WebAppUrl.GetLeftPart(UriPartial.Authority));
        request.Headers.Referrer = _options.WebAppUrl;
        request.Headers.AcceptLanguage.ParseAdd("en");
    }

    /// <inheritdoc />
    protected override async Task<PartnerLoginResult> LoginCoreAsync(PartnerAnonymousSession session, PartnerCredentials credentials, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Api("auth/login"))
        {
            Content = Form(("email", credentials.Username.Trim()), ("password", credentials.Password)),
        };
        var response = await session.SendAsync(request, "login", cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var message = response.ErrorMessage();
            if (message is not null && InvalidCredentialsMessages.Any(m => message.Contains(m, StringComparison.OrdinalIgnoreCase)))
                throw new PartnerInvalidCredentialsException(Partner, "Sportmaster did not accept the username or password.");
            throw response.ToApiException();
        }

        var json = response.ReadJson();
        if (json.Truthy("two_factor"))
            throw new PartnerTwoFactorRequiredException(Partner, "This Sportmaster account uses two-step verification, which this library cannot complete. Turn it off for the account or use one without it.");

        var token = json.Str("accessToken") is { Length: > 0 } t ? t : throw PartnerApiException.UnexpectedShape(Partner, "login", "no accessToken");
        if (json.Prop("data")?.Int("type") is { } type && type != FacilityAccountType)
            throw new PartnerAccountNotSupportedException(Partner, $"This Sportmaster account is not a facility account (type {type}). Log in with the gym's facility account.");

        return new PartnerLoginResult(token, expiresIn: null);
    }

    /// <inheritdoc />
    protected override async Task VerifyAccessCoreAsync(PartnerSession session, CancellationToken cancellationToken) =>
        // One page of today's visits: the cheapest authorized call the facility role can make.
        await ReadPageAsync(session, DateRange.Day(DateOnly.FromDateTime(DateTime.UtcNow)), page: 1, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    protected override async Task<IReadOnlyList<PartnerCheckIn>> GetCheckInsCoreAsync(PartnerSession session, DateRange range, CancellationToken cancellationToken)
    {
        var byId = new Dictionary<string, PartnerCheckIn>();
        int? expected = null;

        for (int page = 1, lastPage = 1; page <= lastPage; page++)
        {
            if (page > MaxPages) throw new PartnerApiException(Partner, $"Sportmaster visits for {range} ran past {MaxPages} pages.");

            var what = PageDescription(range, page);
            var json = await ReadPageAsync(session, range, page, cancellationToken).ConfigureAwait(false);

            if (json.Prop("data") is not { ValueKind: JsonValueKind.Array } items) throw PartnerApiException.UnexpectedShape(Partner, what, "no data array");
            lastPage = json.Int("last_page") ?? throw PartnerApiException.UnexpectedShape(Partner, what, "no last_page");
            expected ??= json.Int("total");

            foreach (var item in items.EnumerateArray())
            {
                var visit = Map(item, what);
                byId[visit.Id] = visit; // new visits arriving mid-paging can shift rows between pages
            }
        }

        if (expected is { } total && byId.Count < total)
            throw new PartnerApiException(Partner, $"Sportmaster reported {total} visits for {range} but only {byId.Count} could be read.");

        return [.. byId.Values];
    }

    private Task<JsonElement> ReadPageAsync(PartnerSession session, DateRange range, int page, CancellationToken cancellationToken) =>
        // filter_date_type 2 = date range (inclusive); 1 would be month + year.
        session.SendForJsonAsync(() => new HttpRequestMessage(HttpMethod.Post, Api("sport-facilities/visits"))
        {
            Content = Form(
                ("search", ""),
                ("page", page.ToString()),
                ("filter_date_type", "2"),
                ("date_from", range.From.ToString("yyyy-MM-dd")),
                ("date_to", range.To.ToString("yyyy-MM-dd")),
                ("pricevisit", "0")),
        }, PageDescription(range, page), cancellationToken);

    private static string PageDescription(DateRange range, int page) => $"visits {range} page {page}";

    private PartnerCheckIn Map(JsonElement item, string what)
    {
        var user = item.Prop("get_user");
        var name = string.Join(' ', new[] { user?.Str("firstname"), user?.Str("lastname") }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
        return new PartnerCheckIn
        {
            Partner = Partner,
            Id = item.Str("id") ?? throw PartnerApiException.UnexpectedShape(Partner, what, "visit without id"),
            Date = item.Date("date_na_poseta") ?? item.Date("created_at") ?? throw PartnerApiException.UnexpectedShape(Partner, what, "visit without date"),
            CheckedInAt = item.Timestamp("created_at"),
            MemberName = name.Length > 0 ? name : user?.Str("companyname") ?? "",
            MemberId = item.Str("user_id") ?? user?.Str("id"),
            MemberPhone = user?.Str("phone") is { Length: > 0 } phone ? phone : null,
            Price = item.Dec("price_visit"),
        };
    }

    private static MultipartFormDataContent Form(params (string Name, string Value)[] fields)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, value) in fields) form.Add(new StringContent(value), name);
        return form;
    }
}
