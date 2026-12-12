using System.Security.Cryptography;
using System.Text;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace TopFeed.Infrastructure.Sync;

/// <summary>One signing key. The private key is protected with Data Protection and never leaves the server.</summary>
/// <param name="PublicKey">SubjectPublicKeyInfo (DER), base64. Agents pin this value.</param>
public sealed record AgentSigningKeyEntry(string Id, string PublicKey, string PrivateKeyProtected, DateTimeOffset CreatedAt, string CreatedBy);

/// <summary>All keys TopFeed has had; the last one is current. Older ones still sign for agents that trust them.</summary>
public sealed class AgentSigningState
{
    public List<AgentSigningKeyEntry> Keys { get; set; } = [];
}

/// <summary>Public view of a key for the UI.</summary>
public sealed record AgentSigningKeyInfo(string Id, string PublicKey, string Fingerprint, DateTimeOffset CreatedAt, string CreatedBy, bool Current);

/// <summary>
/// TopFeed's own key for the push agent. The agent pins the public key when it is installed and from then on trusts
/// a new script and a check-in answer only when they carry a valid signature with that key. This protects updates and
/// the server's instructions also where the agent does not check the server certificate, and against anything between
/// the agent and TopFeed that can change traffic (for example a reverse proxy).
/// <para>
/// RSA 3072 with PKCS#1 v1.5 and SHA-256: Windows PowerShell 5.1 and openssl on Linux and macOS verify it without extra
/// modules. Every signature covers a context line first, so a signature for one purpose is never valid for another.
/// </para>
/// </summary>
public sealed class AgentSigning(IDbContextFactory<TopFeedDbContext> dbFactory, SecretProtector protector, ILogger<AgentSigning>? log = null)
{
    public const string SettingKey = "agent_signing";
    public const string ScriptContext = "topfeed-agent-script-v1";
    public const string CheckInContext = "topfeed-agent-checkin-v1";
    public const string SignatureHeader = "X-TopFeed-Signature";
    public const string KeyIdHeader = "X-TopFeed-Key-Id";
    private const int KeyBits = 3072;

    private sealed record Loaded(AgentSigningKeyEntry Entry, byte[] Pkcs8);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile List<Loaded>? _keys;
    /// <summary>IDs of the stored keys when they were last loaded, including keys this instance cannot read.</summary>
    private volatile List<string>? _storedIds;
    private long _checkedAt;

    /// <summary>
    /// How long the keys in memory are used before the stored ones are looked at again. Another instance (or a
    /// restore of the database) can add or revoke a key; without the check this instance would keep signing with a
    /// revoked key and never hand out the new one.
    /// </summary>
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Key ID: the first 16 hex characters of the SHA-256 of the public key (DER).</summary>
    public static string IdOf(string publicKey) => Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(publicKey)))[..16];

    /// <summary>SHA-256 of the public key in groups, for comparing by eye.</summary>
    public static string Fingerprint(string publicKey)
    {
        var hex = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(publicKey)));
        return string.Join(':', Enumerable.Range(0, hex.Length / 4).Select(i => hex.Substring(i * 4, 4)));
    }

    /// <summary>The bytes a signature covers: the context line, a line feed, then the data.</summary>
    public static byte[] Message(string context, ReadOnlySpan<byte> data)
    {
        var prefix = Encoding.ASCII.GetBytes(context + "\n");
        var all = new byte[prefix.Length + data.Length];
        prefix.CopyTo(all, 0);
        data.CopyTo(all.AsSpan(prefix.Length));
        return all;
    }

    public static bool Verify(string publicKey, string context, ReadOnlySpan<byte> data, string signature)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return rsa.VerifyData(Message(context, data), Convert.FromBase64String(signature), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (FormatException) { return false; }
        catch (CryptographicException) { return false; }
    }

    /// <summary>The current key (created on first use).</summary>
    public async Task<AgentSigningKeyInfo> CurrentAsync(CancellationToken ct = default) => Info((await KeysAsync(ct))[^1].Entry, true);

    /// <summary>All keys, newest last.</summary>
    public async Task<IReadOnlyList<AgentSigningKeyInfo>> AllAsync(CancellationToken ct = default)
    {
        var keys = await KeysAsync(ct);
        return keys.Select((k, i) => Info(k.Entry, i == keys.Count - 1)).ToList();
    }

    /// <summary>True when TopFeed has the key with this ID (current or older).</summary>
    public async Task<bool> KnowsAsync(string? keyId, CancellationToken ct = default) =>
        !string.IsNullOrEmpty(keyId) && (await KeysAsync(ct)).Any(k => k.Entry.Id == keyId);

    /// <summary>
    /// Signs with the key the agent trusts when TopFeed still has it, otherwise with the current key (which the agent
    /// then rejects, so the device page can say why).
    /// </summary>
    public async Task<(string KeyId, string Signature)> SignAsync(string context, ReadOnlyMemory<byte> data, string? keyId, CancellationToken ct = default)
    {
        var keys = await KeysAsync(ct);
        var key = keys.LastOrDefault(k => k.Entry.Id == keyId) ?? keys[^1];
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(key.Pkcs8, out _);
        var sig = rsa.SignData(Message(context, data.Span), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return (key.Entry.Id, Convert.ToBase64String(sig));
    }

    /// <summary>
    /// Creates a new current key. Agents trusting an older key learn the new one at their next check-in (the answer is
    /// signed with the key they trust); the older keys are kept for that.
    /// </summary>
    public async Task<AgentSigningKeyInfo> CreateNewKeyAsync(string user, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var (entity, state) = await ReadAsync(db, ct);
            var created = NewKey(user);
            state.Keys.Add(created.Entry);
            await SaveAsync(db, entity, state, user, $"new signing key {created.Entry.Id} ({Fingerprint(created.Entry.PublicKey)})", ct);
            Cache(Load(state));
            return Info(created.Entry, true);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Removes an older signing key (for example after a compromise or once all agents moved to the current key).
    /// The current key cannot be revoked directly; rotate to a new key first.
    /// </summary>
    public async Task<bool> RevokeOldKeyAsync(string keyId, string user, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(keyId)) return false;
        await _gate.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var (entity, state) = await ReadAsync(db, ct);
            if (state.Keys.Count <= 1 || state.Keys[^1].Id == keyId) return false;
            var removed = state.Keys.RemoveAll(k => k.Id == keyId);
            if (removed == 0) return false;
            await SaveAsync(db, entity, state, user, $"revoked older signing key {keyId}", ct);
            Cache(Load(state));
            return true;
        }
        finally { _gate.Release(); }
    }

    private bool IsFresh => Environment.TickCount64 - Interlocked.Read(ref _checkedAt) < (long)RefreshInterval.TotalMilliseconds;

    private List<Loaded> Cache(List<Loaded> keys)
    {
        Interlocked.Exchange(ref _checkedAt, Environment.TickCount64);
        return _keys = keys;
    }

    private async Task<List<Loaded>> KeysAsync(CancellationToken ct)
    {
        if (_keys is { Count: > 0 } cached && IsFresh) return cached;
        await _gate.WaitAsync(ct);
        try
        {
            var known = _keys is { Count: > 0 } k ? k : null;
            if (known is not null && IsFresh) return known;
            if (known is not null)
            {
                // Regular look at the stored keys: take over what another instance changed.
                try
                {
                    await using var look = await dbFactory.CreateDbContextAsync(ct);
                    var (_, current) = await ReadAsync(look, ct);
                    // Compared with the stored list as it was last loaded, not with the keys that could be read: a key
                    // this instance cannot read would otherwise mean a reload, and an error in the log, at every look.
                    if (current.Keys.Select(x => x.Id).SequenceEqual(_storedIds ?? known.Select(x => x.Entry.Id))) return Cache(known);
                    var stored = Load(current);
                    // Never a new key here: two instances that cannot read each other's keys (different Data Protection
                    // keys) would otherwise replace each other's key at every look. Load has logged what cannot be read.
                    return Cache(stored.Count > 0 ? stored : known);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // The look failed (database not reachable for a moment): keep signing with the keys in memory.
                    log?.LogWarning(ex, "The stored signing keys could not be read; the keys in memory stay in use");
                    return Cache(known);
                }
            }
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var (entity, state) = await ReadAsync(db, ct);
            var loaded = Load(state);
            if (loaded.Count == 0 || loaded[^1].Entry.Id != state.Keys[^1].Id)
            {
                // First start, or the current key cannot be read (Data Protection keys lost): a new key. Agents that
                // trust the old one reject TopFeed's answers until the install command runs again; the device page says so.
                var why = state.Keys.Count == 0 ? "signing key created" : "the stored signing key could not be read; new signing key created";
                var created = NewKey("system");
                state.Keys.Add(created.Entry);
                try
                {
                    await SaveAsync(db, entity, state, "system", $"{why}: {created.Entry.Id} ({Fingerprint(created.Entry.PublicKey)})", ct);
                    loaded.Add(created);
                    _storedIds = state.Keys.Select(x => x.Id).ToList();
                }
                catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
                {
                    // Another instance created the initial key concurrently; reload it.
                    await using var reloadDb = await dbFactory.CreateDbContextAsync(ct);
                    var (_, reloaded) = await ReadAsync(reloadDb, ct);
                    loaded = Load(reloaded);
                }
            }
            return Cache(loaded);
        }
        finally { _gate.Release(); }
    }

    private List<Loaded> Load(AgentSigningState state)
    {
        var list = new List<Loaded>();
        _storedIds = state.Keys.Select(x => x.Id).ToList();
        foreach (var k in state.Keys)
        {
            try { list.Add(new Loaded(k, Convert.FromBase64String(protector.Unprotect(k.PrivateKeyProtected)!))); }
            catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentNullException)
            {
                log?.LogError(ex, "Signing key {KeyId} cannot be read (Data Protection keys changed?)", k.Id);
            }
        }
        return list;
    }

    private Loaded NewKey(string user)
    {
        using var rsa = RSA.Create(KeyBits);
        var pub = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
        var pkcs8 = rsa.ExportPkcs8PrivateKey();
        var entry = new AgentSigningKeyEntry(IdOf(pub), pub, protector.Protect(Convert.ToBase64String(pkcs8)), DateTimeOffset.UtcNow, user);
        return new Loaded(entry, pkcs8);
    }

    private static AgentSigningKeyInfo Info(AgentSigningKeyEntry e, bool current) =>
        new(e.Id, e.PublicKey, Fingerprint(e.PublicKey), e.CreatedAt, e.CreatedBy, current);

    private static async Task<(SettingEntity? Entity, AgentSigningState State)> ReadAsync(TopFeedDbContext db, CancellationToken ct)
    {
        var entity = await db.Settings.FirstOrDefaultAsync(s => s.Key == SettingKey, ct);
        return (entity, Json.TryRead<AgentSigningState>(entity?.ValueJson) ?? new AgentSigningState());
    }

    /// <summary>Saves the keys. The audit entry names the key, never key material.</summary>
    private static async Task SaveAsync(TopFeedDbContext db, SettingEntity? entity, AgentSigningState state, string user, string audit, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (entity is null) db.Settings.Add(entity = new SettingEntity { Key = SettingKey });
        entity.ValueJson = Json.Write(state);
        entity.UpdatedAt = now;
        entity.UpdatedBy = user;
        db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = user, Area = "agent", Key = "signing key", NewValue = audit });
        await db.SaveChangesAsync(ct);
    }
}
