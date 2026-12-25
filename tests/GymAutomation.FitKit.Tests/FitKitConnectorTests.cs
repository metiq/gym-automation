using System.Net;
using System.Web;
using GymAutomation.Testing;

namespace GymAutomation.FitKit.Tests;

public class FitKitConnectorTests
{
    private const string LoginOk = """{"access_token":"fk-1","expires_in":31536000,"token_type":"Bearer","scope":"read write auth"}""";
    private const string Manager = """{"results":[{"id":"c1","company_sites":[{"id":"site-a"},{"id":"site-b"}]}]}""";

    private static string Booking(string id, string date, string status = "completed") => $$"""
        {"id":"{{id}}","user_name":"Test Member","user_email":"member@example.com","code":"AB123",
         "activity":{"en":"Gym","mk":"Теретана"},"category":{"en":"Fitness"},"date":"{{date}}","status":"{{status}}"}
        """;

    private static string Page(int count, string? next, params string[] bookings) =>
        $$"""{"count":{{count}},"next":{{(next is null ? "null" : $"\"{next}\"")}},"previous":null,"results":[{{string.Join(',', bookings)}}]}""";

    private static bool IsLogin(FakeRequest r) => r.Uri.AbsolutePath == "/api/v1/auth/token/";

    private static FitKitConnector Connector(FakePartnerHttp http, string language = "en") => new(http.CreateClient(), new FitKitOptions { Language = language });

    [Fact]
    public Task Passes_the_connector_contract() => ConnectorContract.VerifyAsync(new ConnectorContractScenario
    {
        CreateConnector = http => new FitKitConnector(http),
        IsLoginRequest = IsLogin,
        LoginSucceeds = _ => FakePartnerHttp.Json(LoginOk),
        LoginRejected = _ => FakePartnerHttp.Json("""{"detail":"Authentication credentials were not provided."}""", HttpStatusCode.Unauthorized),
        DataSucceeds = r => r.Uri.AbsolutePath switch
        {
            "/api/v1/companies/manager/" => FakePartnerHttp.Json("""{"results":[{"id":"c1","company_sites":[{"id":"s1"}]}]}"""),
            "/api/v1/users/me/" => FakePartnerHttp.Json("""{"id":"u1"}"""),
            _ => FakePartnerHttp.Json(Page(1, null, Booking("b1", "2026-01-15"))),
        },
    });

    [Fact]
    public async Task Login_sends_a_buffered_password_grant_checks_the_account_and_returns_a_one_year_token()
    {
        var http = new FakePartnerHttp(r => IsLogin(r) ? FakePartnerHttp.Json(LoginOk) : FakePartnerHttp.Json(Manager));

        var token = await Connector(http).LoginAsync(" Gym@Example.com ", "secret");

        Assert.Equal("fk-1", token.AccessToken);
        Assert.Equal(TimeSpan.FromDays(365), token.ExpiresAt - token.IssuedAt);

        var login = http.Requests[0];
        Assert.Contains("\"username\":\"gym@example.com\"", login.Body);
        Assert.Contains("\"grant_type\":\"password\"", login.Body);
        Assert.NotNull(login.ContentLength); // the server rejects chunked bodies
        Assert.Equal("fitkit-web", login.Headers.GetValues("Fitkit-Origin").Single());

        var check = http.Requests[1];
        Assert.Equal("/api/v1/companies/manager/", check.Uri.AbsolutePath);
        Assert.Equal("fk-1", check.BearerToken);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{"detail":"Authentication credentials were not provided."}""")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"Invalid credentials given."}""")]
    public async Task Refused_logins_are_invalid_credentials(HttpStatusCode status, string body)
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json(body, status));
        await Assert.ThrowsAsync<PartnerInvalidCredentialsException>(() => Connector(http).LoginAsync("a@b.c", "pw"));
    }

    [Fact]
    public async Task Other_bad_requests_at_login_are_api_errors()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json("""{"error":"invalid_client"}""", HttpStatusCode.BadRequest));
        var ex = await Assert.ThrowsAsync<PartnerApiException>(() => Connector(http).LoginAsync("a@b.c", "pw"));
        Assert.Contains("invalid_client", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"results":[{"id":"c1","company_sites":[]}]}""")]
    [InlineData(HttpStatusCode.Forbidden, """{"detail":"You do not have permission to perform this action."}""")]
    public async Task Accounts_that_manage_no_site_are_not_supported(HttpStatusCode status, string managerBody)
    {
        var http = new FakePartnerHttp(r => IsLogin(r) ? FakePartnerHttp.Json(LoginOk) : FakePartnerHttp.Json(managerBody, status));
        await Assert.ThrowsAsync<PartnerAccountNotSupportedException>(() => Connector(http).LoginAsync("a@b.c", "pw"));
    }

    [Fact]
    public async Task Discovers_sites_and_reads_every_page_of_completed_bookings()
    {
        var http = new FakePartnerHttp(r =>
        {
            var q = HttpUtility.ParseQueryString(r.Uri.Query);
            return r.Uri.AbsolutePath switch
            {
                "/api/v1/companies/manager/" => FakePartnerHttp.Json(Manager),
                "/api/v1/company_sites/site-a/bookings/" when q["page"] == "1" => FakePartnerHttp.Json(Page(3, "https://x/?page=2", Booking("a2", "2026-11-02"), Booking("a1", "2026-11-01"))),
                "/api/v1/company_sites/site-a/bookings/" => FakePartnerHttp.Json(Page(3, null, Booking("a3", "2026-11-03"))),
                "/api/v1/company_sites/site-b/bookings/" => FakePartnerHttp.Json(Page(0, null)),
                _ => throw new InvalidOperationException(r.Uri.ToString()),
            };
        });

        var checkIns = await Connector(http).CreateClient("fk-1").GetCheckInsAsync(DateRange.Month(2026, 11));

        Assert.Equal(["a1", "a2", "a3"], checkIns.Select(c => c.Id));
        Assert.All(checkIns, c => Assert.Equal(FitKitConnector.PartnerName, c.Partner));
        Assert.Equal("Gym", checkIns[0].Activity);
        Assert.Equal("member@example.com", checkIns[0].MemberEmail);
        Assert.Null(checkIns[0].Price);

        var bookings = http.Requests.First(r => r.Uri.AbsolutePath.Contains("/bookings/"));
        var query = HttpUtility.ParseQueryString(bookings.Uri.Query);
        Assert.Equal("completed", query["status"]);
        Assert.Equal("2026-11-01", query["start_date"]);
        Assert.Equal("2026-11-30", query["end_date"]);
        Assert.All(http.Requests, r => Assert.Equal("fk-1", r.BearerToken));
        Assert.All(http.Requests, r => Assert.EndsWith("/", r.Uri.AbsolutePath));
    }

    [Fact]
    public async Task Given_sites_skip_discovery_and_language_picks_activity_name()
    {
        var http = new FakePartnerHttp(r => r.Uri.AbsolutePath == "/api/v1/company_sites/site-x/bookings/"
            ? FakePartnerHttp.Json(Page(1, null, Booking("x1", "2026-12-08")))
            : throw new InvalidOperationException(r.Uri.ToString()));

        var checkIns = await Connector(http, "mk").CreateClient("fk-1", ["site-x"]).GetCheckInsAsync(DateRange.Day(new DateOnly(2026, 12, 8)));

        Assert.Equal("Теретана", Assert.Single(checkIns).Activity);
    }

    [Fact]
    public async Task Bookings_that_are_not_completed_are_left_out_without_failing_the_count_check()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json(Page(2, null, Booking("ok", "2026-12-08"), Booking("p", "2026-12-08", "pending"))));
        var checkIns = await Connector(http).CreateClient("t", ["s"]).GetCheckInsAsync(DateRange.Day(new DateOnly(2026, 12, 8)));
        Assert.Equal("ok", Assert.Single(checkIns).Id);
    }

    [Fact]
    public async Task A_monthly_booking_is_a_subscription_and_every_other_one_a_visit()
    {
        static string WithBehavior(string id, string behavior) => Booking(id, "2026-11-10").Replace("\"status\"", $"\"booking_behavior\":\"{behavior}\",\"status\"");
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json(Page(3, null, WithBehavior("m", "monthly"), WithBehavior("s", "standard"), Booking("u", "2026-11-10"))));

        var checkIns = await Connector(http).CreateClient("t", ["s"]).GetCheckInsAsync(DateRange.Month(2026, 11));

        Assert.Equal(PartnerCheckInKind.Subscription, checkIns.Single(c => c.Id == "m").Kind);
        Assert.All(checkIns.Where(c => c.Id != "m"), c => Assert.Equal(PartnerCheckInKind.Visit, c.Kind));
    }

    [Fact]
    public async Task Lists_managed_sites_for_a_token()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json(Manager));
        Assert.Equal(["site-a", "site-b"], await Connector(http).GetManagedSiteIdsAsync("fk-1"));
    }

    [Fact]
    public void An_empty_site_list_is_an_argument_error() =>
        Assert.Throws<ArgumentException>(() => Connector(new FakePartnerHttp(_ => throw new InvalidOperationException())).CreateClient("t", [" "]));
}
