using System.Net;
using System.Text;
using System.Text.Json;
using GymAutomation.Testing;

namespace GymAutomation.Tests;

/// <summary>
/// A minimal third-party provider, written only against the public base class, as an external developer would.
/// Login: POST /login {"username","password"} -> {"token","expires_in"}. Reads: GET /me, GET /visits?from&amp;to -> {"rows":[{"id","date"}]}.
/// </summary>
public sealed class FakeConnector : PartnerConnector
{
    private readonly TimeProvider? _time;

    public FakeConnector(Func<HttpClient> httpClientFactory) : base(httpClientFactory) { }

    public FakeConnector(HttpClient httpClient, TimeProvider? time = null, bool revocable = false) : base(httpClient)
    {
        _time = time;
        SupportsTokenRevocation = revocable;
    }

    public override string Partner => "fake";

    public override bool SupportsTokenRevocation { get; }

    protected override TimeProvider TimeProvider => _time ?? base.TimeProvider;

    private static Uri Api(string path) => new("https://fake.test/" + path);

    protected override async Task<PartnerLoginResult> LoginCoreAsync(PartnerAnonymousSession session, PartnerCredentials credentials, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(new { username = credentials.Username, password = credentials.Password });
        var response = await session.SendAsync(new HttpRequestMessage(HttpMethod.Post, Api("login")) { Content = new StringContent(body, Encoding.UTF8, "application/json") }, "login", cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new PartnerInvalidCredentialsException(Partner, "Wrong username or password.");
        if (!response.IsSuccessStatusCode) throw response.ToApiException();
        var json = response.ReadJson();
        return new PartnerLoginResult(json.GetProperty("token").GetString()!, json.TryGetProperty("expires_in", out var e) ? TimeSpan.FromSeconds(e.GetInt32()) : null);
    }

    protected override Task VerifyAccessCoreAsync(PartnerSession session, CancellationToken cancellationToken) =>
        session.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, Api("me")), "account", cancellationToken);

    protected override async Task<IReadOnlyList<PartnerCheckIn>> GetCheckInsCoreAsync(PartnerSession session, DateRange range, CancellationToken cancellationToken)
    {
        var json = await session.SendForJsonAsync(() => new HttpRequestMessage(HttpMethod.Get, Api($"visits?from={range.From:yyyy-MM-dd}&to={range.To:yyyy-MM-dd}")), "visits", cancellationToken);
        return [.. json.GetProperty("rows").EnumerateArray().Select(r => new PartnerCheckIn
        {
            Partner = r.TryGetProperty("partner", out var p) ? p.GetString()! : Partner,
            Id = r.GetProperty("id").GetString()!,
            Date = DateOnly.Parse(r.GetProperty("date").GetString()!),
            MemberName = "",
        })];
    }

    protected override Task RevokeTokenCoreAsync(PartnerSession session, CancellationToken cancellationToken) =>
        session.SendAsync(() => new HttpRequestMessage(HttpMethod.Post, Api("logout")), "logout", cancellationToken);

    // ---- fake partner responses

    public static bool IsLogin(FakeRequest r) => r.Uri.AbsolutePath == "/login";

    public static HttpResponseMessage LoginOk(string token = "tok-1", int? expiresIn = null) =>
        FakePartnerHttp.Json(expiresIn is { } e ? $$"""{"token":"{{token}}","expires_in":{{e}}}""" : $$"""{"token":"{{token}}"}""");

    public static HttpResponseMessage Rows(params string[] dates) =>
        FakePartnerHttp.Json("""{"rows":[""" + string.Join(',', dates.Select((d, i) => $$"""{"id":"{{i + 1}}","date":"{{d}}"}""")) + "]}");

    public static ConnectorContractScenario Scenario => new()
    {
        CreateConnector = http => new FakeConnector(http),
        IsLoginRequest = IsLogin,
        LoginSucceeds = _ => LoginOk(),
        LoginRejected = _ => FakePartnerHttp.Status(HttpStatusCode.Unauthorized),
        DataSucceeds = r => r.Uri.AbsolutePath == "/visits" ? Rows("2026-01-15") : FakePartnerHttp.Json("{}"),
    };
}

/// <summary>A clock stopped at one moment.</summary>
public sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}
