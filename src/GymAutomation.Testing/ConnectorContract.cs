using System.Net;

namespace GymAutomation.Testing;

/// <summary>Describes, for one connector, which fake responses mean what. Used by <see cref="ConnectorContract"/>.</summary>
public sealed class ConnectorContractScenario
{
    /// <summary>Creates the connector under test over the given client.</summary>
    public required Func<HttpClient, IPartnerConnector> CreateConnector { get; init; }

    /// <summary>Whether a request is the connector's login request.</summary>
    public required Func<FakeRequest, bool> IsLoginRequest { get; init; }

    /// <summary>The partner's answer to a successful login.</summary>
    public required Func<FakeRequest, HttpResponseMessage> LoginSucceeds { get; init; }

    /// <summary>The partner's answer to a wrong username or password.</summary>
    public required Func<FakeRequest, HttpResponseMessage> LoginRejected { get; init; }

    /// <summary>The partner's answer to any other request made with a valid token (account checks, check-in pages).</summary>
    public required Func<FakeRequest, HttpResponseMessage> DataSucceeds { get; init; }

    /// <summary>Range passed to <see cref="IPartnerClient.GetCheckInsAsync"/>; <see cref="DataSucceeds"/> rows must fall inside it.</summary>
    public DateRange Range { get; init; } = DateRange.Day(new DateOnly(2026, 1, 15));

    /// <summary>Username used for login checks. Given with spaces and capitals to check normalisation.</summary>
    public string Username { get; init; } = " Contract.User@Example.com ";

    /// <summary>Password used for login checks; it must never appear in messages.</summary>
    public string Password { get; init; } = "contract-password-7f3a";
}

/// <summary>A connector broke one or more contract rules. The message lists every failed check.</summary>
public sealed class ConnectorContractException(string message) : Exception(message);

/// <summary>
/// Checks that a connector follows the rules every GymAutomation provider must keep. Framework-neutral: call
/// <see cref="VerifyAsync"/> from a test; it throws <see cref="ConnectorContractException"/> listing every failure.
/// </summary>
public static class ConnectorContract
{
    private const string FixedToken = "contract-token-1b9e";
    private const string StaleToken = "contract-stale-token-44c0";

    private static readonly (string Name, Func<ConnectorContractScenario, Task> Run)[] Checks =
    [
        ("login returns a normalised token that does not print secrets", LoginReturnsToken),
        ("wrong password throws PartnerInvalidCredentialsException", LoginRejected),
        ("token mode uses the given token and never logs in", TokenModeNeverLogsIn),
        ("a rejected token throws PartnerTokenRejectedException", RejectedToken),
        ("IsTokenValidAsync: 401 is false, success is true, outage throws", TokenValidity),
        ("an outage is a transient PartnerApiException, not a login problem", Outage),
        ("auto-login logs in once and reuses the stored token", AutoLogin),
        ("auto-login replaces a rejected stored token with one new login", AutoLoginAfterRejection),
        ("revocation matches SupportsTokenRevocation", Revocation),
    ];

    /// <summary>Runs every check.</summary>
    public static async Task VerifyAsync(ConnectorContractScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        var failures = new List<string>();

        foreach (var (name, check) in Checks)
        {
            try { await check(scenario).ConfigureAwait(false); }
            catch (Exception ex) { failures.Add($"{name}: {ex.GetType().Name}: {ex.Message}"); }
        }

        if (failures.Count > 0)
            throw new ConnectorContractException($"{failures.Count} contract check(s) failed:{Environment.NewLine}- " + string.Join(Environment.NewLine + "- ", failures));
    }

    private static (FakePartnerHttp Http, IPartnerConnector Connector) Create(ConnectorContractScenario s, Func<FakeRequest, HttpResponseMessage> respond)
    {
        var http = new FakePartnerHttp(respond);
        return (http, s.CreateConnector(http.CreateClient()));
    }

    private static Func<FakeRequest, HttpResponseMessage> Normal(ConnectorContractScenario s) =>
        r => s.IsLoginRequest(r) ? s.LoginSucceeds(r) : s.DataSucceeds(r);

    private static Func<FakeRequest, HttpResponseMessage> DataOnly(ConnectorContractScenario s, Func<FakeRequest, HttpResponseMessage> data) =>
        r => s.IsLoginRequest(r) ? throw new InvalidOperationException("The connector sent a login request.") : data(r);

    // Every data request gets an empty answer with this status; a login request fails the check.
    private static IPartnerConnector ConnectorAnswering(ConnectorContractScenario s, HttpStatusCode status) =>
        Create(s, DataOnly(s, _ => FakePartnerHttp.Status(status))).Connector;

    private static async Task LoginReturnsToken(ConnectorContractScenario s)
    {
        var (http, connector) = Create(s, Normal(s));
        var token = await connector.LoginAsync(s.Username, s.Password).ConfigureAwait(false);

        Require(token.Partner == connector.Partner, $"token.Partner is '{token.Partner}', expected '{connector.Partner}'");
        Require(token.Account == PartnerConnector.NormalizeAccount(s.Username), $"token.Account is '{token.Account}', expected the normalised username");
        var logins = http.Requests.Count(s.IsLoginRequest);
        Require(logins == 1, $"expected 1 login request, saw {logins}");
        NoSecrets(token.ToString(), s, token.AccessToken);
    }

    private static async Task LoginRejected(ConnectorContractScenario s)
    {
        var (_, connector) = Create(s, r => s.IsLoginRequest(r) ? s.LoginRejected(r) : throw new InvalidOperationException("Request after a rejected login."));
        var ex = await Expect<PartnerInvalidCredentialsException>(() => connector.LoginAsync(s.Username, s.Password)).ConfigureAwait(false);
        Require(ex.Partner == connector.Partner, $"exception.Partner is '{ex.Partner}'");
        NoSecrets(ex.ToString(), s);
    }

    private static async Task TokenModeNeverLogsIn(ConnectorContractScenario s)
    {
        var (http, connector) = Create(s, DataOnly(s, s.DataSucceeds));
        var client = connector.CreateClient(FixedToken);
        await client.VerifyAccessAsync().ConfigureAwait(false);
        var rows = await client.GetCheckInsAsync(s.Range).ConfigureAwait(false);

        Require(http.Requests.Count > 0, "no request was sent");
        Require(http.Requests.All(r => r.BearerToken == FixedToken), "a request did not carry the given token as Bearer");
        Require(rows.All(r => r.Partner == connector.Partner), "a check-in has the wrong Partner");
    }

    private static async Task RejectedToken(ConnectorContractScenario s)
    {
        var client = ConnectorAnswering(s, HttpStatusCode.Unauthorized).CreateClient(FixedToken);
        var ex = await Expect<PartnerTokenRejectedException>(() => client.GetCheckInsAsync(s.Range)).ConfigureAwait(false);
        NoSecrets(ex.ToString(), s, FixedToken);
        await Expect<PartnerTokenRejectedException>(() => client.VerifyAccessAsync()).ConfigureAwait(false);
    }

    private static async Task TokenValidity(ConnectorContractScenario s)
    {
        var rejected = ConnectorAnswering(s, HttpStatusCode.Unauthorized);
        Require(!await rejected.IsTokenValidAsync(FixedToken).ConfigureAwait(false), "401 should give false");

        var (_, accepted) = Create(s, DataOnly(s, s.DataSucceeds));
        Require(await accepted.IsTokenValidAsync(FixedToken).ConfigureAwait(false), "success should give true");

        var down = ConnectorAnswering(s, HttpStatusCode.ServiceUnavailable);
        var ex = await Expect<PartnerApiException>(() => down.IsTokenValidAsync(FixedToken)).ConfigureAwait(false);
        Require(ex.IsTransient, "a 503 should be transient");
    }

    private static async Task Outage(ConnectorContractScenario s)
    {
        var connector = ConnectorAnswering(s, HttpStatusCode.ServiceUnavailable);
        var ex = await Expect<PartnerApiException>(() => connector.CreateClient(FixedToken).GetCheckInsAsync(s.Range)).ConfigureAwait(false);
        Require(ex.IsTransient && ex.StatusCode == HttpStatusCode.ServiceUnavailable, "expected a transient 503");
    }

    private static async Task AutoLogin(ConnectorContractScenario s)
    {
        var (http, connector) = Create(s, Normal(s));
        var store = new InMemoryTokenStore();
        var credentials = new PartnerCredentials(s.Username, s.Password);

        await connector.CreateClient(credentials, store).GetCheckInsAsync(s.Range).ConfigureAwait(false);
        var stored = await store.GetAsync(connector.Partner, PartnerConnector.NormalizeAccount(s.Username)).ConfigureAwait(false);
        Require(stored is not null, "the token was not saved to the store");

        await connector.CreateClient(credentials, store).VerifyAccessAsync().ConfigureAwait(false);
        var logins = http.Requests.Count(s.IsLoginRequest);
        Require(logins == 1, $"expected 1 login across two clients sharing a store, saw {logins}");
    }

    private static async Task AutoLoginAfterRejection(ConnectorContractScenario s)
    {
        var (http, connector) = Create(s, r =>
            s.IsLoginRequest(r) ? s.LoginSucceeds(r)
            : r.BearerToken == StaleToken ? FakePartnerHttp.Status(HttpStatusCode.Unauthorized)
            : s.DataSucceeds(r));
        var store = new InMemoryTokenStore();
        var account = PartnerConnector.NormalizeAccount(s.Username);
        await store.SetAsync(new PartnerToken(connector.Partner, account, StaleToken, DateTimeOffset.UtcNow.AddDays(-1), expiresAt: null)).ConfigureAwait(false);

        await connector.CreateClient(new PartnerCredentials(s.Username, s.Password), store).GetCheckInsAsync(s.Range).ConfigureAwait(false);

        var logins = http.Requests.Count(s.IsLoginRequest);
        Require(logins == 1, $"expected exactly 1 login, saw {logins}");
        var stored = await store.GetAsync(connector.Partner, account).ConfigureAwait(false);
        Require(stored is not null && stored.AccessToken != StaleToken, "the stored token was not replaced");
    }

    private static async Task Revocation(ConnectorContractScenario s)
    {
        var (_, connector) = Create(s, DataOnly(s, s.DataSucceeds));
        if (!connector.SupportsTokenRevocation)
            await Expect<NotSupportedException>(() => connector.RevokeTokenAsync(FixedToken)).ConfigureAwait(false);
    }

    private static async Task<T> Expect<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (T expected)
        {
            return expected;
        }
        catch (Exception other)
        {
            throw new InvalidOperationException($"expected {typeof(T).Name}, got {other.GetType().Name}: {other.Message}", other);
        }
        throw new InvalidOperationException($"expected {typeof(T).Name}, but nothing was thrown");
    }

    private static void Require(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException(failure);
    }

    private static void NoSecrets(string text, ConnectorContractScenario s, string? token = null)
    {
        Require(!text.Contains(s.Password, StringComparison.Ordinal), "the password appears in a message");
        if (token is not null) Require(!text.Contains(token, StringComparison.Ordinal), "the token appears in a message");
    }
}
