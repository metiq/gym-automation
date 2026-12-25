using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GymAutomation;

/// <summary>
/// Token storage for auto-login mode (<see cref="IPartnerConnector.CreateClient(PartnerCredentials, ITokenStore?)"/>).
/// Apps that store tokens themselves and use token mode do not need it. The library only reads and overwrites
/// entries; it never deletes them. Implementations must be thread-safe.
/// </summary>
public interface ITokenStore
{
    /// <summary>The stored token for an account, or <see langword="null"/>. <paramref name="account"/> is already normalised.</summary>
    Task<PartnerToken?> GetAsync(string partner, string account, CancellationToken cancellationToken = default);

    /// <summary>Stores <paramref name="token"/>, replacing any token for the same <see cref="PartnerToken.Partner"/> and <see cref="PartnerToken.Account"/>.</summary>
    Task SetAsync(PartnerToken token, CancellationToken cancellationToken = default);
}

/// <summary>Keeps tokens for the life of the process.</summary>
public sealed class InMemoryTokenStore : ITokenStore
{
    private readonly ConcurrentDictionary<(string Partner, string Account), PartnerToken> _tokens = new();

    /// <inheritdoc />
    public Task<PartnerToken?> GetAsync(string partner, string account, CancellationToken cancellationToken = default) =>
        Task.FromResult(_tokens.TryGetValue((partner, PartnerConnector.NormalizeAccount(account)), out var t) ? t : null);

    /// <inheritdoc />
    public Task SetAsync(PartnerToken token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        _tokens[(token.Partner, PartnerConnector.NormalizeAccount(token.Account))] = token;
        return Task.CompletedTask;
    }
}

/// <summary>
/// Keeps one small JSON file per partner account in a directory, by default <c>%LOCALAPPDATA%\gym-automation\tokens</c>.
/// Files are not encrypted: protect the directory like the credentials. Meant for the CLI and single-machine jobs.
/// </summary>
public sealed class FileTokenStore : ITokenStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Uses <paramref name="directory"/>, or <see cref="DefaultDirectory"/> when it is <see langword="null"/>.</summary>
    public FileTokenStore(string? directory = null) => Directory = directory ?? DefaultDirectory;

    /// <summary>The directory holding the token files.</summary>
    public string Directory { get; }

    /// <summary><c>%LOCALAPPDATA%\gym-automation\tokens</c> (or the platform's equivalent).</summary>
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "gym-automation", "tokens");

    /// <inheritdoc />
    public async Task<PartnerToken?> GetAsync(string partner, string account, CancellationToken cancellationToken = default)
    {
        var path = PathFor(partner, account);
        if (!File.Exists(path)) return null;
        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        try
        {
            var token = JsonSerializer.Deserialize<PartnerToken>(text, Json);
            return token is not null && token.Partner == partner ? token : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null; // unreadable entry: behave as if there were none, the next login overwrites it
        }
    }

    /// <inheritdoc />
    public async Task SetAsync(PartnerToken token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        System.IO.Directory.CreateDirectory(Directory);
        var path = PathFor(token.Partner, token.Account);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(token, Json), cancellationToken).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    // The account (an email) is hashed so it does not appear in file names.
    private string PathFor(string partner, string account)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PartnerConnector.NormalizeAccount(account))))[..16];
        return Path.Combine(Directory, $"{partner}-{hash}.token");
    }
}
