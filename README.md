# GymAutomation

Reads member check-ins from gym partner portals, for two jobs:

- **Daily marking:** which members' visits a partner pays for.
- **Monthly invoicing:** how many paid visits to bill each partner for.

| Partner | Portal | Data read |
|---|---|---|
| Sportmaster | app.sportmaster.mk | Visits (the facility "Visits" screen), with the per-visit price |
| FitKit | provider.fitkit.app | Completed bookings (the "History" screen) |

Everything here is **read-only**. It logs in and lists check-ins, and never scans, confirms, cancels or invoices anything in a portal.

> **Unofficial.** This project is not affiliated with or endorsed by Sportmaster or FitKit. It uses the same undocumented APIs as their web apps, which can change without notice. Use it only with accounts you are authorised to use, and check that the partner's terms allow automated access.

## Packages

| Package | Use it for |
|---|---|
| `GymAutomation` | Core: contracts, models, exceptions, token stores, the `PartnerConnector` base class, DI builder. No partner code. |
| `GymAutomation.Sportmaster` | Sportmaster provider. Depends on the core only. |
| `GymAutomation.FitKit` | FitKit provider. Depends on the core only. |
| `GymAutomation.Testing` | For provider authors: a fake HTTP handler and the contract check every connector must pass. |
| `GymAutomation.Cli` | The `gym-automation` dotnet tool, for people and AI agents. |

Reference only the providers you need: an app that adds `GymAutomation.FitKit` gets no Sportmaster code. All packages target .NET 10, share one version, and ship with XML docs and symbol packages (`.snupkg`). SourceLink is wired in, but stepping into the source only works for packages built from a commit of a repository with a remote (GitHub, Azure DevOps and the like); a local build from an uncommitted tree records no source location.

### Installing from GitHub Packages

Each published release uploads the packages to GitHub Packages. GitHub requires a token to install from there, even for public packages: create a personal access token (classic) with the `read:packages` scope, then add the feed once per machine:

```
dotnet nuget add source https://nuget.pkg.github.com/metiq/index.json --name metiq --username <github-user> --password <token>
dotnet add package GymAutomation.FitKit
```

On Linux and macOS, also pass `--store-password-in-clear-text`; NuGet cannot encrypt the token there. Never commit a `nuget.config` that contains a token.

## Concepts

- **Connector** (`IPartnerConnector`): one per partner. It is stateless and thread-safe, so register it as a singleton. One connector serves any number of partner accounts.
- **Token** (`PartnerToken`): what a login returns. It carries `Partner`, `Account` (the login name, trimmed and lower-cased), `AccessToken`, `IssuedAt` and `ExpiresAt`. `ExpiresAt` is null when the partner does not say. `ToString()` never prints the token.
- **Client** (`IPartnerClient`): reads check-ins for one account. Created from a connector in one of two modes:

| Mode | Created with | Logs in? | Use it for |
|---|---|---|---|
| **Token mode** | `connector.CreateClient(accessToken)` | Never. A rejected token throws `PartnerTokenRejectedException`. | Apps where a user connects an account once and the app keeps the token, not the password. |
| **Auto-login mode** | `connector.CreateClient(credentials, tokenStore)` | When the stored token is missing, expired or rejected; retries once. | Unattended jobs and the CLI, where the password is in configuration. |

`client.GetCheckInsAsync(range)` returns `PartnerCheckIn` rows sorted by date, then time, then id. `DateRange` covers local dates (Europe/Skopje), and both ends are inclusive: `DateRange.Day(...)`, `DateRange.Month(2026, 11)` or `new DateRange(from, to)`. The read either returns every row or throws: if the partner reports a total and fewer rows could be read, you get an exception, never a short list.

| | Sportmaster | FitKit |
|---|---|---|
| Fields | `CheckedInAt`, `MemberId`, `MemberPhone`, `Price` | `MemberEmail`, `Activity` (no price per visit) |
| `Kind` | Always `Visit` | `Visit`, or `Subscription` for a bought monthly subscription, which FitKit bills apart from the visits |
| Token lifetime | Not reported (`ExpiresAt` null). Observed still valid after 16 days, and not ended by later logins. | About one year |

Neither portal offers a usable refresh, so an expired or rejected token means the user logs in again.

## Connecting accounts in an app (token mode)

The user types the partner username and password once. The app exchanges them for a token, stores the token and never stores the password.

Register the connectors:

```csharp
builder.Services.AddGymAutomation()
    .AddSportmaster()                       // GymAutomation.Sportmaster
    .AddFitKit(o => o.Language = "mk");     // GymAutomation.FitKit
```

Each connector resolves as a keyed service (`[FromKeyedServices("fitkit")] IPartnerConnector`), as `IEnumerable<IPartnerConnector>`, and as its concrete type (`FitKitConnector`). The builder gives each connector a named `HttpClient` with cookies and redirects turned off.

**Connect.** Log in and store the token. Encrypt it at rest; ASP.NET Data Protection is shown here.

```csharp
app.MapPost("/partners/{partner}/connect", async (
    string partner, ConnectForm form, IServiceProvider services, IDataProtectionProvider dp, AppDb db, CancellationToken ct) =>
{
    var connector = services.GetKeyedService<IPartnerConnector>(partner);
    if (connector is null) return Results.NotFound();

    try
    {
        PartnerToken token = await connector.LoginAsync(form.Username, form.Password, ct);

        // One row per (Partner, Account): reconnecting replaces the old token. Account is already normalised.
        var connection = await db.PartnerConnections.SingleOrDefaultAsync(c => c.Partner == token.Partner && c.Account == token.Account, ct);
        if (connection is null) db.PartnerConnections.Add(connection = new PartnerConnection { Partner = token.Partner, Account = token.Account });
        connection.EncryptedToken = dp.CreateProtector("partner-tokens").Protect(token.AccessToken);
        connection.ExpiresAt = token.ExpiresAt;
        connection.Status = ConnectionStatus.Connected;
        await db.SaveChangesAsync(ct);
        return Results.Ok();
    }
    catch (PartnerInvalidCredentialsException) { return Results.BadRequest("Wrong username or password."); }
    catch (PartnerTwoFactorRequiredException) { return Results.BadRequest("This account uses two-step verification, which is not supported. Turn it off or use another account."); }
    catch (PartnerAccountNotSupportedException) { return Results.BadRequest("This account cannot read check-ins. Use the gym's provider account."); }
    catch (PartnerApiException ex) when (ex.IsTransient) { return Results.Problem("The partner portal is unavailable. Try again later.", statusCode: 503); }
});
```

The password is used for this one login request; the library neither stores nor logs it. Throttle this endpoint: each attempt is a real login against the partner, and repeated failures may lock the partner account.

**Nightly read.** Use token mode and react to the exception type:

```csharp
foreach (var connection in await db.PartnerConnections.Where(c => c.Status == ConnectionStatus.Connected).ToListAsync(ct))
{
    var connector = services.GetRequiredKeyedService<IPartnerConnector>(connection.Partner);
    var client = connector.CreateClient(protector.Unprotect(connection.EncryptedToken));
    try
    {
        var checkIns = await client.GetCheckInsAsync(DateRange.Day(yesterday), ct);
        await MarkPaidVisitsAsync(connection, checkIns, ct);
    }
    catch (PartnerTokenRejectedException)
    {
        connection.Status = ConnectionStatus.NeedsLogin;   // ask the user to connect again
    }
    catch (PartnerApiException ex) when (ex.IsTransient)
    {
        // Portal down or slow. Retry later; do NOT ask the user to log in again.
    }
}
```

Use `connection.ExpiresAt` to remind users before a token runs out. To test a stored token without reading data, call `connector.IsTokenValidAsync(token)`. It returns false only when the partner rejects the token, and throws `PartnerApiException` when the partner can't be reached. An outage is never reported as an invalid token.

**Disconnect.** Delete the stored token. Check `connector.SupportsTokenRevocation` before calling `RevokeTokenAsync`; it is `false` for both built-in providers today (see [Security notes](#security-notes)).

```csharp
if (connector.SupportsTokenRevocation)
    await connector.RevokeTokenAsync(accessToken, ct);
db.PartnerConnections.Remove(connection);
```

**FitKit sites.** By default a FitKit client reads every site the account manages. To choose specific sites, list them with `fitKit.GetManagedSiteIdsAsync(token)` and create the client with `fitKit.CreateClient(token, siteIds)`.

### Unattended jobs (auto-login mode)

```csharp
var client = connector.CreateClient(new PartnerCredentials(username, password), new FileTokenStore());
var november = await client.GetCheckInsAsync(DateRange.Month(2026, 11));
```

`ITokenStore` has two methods, `GetAsync(partner, account)` and `SetAsync(token)`. Implement it over your own database if needed. The library only ever overwrites an entry and never deletes one. `FileTokenStore` writes one JSON file per account under `%LOCALAPPDATA%\gym-automation\tokens`; the files hold the token in plain text, so protect that directory as you would the password. Without a store, tokens are kept in memory for the life of the client.

### Without dependency injection

```csharp
var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
var fitKit = new FitKitConnector(http);
```

Cookies must be off: with cookies on, one account's session cookies can ride along on another account's requests.

## Errors

Branch on the type, never on the message. No exception message contains a password or a token.

| Exception | Meaning | What the app should do |
|---|---|---|
| `PartnerInvalidCredentialsException` | The partner refused the username or password | Show "wrong username or password" |
| `PartnerTwoFactorRequiredException` | The account needs a second login step, which the library cannot do | Ask the user to turn it off or use another account |
| `PartnerAccountNotSupportedException` | Login worked, but this account cannot read check-ins | Ask for the gym's provider account |
| `PartnerTokenRejectedException` | The partner no longer accepts the stored token | Mark the connection as needing a new login |
| `PartnerApiException` | Outage, timeout, an unexpected status, or a response shape the provider doesn't recognise. Has `StatusCode` and `IsTransient` | Retry later if `IsTransient`; otherwise report it |

The first four derive from `PartnerAuthenticationException`, and every exception here derives from `PartnerException`, which carries `Partner`.

## Writing your own provider

Your provider lives in your own repository and needs no fork. Reference the `GymAutomation` package and derive from `PartnerConnector`. The base class owns the token rules: attaching the token, token mode versus auto-login, 401 handling, retrying once, exception types, and checks on the returned rows. You supply only the partner's calls:

```csharp
public sealed class AcmeConnector(Func<HttpClient> http) : PartnerConnector(http)
{
    public override string Partner => "acme";

    protected override async Task<PartnerLoginResult> LoginCoreAsync(
        PartnerAnonymousSession session, PartnerCredentials credentials, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.acme.test/login")
        {
            Content = JsonContent.Create(new { credentials.Username, credentials.Password }),
        };
        var response = await session.SendAsync(request, "login", ct);   // does not throw on status
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new PartnerInvalidCredentialsException(Partner, "Wrong username or password.");
        if (!response.IsSuccessStatusCode) throw response.ToApiException();

        var json = response.ReadJson();
        return new PartnerLoginResult(json.GetProperty("token").GetString()!, TimeSpan.FromDays(30));
    }

    protected override Task VerifyAccessCoreAsync(PartnerSession session, CancellationToken ct) =>
        session.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, "https://api.acme.test/me"), "account", ct);

    protected override async Task<IReadOnlyList<PartnerCheckIn>> GetCheckInsCoreAsync(
        PartnerSession session, DateRange range, CancellationToken ct)
    {
        var json = await session.SendForJsonAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"https://api.acme.test/visits?from={range.From:yyyy-MM-dd}&to={range.To:yyyy-MM-dd}"),
            "visits", ct);
        return [.. json.GetProperty("rows").EnumerateArray().Select(r => new PartnerCheckIn
        {
            Partner = Partner,
            Id = r.GetProperty("id").GetString()!,
            Date = DateOnly.Parse(r.GetProperty("date").GetString()!),
            MemberName = r.GetProperty("name").GetString()!,
        })];
    }
}
```

- `PartnerSession.SendAsync` takes a function that builds the request, so the base class can rebuild it after logging in again. It attaches the Bearer token and throws on any non-success status.
- Override `ConfigureRequest` to add headers to every request, such as an `Origin` the partner requires.
- Override `SupportsTokenRevocation` and `RevokeTokenCoreAsync` only if the partner has a logout that ends one token.

Register the provider next to the built-in ones:

```csharp
services.AddGymAutomation().AddFitKit().AddConnector<AcmeConnector>("acme");
```

Partner names are lower-case letters, digits and dashes.

Then prove it follows the shared rules with `GymAutomation.Testing`. The check works under any test framework:

```csharp
[Fact]
public Task Passes_the_connector_contract() => ConnectorContract.VerifyAsync(new ConnectorContractScenario
{
    CreateConnector = http => new AcmeConnector(() => http),
    IsLoginRequest = r => r.Uri.AbsolutePath == "/login",
    LoginSucceeds = _ => FakePartnerHttp.Json("""{"token":"t-1"}"""),
    LoginRejected = _ => FakePartnerHttp.Status(HttpStatusCode.Unauthorized),
    DataSucceeds = r => FakePartnerHttp.Json("""{"rows":[{"id":"1","date":"2026-01-15","name":"Test"}]}"""),
});
```

The contract checks that:

- login returns a normalised token, and the token's `ToString()` hides the secret;
- a wrong password throws `PartnerInvalidCredentialsException`, and its message contains no password;
- a token-mode client never logs in and sends only the given token;
- a rejected token throws `PartnerTokenRejectedException`;
- `IsTokenValidAsync` returns false on 401 and true on success, and throws on an outage;
- an outage is a transient `PartnerApiException`, never a login problem;
- auto-login logs in once and reuses the stored token;
- auto-login replaces a rejected stored token with exactly one new login;
- revocation behaves as `SupportsTokenRevocation` says.

`FakePartnerHttp` also works on its own for provider-specific tests, and records every request it receives.

## NuGet or git submodule?

**Use the NuGet packages.** It is the usual way .NET integrations are consumed, and it gives you:

- versioned, immutable releases you upgrade on purpose;
- a dependency graph per provider, so you take only the partners you need;
- debugging into the source through symbol packages and SourceLink, without the source in your tree (once packages are built from a pushed commit; see [Packages](#packages)).

**A submodule works**, but treat it as a fallback for when you must patch the source in place. The repository's `Directory.Build.props` and `Directory.Packages.props` are self-contained, so a parent repository's build settings and central package versions don't leak in. The costs are on you:

- pinning and upgrading by commit;
- projects building as part of your solution;
- no clear line between your code and this library's code.

To add a partner, write a provider in your own repository against the `GymAutomation` package (see above); you need neither a submodule nor a fork.

## Security notes

- **Store tokens, not passwords.** Encrypt tokens at rest (Data Protection, a KMS or your database's column encryption). A token gives read access to member names and contact details in the partner portal.
- **Lifetimes differ by partner.** FitKit tokens last about a year. Sportmaster does not report a lifetime: a token was still valid after 16 days and several later logins. Neither portal offers a refresh, so plan for "log in again".
- **Revocation is not supported yet.** Both portals have a logout endpoint, but whether it ends only the one token, or every session of the account, staff browsers included, has not been verified. So `SupportsTokenRevocation` is `false` for both, and disconnecting deletes your copy of the token without ending it at the partner. A FitKit token then stays valid until it expires.
- **Throttle logins.** Every `LoginAsync` call is a real login attempt against the partner. Limit attempts per user and per account in your app.
- **Keep cookies off** on any `HttpClient` you pass in (see [Without dependency injection](#without-dependency-injection)).

## Command line

**Standalone program:** download it from [Releases](../../releases/latest), unpack it and run `gym-automation` in a terminal. .NET does not need to be installed. The Linux and macOS builds are experimental.

**With the .NET SDK**, install it as a tool. From a clone of this repository:

```
dotnet pack -c Release
dotnet tool install --global GymAutomation.Cli --add-source ./artifacts
```

Then:

```
gym-automation checkins --yesterday --env-file .env
gym-automation checkins --partner sportmaster --month 2026-11 --env-file .env
gym-automation checkins --last-month --format csv --env-file .env > november.csv
gym-automation auth check --env-file .env
gym-automation --help
```

Period, exactly one of: `--date 2026-12-08`, `--today`, `--yesterday`, `--month 2026-11`, `--last-month`, `--this-month`, `--from 2026-11-01 --to 2026-11-15`. Dates are local (Europe/Skopje) and ranges are inclusive.

Output on stdout (JSON by default):

```json
{
  "from": "2026-11-01",
  "to": "2026-11-30",
  "partners": [
    { "partner": "sportmaster", "count": 1, "visits": 1, "subscriptions": 0, "totalPrice": 100 },
    { "partner": "fitkit", "count": 1, "visits": 1, "subscriptions": 0 }
  ],
  "checkIns": [
    { "partner": "sportmaster", "id": "100001", "kind": "visit", "date": "2026-11-03", "checkedInAt": "2026-11-03T08:12:51+00:00",
      "memberName": "Test Member", "memberId": "5001", "memberPhone": "070000000", "price": 100 },
    { "partner": "fitkit", "id": "0b1c2d3e-...", "kind": "visit", "date": "2026-11-03",
      "memberName": "Another Member", "memberEmail": "member@example.com", "activity": "Gym" }
  ]
}
```

Progress goes to stderr. Errors go to stderr as one JSON line, `{ "error", "reason", "partner", "message" }`. `reason` lets an agent decide what to do next without parsing the message:

| `reason` | Meaning |
|---|---|
| `invalid-credentials` | Partner refused the username or password |
| `two-factor-required` | Account needs two-step verification |
| `account-not-supported` | Account cannot read check-ins |
| `token-rejected` | Token refused even after logging in again |
| `transient` | Portal down or timed out; retry later |
| `api` | Unexpected partner response |
| `missing-credentials` | Username or password not set |

| Exit code | Meaning |
|---|---|
| 0 | OK |
| 1 | Unexpected error |
| 2 | Bad arguments |
| 3 | Login failed or credentials missing |
| 4 | Partner API error or unexpected response |

### Credentials

The CLI reads these from environment variables, or from the file given with `--env-file`. Real environment variables take precedence.

| Variable | |
|---|---|
| `SPORTMASTER_USERNAME`, `SPORTMASTER_PASSWORD` | Sportmaster facility account |
| `FITKIT_EMAIL`, `FITKIT_PASSWORD` | FitKit provider account |
| `FITKIT_SITE_IDS` | Optional, comma-separated. Default: every site the account manages |
| `FITKIT_LANGUAGE` | Activity name language, default `en` |
| `GYM_AUTOMATION_TOKEN_DIR` | Token cache directory, default `%LOCALAPPDATA%\gym-automation\tokens` |

`--partner all` (the default) uses every partner that has credentials set. The CLI runs in auto-login mode with a `FileTokenStore`, so runs reuse a token instead of logging in each time; `--no-token-cache` turns this off.

## How the portals are accessed

Both portals are single-page apps over JSON APIs; nothing is scraped from HTML.

- **Sportmaster:**
  - Login: `POST https://api-rest-web-v1.sportmaster.mk/api/auth/login` (multipart `email`, `password`) returns a Bearer token.
  - Visits: `POST sport-facilities/visits` with `filter_date_type=2`, `date_from`, `date_to` and `page`; 20 per page.
  - The API answers 403 unless the request carries the web app's `Origin`.
  - Wrong credentials come back as HTTP 500 with "These credentials do not match our records."
- **FitKit:**
  - Login: OAuth password grant at `POST https://fitkit-prod.herokuapp.com/api/v1/auth/token/`, with the web app's public `client_id` and a `Fitkit-Origin: fitkit-web` header.
  - Sites: `GET companies/manager/`.
  - Check-ins: `GET company_sites/{id}/bookings/?status=completed&start_date&end_date&page&page_size`.
  - Paths need the trailing slash: the redirect from the slashless path drops the `Authorization` header.

## Development

```
dotnet build
dotnet test                   # unit tests; live tests are skipped
dotnet pack -c Release        # -> artifacts/
```

To build a standalone executable (other platforms: `linux-x64`, `osx-arm64`, `osx-x64`):

```
dotnet publish src/GymAutomation.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:GenerateDocumentationFile=false -o publish/win-x64
```

Pushing a tag such as `v1.0.0` builds all four and creates a draft GitHub release (`.github/workflows/release.yml`). Publishing that release uploads the NuGet packages to GitHub Packages (`.github/workflows/packages.yml`).

Live tests call the real portals and are opt-in. They read credentials from the environment or `.env` and log in at most once per partner; a partner without credentials is skipped. They work with any account, and never print member data:

```
GYM_AUTOMATION_LIVE=1 dotnet test tests/GymAutomation.LiveTests        # bash
$env:GYM_AUTOMATION_LIVE = 1; dotnet test tests/GymAutomation.LiveTests   # PowerShell
```

See [CONTRIBUTING.md](CONTRIBUTING.md) before opening an issue or pull request.

## License

[MIT](LICENSE)
