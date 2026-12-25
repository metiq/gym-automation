using System.Net;
using System.Text.Json;
using GymAutomation.Testing;

namespace GymAutomation.Tests;

public class ConnectorRulesTests
{
    private static readonly DateRange Jan15 = DateRange.Day(new DateOnly(2026, 1, 15));

    [Fact]
    public Task A_third_party_provider_written_against_the_base_class_passes_the_contract() =>
        ConnectorContract.VerifyAsync(FakeConnector.Scenario);

    [Fact]
    public async Task Contract_reports_every_broken_rule()
    {
        // A provider that maps a wrong password to a generic error breaks the contract.
        var broken = FakeConnector.Scenario;
        var scenario = new ConnectorContractScenario
        {
            CreateConnector = broken.CreateConnector,
            IsLoginRequest = broken.IsLoginRequest,
            LoginSucceeds = broken.LoginSucceeds,
            LoginRejected = _ => FakePartnerHttp.Status(HttpStatusCode.BadRequest),
            DataSucceeds = broken.DataSucceeds,
        };
        var ex = await Assert.ThrowsAsync<ConnectorContractException>(() => ConnectorContract.VerifyAsync(scenario));
        Assert.Contains("PartnerInvalidCredentialsException", ex.Message);
    }

    [Fact]
    public async Task Login_returns_a_normalised_token_with_expiry_from_the_partner()
    {
        var time = new FixedTime(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero));
        var http = new FakePartnerHttp(_ => FakeConnector.LoginOk("tok-9", expiresIn: 3600));

        var token = await new FakeConnector(http.CreateClient(), time).LoginAsync("  Gym@Example.COM ", "pw");

        Assert.Equal("fake", token.Partner);
        Assert.Equal("gym@example.com", token.Account);
        Assert.Equal("tok-9", token.AccessToken);
        Assert.Equal(time.Now, token.IssuedAt);
        Assert.Equal(time.Now.AddHours(1), token.ExpiresAt);
        Assert.DoesNotContain("tok-9", token.ToString());
    }

    [Fact]
    public async Task Token_mode_rejection_throws_without_any_login()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Status(HttpStatusCode.Unauthorized));
        var client = new FakeConnector(http.CreateClient()).CreateClient("stored-token");

        await Assert.ThrowsAsync<PartnerTokenRejectedException>(() => client.GetCheckInsAsync(Jan15));
        Assert.DoesNotContain(http.Requests, FakeConnector.IsLogin);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task Auto_login_logs_in_before_use_when_the_stored_token_has_expired()
    {
        var time = new FixedTime(new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero));
        var store = new InMemoryTokenStore();
        await store.SetAsync(new PartnerToken("fake", "a@b.c", "expired", time.Now.AddDays(-30), expiresAt: time.Now.AddSeconds(30)));
        var http = new FakePartnerHttp(r => FakeConnector.IsLogin(r) ? FakeConnector.LoginOk("fresh") : FakeConnector.Rows("2026-01-15"));

        await new FakeConnector(http.CreateClient(), time).CreateClient(new PartnerCredentials("a@b.c", "pw"), store).GetCheckInsAsync(Jan15);

        // Expiring within the one-minute margin counts as expired: login first, no wasted 401 round trip.
        Assert.Equal(["/login", "/visits"], http.Requests.Select(r => r.Uri.AbsolutePath));
        Assert.Equal("fresh", http.Requests[1].BearerToken);
        Assert.Equal("fresh", (await store.GetAsync("fake", "a@b.c"))!.AccessToken);
    }

    [Fact]
    public async Task Auto_login_gives_up_after_one_new_login_when_the_fresh_token_is_also_rejected()
    {
        var http = new FakePartnerHttp(r => FakeConnector.IsLogin(r) ? FakeConnector.LoginOk() : FakePartnerHttp.Status(HttpStatusCode.Unauthorized));
        var client = new FakeConnector(http.CreateClient()).CreateClient(new PartnerCredentials("a@b.c", "pw"));

        var ex = await Assert.ThrowsAsync<PartnerTokenRejectedException>(() => client.GetCheckInsAsync(Jan15));
        Assert.Contains("freshly issued", ex.Message);
        Assert.Equal(2, http.Requests.Count(FakeConnector.IsLogin));
    }

    [Fact]
    public async Task Parallel_requests_of_one_auto_login_client_share_a_single_login()
    {
        var http = new FakePartnerHttp(r => FakeConnector.IsLogin(r) ? FakeConnector.LoginOk() : FakeConnector.Rows("2026-01-15"));
        var client = new FakeConnector(http.CreateClient()).CreateClient(new PartnerCredentials("a@b.c", "pw"));

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => client.GetCheckInsAsync(Jan15)));

        Assert.Equal(1, http.Requests.Count(FakeConnector.IsLogin));
    }

    [Fact]
    public async Task Two_accounts_through_one_connector_never_mix_tokens()
    {
        // Each login returns a token named after the user; each read answers with a row whose id is the token it saw.
        var http = new FakePartnerHttp(r =>
        {
            if (FakeConnector.IsLogin(r))
                return FakeConnector.LoginOk("tok-" + JsonDocument.Parse(r.Body).RootElement.GetProperty("username").GetString());
            return FakePartnerHttp.Json($$"""{"rows":[{"id":"{{r.BearerToken}}","date":"2026-01-15"}]}""");
        });
        var connector = new FakeConnector(http.CreateClient());
        var store = new InMemoryTokenStore();
        var a = connector.CreateClient(new PartnerCredentials("a", "pw"), store);
        var b = connector.CreateClient(new PartnerCredentials("b", "pw"), store);
        var t = connector.CreateClient("tok-t");

        var reads = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => (i % 3) switch
        {
            0 => a.GetCheckInsAsync(Jan15).ContinueWith(x => ("tok-a", x.Result)),
            1 => b.GetCheckInsAsync(Jan15).ContinueWith(x => ("tok-b", x.Result)),
            _ => t.GetCheckInsAsync(Jan15).ContinueWith(x => ("tok-t", x.Result)),
        }));

        Assert.All(reads, r => Assert.Equal(r.Item1, Assert.Single(r.Item2).Id));
    }

    [Fact]
    public async Task A_row_outside_the_requested_range_is_an_error_not_a_silent_extra()
    {
        var http = new FakePartnerHttp(_ => FakeConnector.Rows("2026-01-15", "2026-01-16"));
        var ex = await Assert.ThrowsAsync<PartnerApiException>(() => new FakeConnector(http.CreateClient()).CreateClient("t").GetCheckInsAsync(Jan15));
        Assert.Contains("2026-01-16", ex.Message);
    }

    [Fact]
    public async Task Rows_are_returned_sorted_by_date()
    {
        var http = new FakePartnerHttp(_ => FakeConnector.Rows("2026-01-03", "2026-01-01", "2026-01-02"));
        var rows = await new FakeConnector(http.CreateClient()).CreateClient("t").GetCheckInsAsync(DateRange.Month(2026, 1));
        Assert.Equal(["2026-01-01", "2026-01-02", "2026-01-03"], rows.Select(r => r.Date.ToString("yyyy-MM-dd")));
    }

    [Fact]
    public async Task A_provider_returning_another_partners_rows_is_a_programming_error()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Json("""{"rows":[{"partner":"other","id":"1","date":"2026-01-15"}]}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new FakeConnector(http.CreateClient()).CreateClient("t").GetCheckInsAsync(Jan15));
    }

    [Fact]
    public async Task Network_failure_is_a_transient_api_error()
    {
        var http = new FakePartnerHttp(_ => throw new HttpRequestException("connection refused"));
        var ex = await Assert.ThrowsAsync<PartnerApiException>(() => new FakeConnector(http.CreateClient()).IsTokenValidAsync("t"));
        Assert.True(ex.IsTransient);
        Assert.Null(ex.StatusCode);
    }

    [Fact]
    public async Task Revoking_an_already_invalid_token_counts_as_revoked()
    {
        var http = new FakePartnerHttp(_ => FakePartnerHttp.Status(HttpStatusCode.Unauthorized));
        await new FakeConnector(http.CreateClient(), revocable: true).RevokeTokenAsync("t");
        Assert.Equal("/logout", Assert.Single(http.Requests).Uri.AbsolutePath);
    }

    [Fact]
    public async Task Revoke_on_a_partner_without_support_throws_NotSupported()
    {
        var http = new FakePartnerHttp(_ => throw new InvalidOperationException("no request expected"));
        await Assert.ThrowsAsync<NotSupportedException>(() => new FakeConnector(http.CreateClient()).RevokeTokenAsync("t"));
    }

    [Theory]
    [InlineData("", "pw")]
    [InlineData("  ", "pw")]
    [InlineData("user", "")]
    public async Task Blank_username_or_empty_password_is_an_argument_error_before_any_request(string user, string password)
    {
        var http = new FakePartnerHttp(_ => throw new InvalidOperationException("no request expected"));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => new FakeConnector(http.CreateClient()).LoginAsync(user, password));
        Assert.Empty(http.Requests);
    }
}

public class SecretHandlingTests
{
    [Fact]
    public void Token_and_credentials_print_without_secrets()
    {
        Assert.DoesNotContain("s3cret-token", new PartnerToken("p", "a", "s3cret-token", DateTimeOffset.UtcNow, null).ToString());
        Assert.DoesNotContain("s3cret-pass", new PartnerCredentials("user", "s3cret-pass").ToString());
        Assert.DoesNotContain("s3cret-token", new PartnerLoginResult("s3cret-token", TimeSpan.FromHours(1)).ToString());
    }

    [Fact]
    public void Token_round_trips_through_System_Text_Json()
    {
        var token = new PartnerToken("fitkit", "a@b.c", "tok", new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 12, 10, 8, 0, 0, TimeSpan.Zero));
        var copy = JsonSerializer.Deserialize<PartnerToken>(JsonSerializer.Serialize(token))!;
        Assert.Equal((token.Partner, token.Account, token.AccessToken, token.IssuedAt, token.ExpiresAt), (copy.Partner, copy.Account, copy.AccessToken, copy.IssuedAt, copy.ExpiresAt));
    }

    [Fact]
    public void Expiry_honours_the_margin()
    {
        var now = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        var token = new PartnerToken("p", "a", "t", now, now.AddMinutes(5));
        Assert.False(token.IsExpired(now));
        Assert.True(token.IsExpired(now, TimeSpan.FromMinutes(5)));
        Assert.False(new PartnerToken("p", "a", "t", now, null).IsExpired(now.AddYears(10)));
    }
}
