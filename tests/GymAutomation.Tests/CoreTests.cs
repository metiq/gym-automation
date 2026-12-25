using GymAutomation.Cli;

namespace GymAutomation.Tests;

public class DateRangeTests
{
    [Theory]
    [InlineData(2026, 2, "2026-02-01", "2026-02-28")]
    [InlineData(2028, 2, "2028-02-01", "2028-02-29")]
    [InlineData(2026, 12, "2026-12-01", "2026-12-31")]
    public void Month_covers_the_whole_calendar_month(int year, int month, string from, string to)
    {
        var range = DateRange.Month(year, month);
        Assert.Equal(DateOnly.Parse(from), range.From);
        Assert.Equal(DateOnly.Parse(to), range.To);
    }

    [Fact]
    public void Reversed_range_is_rejected() =>
        Assert.Throws<ArgumentException>(() => new DateRange(new DateOnly(2026, 12, 2), new DateOnly(2026, 12, 1)));
}

public class FileTokenStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "gym-automation-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Round_trips_a_token_and_keeps_the_account_out_of_file_names()
    {
        var store = new FileTokenStore(_dir);
        var token = new PartnerToken("fitkit", "gym@example.com", "tok", new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 12, 10, 9, 0, 0, TimeSpan.Zero));
        await store.SetAsync(token);

        var read = await store.GetAsync("fitkit", " Gym@Example.com ");
        Assert.NotNull(read);
        Assert.Equal("tok", read.AccessToken);
        Assert.Equal(token.ExpiresAt, read.ExpiresAt);
        Assert.Null(await store.GetAsync("sportmaster", "gym@example.com"));
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.Contains("example", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Setting_again_overwrites()
    {
        var store = new FileTokenStore(_dir);
        await store.SetAsync(new PartnerToken("fitkit", "a@b.c", "old", DateTimeOffset.UtcNow, null));
        await store.SetAsync(new PartnerToken("fitkit", "a@b.c", "new", DateTimeOffset.UtcNow, null));
        Assert.Equal("new", (await store.GetAsync("fitkit", "a@b.c"))!.AccessToken);
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("not json at all")]
    [InlineData("")]
    public async Task Unreadable_entries_count_as_missing(string content)
    {
        var store = new FileTokenStore(_dir);
        await store.SetAsync(new PartnerToken("fitkit", "a@b.c", "x", DateTimeOffset.UtcNow, null));
        File.WriteAllText(Directory.GetFiles(_dir).Single(), content);
        Assert.Null(await store.GetAsync("fitkit", "a@b.c"));
    }
}

public class CommandLineTests
{
    private static readonly DateOnly Today = new(2026, 1, 15);

    [Theory]
    [InlineData("--yesterday", "2026-01-14", "2026-01-14")]
    [InlineData("--today", "2026-01-15", "2026-01-15")]
    [InlineData("--last-month", "2025-12-01", "2025-12-31")]
    [InlineData("--this-month", "2026-01-01", "2026-01-15")]
    [InlineData("--month=2026-02", "2026-02-01", "2026-02-28")]
    [InlineData("--date=2026-12-08", "2026-12-08", "2026-12-08")]
    public void Period_options_resolve_to_local_date_ranges(string option, string from, string to)
    {
        var range = CommandLine.Parse(["checkins", option]).DateRange(Today);
        Assert.Equal(DateOnly.Parse(from), range.From);
        Assert.Equal(DateOnly.Parse(to), range.To);
    }

    [Fact]
    public void From_and_to_make_an_inclusive_range()
    {
        var range = CommandLine.Parse(["checkins", "--from", "2026-11-01", "--to", "2026-11-15"]).DateRange(Today);
        Assert.Equal(new DateRange(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 15)), range);
    }

    [Theory]
    [InlineData("checkins")]
    [InlineData("checkins", "--yesterday", "--today")]
    [InlineData("checkins", "--from", "2026-11-01")]
    [InlineData("checkins", "--month", "November")]
    [InlineData("checkins", "--from", "2026-11-15", "--to", "2026-11-01")]
    public void Bad_periods_are_usage_errors(params string[] args) =>
        Assert.Throws<UsageException>(() => CommandLine.Parse(args).DateRange(Today));

    [Fact]
    public void Unknown_options_and_commands_are_usage_errors()
    {
        Assert.Throws<UsageException>(() => CommandLine.Parse(["checkins", "--bogus", "1"]));
        Assert.Throws<UsageException>(() => CommandLine.Parse(["delete"]));
    }

    [Fact]
    public void Auth_check_is_recognised_in_both_spellings()
    {
        Assert.Equal("auth-check", CommandLine.Parse(["auth", "check"]).Command);
        Assert.Equal("auth-check", CommandLine.Parse(["auth-check"]).Command);
    }

    [Fact]
    public void Env_file_values_are_parsed_without_quotes_or_export()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path, ["# comment", "export FITKIT_EMAIL=\"a@b.c\"", "FITKIT_PASSWORD=p=ss", "", "SPORTMASTER_USERNAME='x'"]);
            var values = EnvFile.Read(path);
            Assert.Equal("a@b.c", values["FITKIT_EMAIL"]);
            Assert.Equal("p=ss", values["FITKIT_PASSWORD"]);
            Assert.Equal("x", values["SPORTMASTER_USERNAME"]);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
