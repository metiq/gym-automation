using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using GymAutomation;
using GymAutomation.Cli;
using GymAutomation.FitKit;
using GymAutomation.Sportmaster;

Console.OutputEncoding = Encoding.UTF8;

try
{
    var cli = CommandLine.Parse(args);
    if (cli.Command == "help") { Console.Out.Write(CommandLine.Help); return ExitCodes.Ok; }
    if (cli.Command == "version") { Console.Out.WriteLine(ToolVersion()); return ExitCodes.Ok; }

    // Validate the arguments before touching credentials, so a typo is reported as a usage error.
    var range = cli.Command == "checkins" ? cli.DateRange(Settings.Today()) : default;
    var format = (cli.Get("format") ?? "json").ToLowerInvariant();
    if (format is not ("json" or "csv")) throw new UsageException($"--format must be json or csv, not '{format}'.");

    var settings = Settings.Load(cli);
    // No cookies (accounts must not share them) and no redirects (they drop the Authorization header).
    using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(100) };
    ITokenStore tokens = cli.Has("no-token-cache") ? new InMemoryTokenStore() : new FileTokenStore(settings.TokenDirectory);
    var clients = settings.CreateClients(cli.Get("partner") ?? "all", http, tokens);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

    return cli.Command switch
    {
        "checkins" => await CheckIns(range, format, clients, cts.Token),
        "auth-check" => await AuthCheck(clients, cts.Token),
        _ => throw new UsageException($"Unknown command '{cli.Command}'."),
    };
}
catch (UsageException ex)
{
    return Fail(ExitCodes.Usage, "usage", null, ex.Message + " Run 'gym-automation --help'.");
}
catch (PartnerAuthenticationException ex)
{
    return Fail(ExitCodes.Auth, "auth", ex.Partner, ex.Message, Reason(ex));
}
catch (PartnerApiException ex)
{
    return Fail(ExitCodes.Api, "api", ex.Partner, ex.Message, ex.IsTransient ? "transient" : null);
}
catch (PartnerException ex)
{
    return Fail(ExitCodes.Api, "api", ex.Partner, ex.Message);
}
catch (OperationCanceledException)
{
    return Fail(ExitCodes.Unexpected, "cancelled", null, "Cancelled.");
}
catch (Exception ex)
{
    return Fail(ExitCodes.Unexpected, "unexpected", null, $"{ex.GetType().Name}: {ex.Message}");
}

static async Task<int> CheckIns(DateRange range, string format, List<IPartnerClient> clients, CancellationToken ct)
{
    var all = new List<PartnerCheckIn>();
    var summary = new List<object>();
    foreach (var client in clients)
    {
        Console.Error.WriteLine($"Reading {client.Partner} check-ins for {range}...");
        var items = await client.GetCheckInsAsync(range, ct);
        all.AddRange(items);
        summary.Add(new
        {
            partner = client.Partner,
            count = items.Count,
            visits = items.Count(i => i.Kind == PartnerCheckInKind.Visit),
            subscriptions = items.Count(i => i.Kind == PartnerCheckInKind.Subscription),
            totalPrice = items.Any(i => i.Price is not null) ? items.Sum(i => i.Price ?? 0) : (decimal?)null,
        });
    }

    if (format == "csv") Csv.Write(Console.Out, all);
    else Output.Write(new { from = range.From, to = range.To, partners = summary, checkIns = all });
    return ExitCodes.Ok;
}

static async Task<int> AuthCheck(List<IPartnerClient> clients, CancellationToken ct)
{
    var results = new List<object>();
    var failed = false;
    foreach (var client in clients)
    {
        try
        {
            await client.VerifyAccessAsync(ct);
            results.Add(new { partner = client.Partner, ok = true });
        }
        catch (PartnerException ex)
        {
            failed = true;
            results.Add(new { partner = client.Partner, ok = false, reason = Reason(ex), error = ex.Message });
        }
    }
    Output.Write(new { partners = results });
    return failed ? ExitCodes.Auth : ExitCodes.Ok;
}

// Machine-readable cause, so agents can branch without reading the message.
// The full package version, such as 1.0.0-beta.1, without the "+commit" suffix the SDK appends.
static string ToolVersion() =>
    typeof(CommandLine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

static string Reason(PartnerException ex) => ex switch
{
    PartnerInvalidCredentialsException => "invalid-credentials",
    PartnerTwoFactorRequiredException => "two-factor-required",
    PartnerAccountNotSupportedException => "account-not-supported",
    PartnerTokenRejectedException => "token-rejected",
    PartnerApiException { IsTransient: true } => "transient",
    PartnerApiException => "api",
    _ => "missing-credentials",
};

static int Fail(int code, string kind, string? partner, string message, string? reason = null)
{
    Console.Error.WriteLine(JsonSerializer.Serialize(new { error = kind, reason, partner, message }, Output.Compact));
    return code;
}

namespace GymAutomation.Cli
{
    internal static class ExitCodes
    {
        public const int Ok = 0;
        public const int Unexpected = 1;
        public const int Usage = 2;
        public const int Auth = 3;
        public const int Api = 4;
    }

    internal sealed class UsageException(string message) : Exception(message);

    internal static class Output
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep Cyrillic names readable
        };

        public static readonly JsonSerializerOptions Compact = new(Options) { WriteIndented = false };

        public static void Write(object value) => Console.Out.WriteLine(JsonSerializer.Serialize(value, Options));
    }

    internal static class Csv
    {
        public static void Write(TextWriter w, IEnumerable<PartnerCheckIn> rows)
        {
            w.WriteLine("partner,id,date,checkedInAt,memberName,memberId,memberEmail,memberPhone,activity,price,kind");
            foreach (var r in rows)
                w.WriteLine(string.Join(',',
                    r.Partner, r.Id, r.Date.ToString("yyyy-MM-dd"), r.CheckedInAt?.ToString("O"),
                    Esc(r.MemberName), r.MemberId, Esc(r.MemberEmail), Esc(r.MemberPhone), Esc(r.Activity),
                    r.Price?.ToString(CultureInfo.InvariantCulture),
                    r.Kind == PartnerCheckInKind.Subscription ? "subscription" : "visit"));
        }

        private static string Esc(string? s) =>
            s is null ? "" : s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }

    internal sealed class CommandLine
    {
        private readonly Dictionary<string, string?> _options;

        private CommandLine(string command, Dictionary<string, string?> options) => (Command, _options) = (command, options);

        public string Command { get; }

        private static readonly HashSet<string> Flags = ["today", "yesterday", "last-month", "this-month", "no-token-cache", "help", "version"];
        private static readonly HashSet<string> Valued = ["partner", "date", "month", "from", "to", "format", "env-file", "token-dir"];

        public static CommandLine Parse(string[] args)
        {
            var words = new List<string>();
            var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (a is "-h" or "--help" or "help") return new("help", options);
                if (a == "--version") return new("version", options);
                if (!a.StartsWith("--")) { words.Add(a.ToLowerInvariant()); continue; }

                var name = a[2..];
                string? value = null;
                if (name.IndexOf('=') is var eq and > 0) (name, value) = (name[..eq], name[(eq + 1)..]);
                name = name.ToLowerInvariant();
                if (Flags.Contains(name)) { options[name] = null; continue; }
                if (!Valued.Contains(name)) throw new UsageException($"Unknown option --{name}.");
                value ??= i + 1 < args.Length ? args[++i] : throw new UsageException($"--{name} needs a value.");
                options[name] = value;
            }

            var command = string.Join('-', words);
            return command switch
            {
                "" => new("help", options),
                "checkins" or "check-ins" => new("checkins", options),
                "auth-check" or "auth" => new("auth-check", options),
                _ => throw new UsageException($"Unknown command '{string.Join(' ', words)}'."),
            };
        }

        public bool Has(string name) => _options.ContainsKey(name);

        public string? Get(string name) => _options.TryGetValue(name, out var v) ? v : null;

        public DateRange DateRange(DateOnly today)
        {
            var picked = new[] { "date", "today", "yesterday", "month", "last-month", "this-month", "from" }.Where(Has).ToList();
            if (picked.Count != 1)
                throw new UsageException("Give exactly one of --date, --today, --yesterday, --month, --last-month, --this-month or --from/--to.");

            var thisMonth = new DateOnly(today.Year, today.Month, 1);
            var lastMonth = thisMonth.AddMonths(-1);
            return picked[0] switch
            {
                "date" => GymAutomation.DateRange.Day(ParseDate("date")),
                "today" => GymAutomation.DateRange.Day(today),
                "yesterday" => GymAutomation.DateRange.Day(today.AddDays(-1)),
                "this-month" => new(thisMonth, today),
                "last-month" => GymAutomation.DateRange.Month(lastMonth.Year, lastMonth.Month),
                "month" => DateOnly.TryParseExact(Get("month") + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var m)
                    ? GymAutomation.DateRange.Month(m.Year, m.Month)
                    : throw new UsageException("--month must look like 2026-11."),
                _ => Has("to") ? Range(ParseDate("from"), ParseDate("to")) : throw new UsageException("--from needs --to."),
            };
        }

        private static DateRange Range(DateOnly from, DateOnly to)
        {
            try { return new(from, to); }
            catch (ArgumentException ex) { throw new UsageException(ex.Message); }
        }

        private DateOnly ParseDate(string name) =>
            DateOnly.TryParseExact(Get(name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d
                : throw new UsageException($"--{name} must look like 2026-11-30.");

        public const string Help = """
            gym-automation: read member check-ins from gym partner portals (Sportmaster, FitKit). Read-only.

            Usage:
              gym-automation checkins [--partner P] <period> [--format json|csv]
              gym-automation auth check [--partner P]

            Period (exactly one; dates are Europe/Skopje local dates, ranges inclusive):
              --date 2026-12-08 | --today | --yesterday
              --month 2026-11 | --last-month | --this-month
              --from 2026-11-01 --to 2026-11-15

            Options:
              --partner sportmaster|fitkit|all   Default all = every partner with credentials set.
              --format json|csv                  Default json.
              --env-file PATH                    Load credentials from a .env file; real environment variables win.
              --token-dir PATH                   Token cache directory (default %LOCALAPPDATA%\gym-automation\tokens,
                                                 or GYM_AUTOMATION_TOKEN_DIR).
              --no-token-cache                   Log in on every run.

            Environment:
              SPORTMASTER_USERNAME, SPORTMASTER_PASSWORD
              FITKIT_EMAIL, FITKIT_PASSWORD, FITKIT_SITE_IDS (optional, comma-separated), FITKIT_LANGUAGE (default en)

            Output: JSON on stdout { from, to, partners: [{ partner, count, visits, subscriptions, totalPrice }],
            checkIns: [...] }. count = visits + subscriptions; a bought FitKit subscription is one row of kind "subscription".
            Progress and errors go to stderr; errors are one JSON line { error, reason, partner, message }.
            reason: invalid-credentials, two-factor-required, account-not-supported, token-rejected,
            transient (retry later), api, missing-credentials.

            Exit codes: 0 ok, 1 unexpected error, 2 bad arguments, 3 login failed, 4 partner API error.

            """;
    }

    internal sealed class Settings
    {
        public required string SportmasterUsername { get; init; }
        public required string SportmasterPassword { get; init; }
        public required string FitKitEmail { get; init; }
        public required string FitKitPassword { get; init; }
        public required IReadOnlyList<string> FitKitSiteIds { get; init; }
        public required string FitKitLanguage { get; init; }
        public required string TokenDirectory { get; init; }

        private static readonly TimeZoneInfo Skopje = TimeZoneInfo.FindSystemTimeZoneById("Europe/Skopje");

        public static DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Skopje).DateTime);

        public static Settings Load(CommandLine cli)
        {
            var file = cli.Get("env-file") is { } path ? EnvFile.Read(path) : [];
            string Var(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : file.GetValueOrDefault(name, "");

            return new Settings
            {
                SportmasterUsername = Var("SPORTMASTER_USERNAME"),
                SportmasterPassword = Var("SPORTMASTER_PASSWORD"),
                FitKitEmail = Var("FITKIT_EMAIL"),
                FitKitPassword = Var("FITKIT_PASSWORD"),
                FitKitSiteIds = [.. Var("FITKIT_SITE_IDS").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
                FitKitLanguage = Var("FITKIT_LANGUAGE") is { Length: > 0 } lang ? lang : "en",
                TokenDirectory = cli.Get("token-dir") ?? (Var("GYM_AUTOMATION_TOKEN_DIR") is { Length: > 0 } dir ? dir : FileTokenStore.DefaultDirectory),
            };
        }

        /// <summary>Auto-login clients for the selected partners; "all" means every partner with credentials set.</summary>
        public List<IPartnerClient> CreateClients(string partner, HttpClient http, ITokenStore tokens)
        {
            var sportmaster = SportmasterUsername.Length > 0 || SportmasterPassword.Length > 0;
            var fitkit = FitKitEmail.Length > 0 || FitKitPassword.Length > 0;
            var selected = partner.ToLowerInvariant() switch
            {
                SportmasterConnector.PartnerName => (Sportmaster: true, FitKit: false),
                FitKitConnector.PartnerName => (Sportmaster: false, FitKit: true),
                "all" when sportmaster || fitkit => (Sportmaster: sportmaster, FitKit: fitkit),
                "all" => throw new PartnerAuthenticationException("all", "No partner credentials are set. Set SPORTMASTER_* and/or FITKIT_* variables, or pass --env-file."),
                _ => throw new UsageException($"--partner must be sportmaster, fitkit or all, not '{partner}'."),
            };

            var clients = new List<IPartnerClient>();
            if (selected.Sportmaster)
                clients.Add(new SportmasterConnector(http).CreateClient(
                    Credentials(SportmasterConnector.PartnerName, "SPORTMASTER_USERNAME", SportmasterUsername, "SPORTMASTER_PASSWORD", SportmasterPassword), tokens));
            if (selected.FitKit)
            {
                var connector = new FitKitConnector(http, new FitKitOptions { Language = FitKitLanguage });
                var credentials = Credentials(FitKitConnector.PartnerName, "FITKIT_EMAIL", FitKitEmail, "FITKIT_PASSWORD", FitKitPassword);
                clients.Add(FitKitSiteIds.Count > 0 ? connector.CreateClient(credentials, tokens, FitKitSiteIds) : connector.CreateClient(credentials, tokens));
            }
            return clients;
        }

        private static PartnerCredentials Credentials(string partner, string userVar, string user, string passwordVar, string password) =>
            string.IsNullOrWhiteSpace(user) || password.Length == 0
                ? throw new PartnerAuthenticationException(partner, $"{userVar} and {passwordVar} must both be set.")
                : new PartnerCredentials(user, password);
    }

    internal static class EnvFile
    {
        public static Dictionary<string, string> Read(string path)
        {
            if (!File.Exists(path)) throw new UsageException($"--env-file '{path}' does not exist.");
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var value = line[(eq + 1)..].Trim();
                if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\'')) value = value[1..^1];
                values[line[..eq].Trim()] = value;
            }
            return values;
        }
    }
}
