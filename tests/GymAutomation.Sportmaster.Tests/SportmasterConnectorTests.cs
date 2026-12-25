using System.Net;
using GymAutomation.Testing;

namespace GymAutomation.Sportmaster.Tests;

public class SportmasterConnectorTests
{
    private const string LoginOk = """{"accessToken":"tok-1","token_type":"Bearer","refreshToken":"r","ability":[],"data":{"id":1,"type":2}}""";

    private static string Visit(int id, string date, string first = "Test", string last = "Member") => $$"""
        {"id":{{id}},"price_visit":100,"created_at":"{{date}}T08:12:51.000000Z","complex_id":1,"user_id":{{id + 1000}},
         "date_na_poseta":"{{date}}","get_complex":{"id":1,"companyname":"Gym"},
         "get_user":{"id":{{id + 1000}},"firstname":"{{first}}","lastname":"{{last}}","phone":"070000000"} }
        """;

    private static string Page(int page, int lastPage, int total, params string[] visits) =>
        $$"""{"current_page":{{page}},"data":[{{string.Join(',', visits)}}],"last_page":{{lastPage}},"per_page":20,"total":{{total}}}""";

    private static bool IsLogin(FakeRequest r) => r.Uri.AbsolutePath == "/api/auth/login";

    private static SportmasterConnector Connector(FakePartnerHttp http) => new(http.CreateClient());

    [Fact]
    public Task Passes_the_connector_contract() => ConnectorContract.VerifyAsync(new ConnectorContractScenario
    {
        CreateConnector = http => new SportmasterConnector(http),
        IsLoginRequest = IsLogin,
        LoginSucceeds = _ => FakePartnerHttp.Json(LoginOk),
        LoginRejected = _ => FakePartnerHttp.Json("""{"message":"These credentials do not match our records."}""", HttpStatusCode.InternalServerError),
        DataSucceeds = _ => FakePartnerHttp.Json(Page(1, 1, 1, Visit(1, "2026-01-15"))),
    });

    [Fact]
    public async Task Login_posts_the_form_with_the_web_app_origin_and_returns_a_token_without_expiry()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json(LoginOk));

        var token = await Connector(http).LoginAsync(" Gym@Example.com ", "secret");

        Assert.Equal("tok-1", token.AccessToken);
        Assert.Equal("gym@example.com", token.Account);
        Assert.Null(token.ExpiresAt);
        var login = Assert.Single(http.Requests);
        Assert.Contains("name=email\r\n\r\nGym@Example.com", login.Body);
        Assert.Equal("https://app.sportmaster.mk", login.Headers.GetValues("Origin").Single());
        Assert.Equal("en", login.Headers.AcceptLanguage.Single().Value);
    }

    [Theory]
    [InlineData("These credentials do not match our records.")]
    [InlineData("Мејлот и лозинката не се совпаѓаат со нашите записи.")]
    public async Task Wrong_password_messages_are_invalid_credentials(string message)
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json($$"""{"message":"{{message}}"}""", HttpStatusCode.InternalServerError));
        var ex = await Assert.ThrowsAsync<PartnerInvalidCredentialsException>(() => Connector(http).LoginAsync("a@b.c", "pw"));
        Assert.Equal(SportmasterConnector.PartnerName, ex.Partner);
    }

    [Fact]
    public async Task Other_server_errors_at_login_are_transient_api_errors_not_a_wrong_password()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json("""{"message":"Server Error"}""", HttpStatusCode.InternalServerError));
        var ex = await Assert.ThrowsAsync<PartnerApiException>(() => Connector(http).LoginAsync("a@b.c", "pw"));
        Assert.True(ex.IsTransient);
        Assert.Contains("Server Error", ex.Message);
    }

    [Fact]
    public async Task A_500_carrying_a_junk_access_token_is_never_returned_as_a_token()
    {
        // Seen live with a missing password: HTTP 500 whose body still holds "accessToken":"a".
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json("""{"message":"Server Error","accessToken":"a","data":{"type":2}}""", HttpStatusCode.InternalServerError));
        var ex = await Assert.ThrowsAsync<PartnerApiException>(() => Connector(http).LoginAsync("a@b.c", "pw"));
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
    }

    [Fact]
    public async Task Missing_origin_403_is_an_api_error()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json("""{"msg":"error","message":"Forbidden Access!"}""", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<PartnerApiException>(() => Connector(http).LoginAsync("a@b.c", "pw"));
        Assert.False(ex.IsTransient);
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    [Fact]
    public async Task Two_factor_challenge_is_reported_as_such()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json("""{"two_factor":true,"message":"Code sent"}"""));
        var ex = await Assert.ThrowsAsync<PartnerTwoFactorRequiredException>(() => Connector(http).LoginAsync("a@b.c", "pw"));
        Assert.Contains("two-step", ex.Message);
    }

    [Fact]
    public async Task Member_accounts_are_not_supported()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json("""{"accessToken":"tok","data":{"id":5,"type":1}}"""));
        await Assert.ThrowsAsync<PartnerAccountNotSupportedException>(() => Connector(http).LoginAsync("a@b.c", "pw"));
    }

    [Fact]
    public async Task Reads_all_pages_with_the_range_filter_and_maps_visits()
    {
        var http = new FakePartnerHttp(r => r.Body.Contains("name=page\r\n\r\n1")
            ? FakePartnerHttp.Json(Page(1, 2, 3, Visit(3, "2026-11-02"), Visit(2, "2026-11-01")))
            : FakePartnerHttp.Json(Page(2, 2, 3, Visit(1, "2026-11-01", "Тест", "Членка"))));

        var visits = await Connector(http).CreateClient("tok-1").GetCheckInsAsync(DateRange.Month(2026, 11));

        Assert.Equal(["1", "2", "3"], visits.Select(v => v.Id));
        var first = visits[0];
        Assert.Equal(SportmasterConnector.PartnerName, first.Partner);
        Assert.Equal(new DateOnly(2026, 11, 1), first.Date);
        Assert.Equal("Тест Членка", first.MemberName);
        Assert.Equal("1001", first.MemberId);
        Assert.Equal("070000000", first.MemberPhone);
        Assert.Equal(100m, first.Price);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 8, 12, 51, TimeSpan.Zero), first.CheckedInAt);

        var query = http.Requests[0];
        Assert.Equal(HttpMethod.Post, query.Method);
        Assert.Equal("/api/sport-facilities/visits", query.Uri.AbsolutePath);
        Assert.Equal("tok-1", query.BearerToken);
        Assert.Contains("name=filter_date_type\r\n\r\n2", query.Body);
        Assert.Contains("name=date_from\r\n\r\n2026-11-01", query.Body);
        Assert.Contains("name=date_to\r\n\r\n2026-11-30", query.Body);
        Assert.Equal(2, http.Requests.Count);
        Assert.DoesNotContain(http.Requests, IsLogin);
    }

    [Fact]
    public async Task Fewer_rows_than_the_reported_total_is_an_error_not_a_partial_list()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json(Page(1, 1, 5, Visit(1, "2026-12-08"))));
        await Assert.ThrowsAsync<PartnerApiException>(() => Connector(http).CreateClient("t").GetCheckInsAsync(DateRange.Day(new DateOnly(2026, 12, 8))));
    }

    [Fact]
    public async Task Changed_response_shape_is_an_api_error()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json("""{"visits":[]}"""));
        var ex = await Assert.ThrowsAsync<PartnerApiException>(() => Connector(http).CreateClient("t").GetCheckInsAsync(DateRange.Day(new DateOnly(2026, 12, 8))));
        Assert.Contains("unexpected shape", ex.Message);
    }

    [Fact]
    public async Task Unauthenticated_answer_on_a_read_means_the_token_was_rejected()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json("""{"message":"Unauthenticated."}""", HttpStatusCode.Unauthorized));
        Assert.False(await Connector(http).IsTokenValidAsync("old"));
    }

    [Fact]
    public async Task Revocation_is_not_offered_yet()
    {
        var connector = Connector(new FakePartnerHttp(_ => throw new InvalidOperationException()));
        Assert.False(connector.SupportsTokenRevocation);
        await Assert.ThrowsAsync<NotSupportedException>(() => connector.RevokeTokenAsync("t"));
    }
}
