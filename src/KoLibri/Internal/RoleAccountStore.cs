using System.Text.Json;
using CoreBasis = KoLibri.Core.Basis;

namespace KoLibri.Internal;

/// <summary>
/// Default <see cref="IAccountStore"/> in 0.5: the account files of 0.4 (accounts.json plus the encrypted
/// secret store), so CLI, MCP and Desktop keep their stored sessions. 0.4 knew two roles only, so the ids are
/// fixed: <c>main</c> and <c>mallbot</c>. Labels and tags live in a small side file.
/// Free account ids need a custom <see cref="KolibriOptions.AccountStore"/> until the store migration lands.
/// </summary>
internal sealed class RoleAccountStore : IAccountStore
{
    private readonly string _accountsPath;
    private readonly string _labelsPath;
    private readonly string? _secretsPath;

    public RoleAccountStore(string? stateDirectory)
    {
        if (stateDirectory is null)
        {
            _accountsPath = CoreBasis.JsonFileAccountStore.DefaultPath();
            _labelsPath = Path.Combine(Path.GetDirectoryName(_accountsPath)!, "kolibri-account-labels.json");
        }
        else
        {
            var root = Path.GetFullPath(stateDirectory);
            _accountsPath = Path.Combine(root, "accounts.json");
            _secretsPath = Path.Combine(root, "secrets");
            _labelsPath = Path.Combine(root, "account-labels.json");
        }
    }

    private CoreBasis.AccountSessionManager CreateManager() =>
        new(new CoreBasis.JsonFileAccountStore(_accountsPath), new CoreBasis.FileSecretStore(_secretsPath));

    public static string IdOf(CoreBasis.AccountRole role) => role == CoreBasis.AccountRole.Main ? "main" : "mallbot";

    public static CoreBasis.AccountRole RoleOf(AccountId id) => id.Value.Trim().ToLowerInvariant() switch
    {
        "main" => CoreBasis.AccountRole.Main,
        "mallbot" => CoreBasis.AccountRole.Mallbot,
        _ => throw new KolibriException(
            $"The default account store of 0.5 knows the ids 'main' and 'mallbot' only (not '{id}'). " +
            "Pass LoginOptions.AccountId = \"main\" or \"mallbot\", or set KolibriOptions.AccountStore.")
    };

    public async Task<IReadOnlyList<AccountRecord>> LoadAsync(CancellationToken cancellationToken)
    {
        using var fileLock = await LockAsync(cancellationToken).ConfigureAwait(false);
        return await LoadAsync(CreateManager(), ReadLabels(), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<AccountRecord>> LoadAsync(CoreBasis.AccountSessionManager manager,
        Dictionary<string, LabelEntry> labels, CancellationToken cancellationToken)
    {
        var result = new List<AccountRecord>();
        var profiles = await manager.GetAccountsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var profile in profiles.OrderBy(profile => profile.Role))
        {
            var credentials = (await manager.GetSessionAsync(profile.Role, includeExpired: true, cancellationToken).ConfigureAwait(false))?.Credentials;
            result.Add(ToRecord(profile, credentials, labels));
        }
        return result;
    }

    private static AccountRecord ToRecord(CoreBasis.AccountProfile profile, CoreBasis.AccountCredentials? credentials,
        Dictionary<string, LabelEntry> labels)
    {
        var id = IdOf(profile.Role);
        labels.TryGetValue(id, out var label);
        var account = new Account(new AccountId(id), profile.DisplayName,
            int.TryParse(profile.PlayerId, out var playerId) ? playerId : null, label?.Label, label?.Tags ?? new[] { id });
        var userAgent = credentials?.UserAgent;
        if (string.IsNullOrWhiteSpace(userAgent) && !string.IsNullOrWhiteSpace(credentials?.CookieHeader))
            userAgent = CoreBasis.KoLUserAgent.LegacyValue;
        return new AccountRecord(account, credentials?.CookieHeader, credentials?.Password, credentials?.ExpiresAt)
        {
            UserAgent = userAgent
        };
    }

    public Task SaveAsync(AccountRecord record, CancellationToken cancellationToken)
        => SaveAsync(record, isLogin: false, label: null, cancellationToken);

    internal Task<AccountRecord> SaveLoginAsync(AccountRecord record, string userAgent, string? label, CancellationToken cancellationToken)
        => SaveAsync(record with { UserAgent = userAgent }, isLogin: true, label, cancellationToken);

    private async Task<AccountRecord> SaveAsync(AccountRecord record, bool isLogin, string? label, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var role = RoleOf(record.Account.Id);
        using var fileLock = await LockAsync(cancellationToken).ConfigureAwait(false);
        var labels = ReadLabels();
        var manager = CreateManager();
        var current = await manager.GetProfileAsync(role, cancellationToken).ConfigureAwait(false);
        var hasCredentials = !string.IsNullOrWhiteSpace(record.CookieHeader) || !string.IsNullOrEmpty(record.Password);
        var previous = hasCredentials
            ? (await manager.GetSessionAsync(role, includeExpired: true, cancellationToken).ConfigureAwait(false))?.Credentials
            : null;
        var playerId = record.Account.PlayerId?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (current is null || current.DisplayName != record.Account.PlayerName || current.PlayerId != (playerId ?? current.PlayerId))
        {
            await manager.SetProfileAsync(new CoreBasis.AccountProfile
            {
                Id = current?.Id ?? IdOf(role),
                DisplayName = record.Account.PlayerName,
                Role = role,
                PlayerId = playerId ?? current?.PlayerId,
                Endpoint = current?.Endpoint,
                Enabled = true
            }, cancellationToken).ConfigureAwait(false);
        }
        if (!hasCredentials)
        {
            await manager.ClearCredentialsAsync(role, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var sameCookie = previous?.CookieHeader == record.CookieHeader;
            var userAgent = record.UserAgent ?? (sameCookie ? previous?.UserAgent : null);
            await manager.SetCredentialsAsync(role, new CoreBasis.AccountCredentials
            {
                CookieHeader = record.CookieHeader,
                AccessToken = (sameCookie ? previous?.AccessToken : null) ?? SessionToken(record.CookieHeader),
                Username = record.Account.PlayerName,
                Password = record.Password,
                UserAgent = userAgent,
                ExpiresAt = record.ExpiresAt
            }, cancellationToken).ConfigureAwait(false);
        }
        var id = IdOf(role);
        if (isLogin)
        {
            labels.TryGetValue(id, out var fresh);
            record = record with { Account = record.Account with { Label = label ?? fresh?.Label, Tags = fresh?.Tags ?? new[] { id } } };
        }
        if (!isLogin || label is not null)
            WriteLabel(labels, id, record.Account.Label, record.Account.Tags);
        return record;
    }

    internal async Task<AccountRecord> SaveReconnectAsync(Account account, string? cookieHeader, string userAgent,
        DateTimeOffset? expiresAt, CancellationToken cancellationToken)
    {
        var role = RoleOf(account.Id);
        using var fileLock = await LockAsync(cancellationToken).ConfigureAwait(false);
        var labels = ReadLabels();
        var manager = CreateManager();
        var current = await manager.GetSessionAsync(role, includeExpired: true, cancellationToken).ConfigureAwait(false);
        if (current is null || !KolibriClient.SameReconnectPlayer(account, ToRecord(current.Profile, current.Credentials, labels).Account))
            throw new SessionExpiredException(account.Id);
        var credentials = current.Credentials with
        {
            CookieHeader = cookieHeader,
            AccessToken = (current.Credentials.CookieHeader == cookieHeader ? current.Credentials.AccessToken : null)
                ?? SessionToken(cookieHeader),
            UserAgent = userAgent,
            ExpiresAt = expiresAt
        };
        await manager.SetCredentialsAsync(role, credentials, cancellationToken).ConfigureAwait(false);
        return ToRecord(current.Profile, credentials, labels);
    }

    internal async Task<Account> SetLabelAsync(AccountId id, string? label, IReadOnlyList<string>? tags, CancellationToken cancellationToken)
    {
        var role = RoleOf(id);
        using var fileLock = await LockAsync(cancellationToken).ConfigureAwait(false);
        var labels = ReadLabels();
        var records = await LoadAsync(CreateManager(), labels, cancellationToken).ConfigureAwait(false);
        var record = records.FirstOrDefault(r => r.Account.Id.Value == IdOf(role))
            ?? throw new KolibriException($"No stored account '{id}'.");
        var account = record.Account with { Label = label, Tags = tags ?? record.Account.Tags };
        WriteLabel(labels, IdOf(role), label, account.Tags);
        return AccountRegistry.ToAccount(record with { Account = account });
    }

    internal async Task LogoutAsync(AccountId id, CancellationToken cancellationToken)
    {
        var role = RoleOf(id);
        using var fileLock = await LockAsync(cancellationToken).ConfigureAwait(false);
        var manager = CreateManager();
        if (await manager.GetProfileAsync(role, cancellationToken).ConfigureAwait(false) is null)
            throw new KolibriException($"No stored account '{id}'.");
        await manager.ClearCredentialsAsync(role, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(AccountId id, CancellationToken cancellationToken)
    {
        var role = RoleOf(id);
        using var fileLock = await LockAsync(cancellationToken).ConfigureAwait(false);
        var labels = ReadLabels();
        // 0.4's store cannot drop a role profile; removing forgets the secret, which ends every session.
        await CreateManager().ClearCredentialsAsync(role, cancellationToken).ConfigureAwait(false);
        WriteLabel(labels, IdOf(role), null, null);
    }

    /// <summary>0.4 kept the session cookie value as access token; the secret store requires one of token or password.</summary>
    private static string? SessionToken(string? cookieHeader)
    {
        if (string.IsNullOrWhiteSpace(cookieHeader)) return null;
        var pairs = cookieHeader.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToArray();
        return pairs.FirstOrDefault(p => p[0].Equals("charpwd", StringComparison.OrdinalIgnoreCase))?[1]
               ?? pairs.FirstOrDefault(p => p[0].Equals("PHPSESSID", StringComparison.OrdinalIgnoreCase))?[1]
               ?? cookieHeader;
    }

    private sealed record LabelEntry(string? Label, string[]? Tags);

    private Dictionary<string, LabelEntry> ReadLabels()
    {
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, LabelEntry>>(File.ReadAllText(_labelsPath))
                ?? throw new JsonException("Account labels must be a JSON object.");
            if (map.Values.Any(label => label is null)) throw new JsonException("Account labels contain an empty entry.");
            return new(map, StringComparer.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException) { return new(StringComparer.OrdinalIgnoreCase); }
        catch (DirectoryNotFoundException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    private void WriteLabel(Dictionary<string, LabelEntry> map, string id, string? label, IReadOnlyList<string>? tags)
    {
        var defaultTags = tags is null || (tags.Count == 1 && tags[0] == id) || tags.Count == 0;
        if (label is null && defaultTags) map.Remove(id);
        else map[id] = new LabelEntry(label, tags?.ToArray());
        var temp = $"{_labelsPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(map));
            File.Move(temp, _labelsPath, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private async Task<FileStream> LockAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(_accountsPath)!);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(_accountsPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
