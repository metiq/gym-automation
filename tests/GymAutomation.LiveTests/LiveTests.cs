using System.Net;
using GymAutomation.FitKit;
using GymAutomation.Sportmaster;

namespace GymAutomation.LiveTests;

/// <summary>A fact that runs only when GYM_AUTOMATION_LIVE=1 and the given credential variables are set.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute(params string[] requiredVariables)
    {
        if (Environment.GetEnvironmentVariable("GYM_AUTOMATION_LIVE") != "1")
            Skip = "Live portal test. Set GYM_AUTOMATION_LIVE=1 to run it.";
        else if (requiredVariables.Where(v => string.IsNullOrWhiteSpace(LiveEnvironment.Value(v))).ToArray() is { Length: > 0 } missing)
            Skip = $"Not set in the environment or .env: {string.Join(", ", missing)}.";
    }
}

internal static class LiveEnvironment
{
    private static readonly Lazy<Dictionary<string, string>> DotEnv = new(LoadDotEnv);

    // A plain HttpClient as the README tells non-DI users to build it: no cookies, no redirects.
    public static HttpClient Http() =>
        new(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All });

    public static string? Value(string key) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } fromEnv ? fromEnv : DotEnv.Value.GetValueOrDefault(key);

    private static Dictionary<string, string> LoadDotEnv()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, ".env");
            if (!File.Exists(path)) continue;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var value = line[(eq + 1)..].Trim().Trim('"', '\'');
                values[line[..eq].Trim()] = value;
            }
            break;
        }
        return values;
    }
}

/// <summary>Logs in at most once per partner for the whole class, so a run doesn't open a portal session per test.</summary>
public sealed class LivePartners : IDisposable
{
    public const string SportmasterUser = "SPORTMASTER_USERNAME", SportmasterPassword = "SPORTMASTER_PASSWORD";
    public const string FitKitUser = "FITKIT_EMAIL", FitKitPassword = "FITKIT_PASSWORD";

    private readonly HttpClient _http = LiveEnvironment.Http();
    private readonly Lazy<Task<PartnerToken>> _sportmasterToken;
    private readonly Lazy<Task<PartnerToken>> _fitKitToken;

    public LivePartners()
    {
        Sportmaster = new SportmasterConnector(_http);
        FitKit = new FitKitConnector(_http);
        _sportmasterToken = new(() => Sportmaster.LoginAsync(LiveEnvironment.Value(SportmasterUser)!, LiveEnvironment.Value(SportmasterPassword)!));
        _fitKitToken = new(() => FitKit.LoginAsync(LiveEnvironment.Value(FitKitUser)!, LiveEnvironment.Value(FitKitPassword)!));
    }

    public SportmasterConnector Sportmaster { get; }
    public FitKitConnector FitKit { get; }
    public Task<PartnerToken> SportmasterToken => _sportmasterToken.Value;
    public Task<PartnerToken> FitKitToken => _fitKitToken.Value;

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// Checks against the real portals that hold for any account. Assertions use counts and flags only:
/// a failure message must never print a token or a member's data.
/// </summary>
public sealed class LiveTests(LivePartners live) : IClassFixture<LivePartners>
{
    private const string JunkToken = "00000|junk-token-for-live-tests";

    [LiveFact(LivePartners.SportmasterUser, LivePartners.SportmasterPassword)]
    public async Task Sportmaster_login_reports_no_expiry()
    {
        var token = await live.SportmasterToken;
        Assert.Null(token.ExpiresAt);
        Assert.True(await live.Sportmaster.IsTokenValidAsync(token.AccessToken));
    }

    [LiveFact(LivePartners.FitKitUser, LivePartners.FitKitPassword)]
    public async Task FitKit_login_reports_about_a_year()
    {
        var token = await live.FitKitToken;
        Assert.NotNull(token.ExpiresAt);
        Assert.InRange((token.ExpiresAt.Value - token.IssuedAt).TotalDays, 300, 400);
        Assert.True(await live.FitKit.IsTokenValidAsync(token.AccessToken));
    }

    [LiveFact(LivePartners.SportmasterUser, LivePartners.SportmasterPassword)]
    public async Task Sportmaster_reads_last_month() =>
        await ReadsLastMonthConsistently(live.Sportmaster.CreateClient((await live.SportmasterToken).AccessToken));

    [LiveFact(LivePartners.FitKitUser, LivePartners.FitKitPassword)]
    public async Task FitKit_reads_last_month() =>
        await ReadsLastMonthConsistently(live.FitKit.CreateClient((await live.FitKitToken).AccessToken));

    [LiveFact]
    public Task Sportmaster_rejects_a_junk_token() => RejectsJunkToken(live.Sportmaster);

    [LiveFact]
    public Task FitKit_rejects_a_junk_token() => RejectsJunkToken(live.FitKit);

    /// <summary>The month read at once must equal its two halves: catches wrong date filters and lost pages.</summary>
    private static async Task ReadsLastMonthConsistently(IPartnerClient client)
    {
        var lastMonth = DateTime.UtcNow.AddMonths(-1);
        var month = DateRange.Month(lastMonth.Year, lastMonth.Month);
        var middle = month.From.AddDays(14);

        var all = await client.GetCheckInsAsync(month);
        var firstHalf = await client.GetCheckInsAsync(new DateRange(month.From, middle));
        var secondHalf = await client.GetCheckInsAsync(new DateRange(middle.AddDays(1), month.To));

        Assert.Equal(all.Count, all.Select(c => c.Id).Distinct().Count());
        Assert.Equal(all.Count, firstHalf.Count + secondHalf.Count);
        Assert.True(all.Select(c => c.Id).ToHashSet().SetEquals(firstHalf.Concat(secondHalf).Select(c => c.Id)), "The two halves hold different check-ins than the whole month.");
    }

    private static async Task RejectsJunkToken(IPartnerConnector connector)
    {
        Assert.False(await connector.IsTokenValidAsync(JunkToken));
        await Assert.ThrowsAsync<PartnerTokenRejectedException>(() => connector.CreateClient(JunkToken).VerifyAccessAsync());
    }
}
