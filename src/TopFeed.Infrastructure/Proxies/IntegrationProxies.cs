using System.Globalization;
using System.Text.RegularExpressions;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Sources.Proxies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace TopFeed.Infrastructure.Proxies;

/// <summary>
/// The integration proxies: programs in other networks that read integrations there and bring the records here. A proxy
/// registers with a secret it made for itself and waits for an admin. Everything about an integration is set in the proxy,
/// except the dry run and the pause. What a proxy says is checked, but it can still be false: a proxy that somebody took over
/// can report devices that do not exist. New integrations therefore start in dry run.
/// </summary>
public sealed partial class IntegrationProxies(IDbContextFactory<TopFeedDbContext> dbFactory, ISourceAdapterFactory adapters, IntegrationStore store, ILogger<IntegrationProxies> log)
{
    public const string AuditArea = "proxy";
    public const int MaxPending = 100;
    public const int MaxPendingPerIp = 10;
    private static readonly TimeSpan ForgetPendingAfter = TimeSpan.FromDays(7);
    /// <summary>A clock that is further off than this is shown: certificates and sign-ins of cloud services fail with it.</summary>
    public const int ClockTolerance = 300;

    /// <summary>Whether sync runs use the integration: the proxy may send, it is on there, and nobody paused it here.</summary>
    public static bool IsOn(IntegrationEntity e, bool approved) => approved && e.ProxyState == ProxiedState.On && e.ProxyProblem is null && !e.Paused;

    private static string? ReadToken(IntegrationEntity e) => e.ReadRequestedAt?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    // ---------- registration ----------

    /// <summary>Registers a proxy that nobody knows yet. It waits for an admin; with a known secret nothing changes.</summary>
    public async Task<string> EnrollAsync(string secret, ProxyHello hello, string? remoteIp, CancellationToken ct = default)
    {
        var hash = ProxyProtocol.Hash(secret);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await StatusOfAsync(db, hash, ct) is { } known) return known;
        // A proxy that waits contacts TopFeed all the time. One that stopped was given up.
        var givenUp = DateTimeOffset.UtcNow - ForgetPendingAfter;
        await db.IntegrationProxies.Where(p => p.Status == ProxyStatus.Pending && p.LastContactAt < givenUp).ExecuteDeleteAsync(ct);
        if (await db.IntegrationProxies.CountAsync(p => p.Status == ProxyStatus.Pending, ct) >= MaxPending
            || remoteIp is not null && await db.IntegrationProxies.CountAsync(p => p.Status == ProxyStatus.Pending && p.RemoteIp == remoteIp, ct) >= MaxPendingPerIp)
            return ProxyStatus.Throttled;
        var now = DateTimeOffset.UtcNow;
        var proxy = new IntegrationProxyEntity { Id = Guid.CreateVersion7(), SecretHash = hash, RequestedAt = now, LastContactAt = now, RemoteIp = remoteIp };
        Describe(proxy, hello);
        proxy.Name = NameOf(hello);
        db.IntegrationProxies.Add(proxy);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) { return ProxyStatus.Pending; } // the same request twice
        log.LogInformation("Integration proxy {Name} registered from {Address} and waits for approval (code {Code})", proxy.Name, remoteIp, ProxyProtocol.Code(hash));
        return ProxyStatus.Pending;
    }

    private static Task<string?> StatusOfAsync(TopFeedDbContext db, string hash, CancellationToken ct) =>
        db.IntegrationProxies.AsNoTracking().Where(p => p.SecretHash == hash).Select(p => p.Status).FirstOrDefaultAsync(ct);

    private static string NameOf(ProxyHello hello) => Clip(hello.Name, 100) ?? Clip(hello.Hostname, 100) ?? "Integration proxy";

    private static void Describe(IntegrationProxyEntity proxy, ProxyHello hello)
    {
        proxy.Hostname = Clip(hello.Hostname, 255);
        proxy.ProgramVersion = Clip(hello.ProgramVersion, 40);
    }

    private static string? Clip(string? text, int length)
    {
        var clean = new string((text ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length == 0 ? null : clean.Length <= length ? clean : clean[..length];
    }

    /// <summary>The proxy with this secret, whatever its status; null when there is none.</summary>
    public async Task<IntegrationProxyEntity?> FindAsync(string? secret, CancellationToken ct = default)
    {
        if (!ProxyProtocol.LooksLikeSecret(secret)) return null;
        var hash = ProxyProtocol.Hash(secret!);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.IntegrationProxies.AsNoTracking().FirstOrDefaultAsync(p => p.SecretHash == hash, ct);
    }

    // ---------- regular contact ----------

    /// <summary>Takes in what the proxy says about itself and its integrations, and answers what is paused and what to read now.</summary>
    public async Task<ProxyAnswer> CheckInAsync(Guid proxyId, ProxyCheckIn said, string? remoteIp, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // One contact of a proxy after the other.
        if (await db.IntegrationProxies.FromSql($"SELECT * FROM integration_proxies WHERE id = {proxyId} FOR UPDATE").SingleOrDefaultAsync(ct) is not { } proxy)
            return new(ProxyStatus.Unknown);
        var now = DateTimeOffset.UtcNow;
        var ahead = said.SentAt - now;
        proxy.LastContactAt = now;
        proxy.RemoteIp = remoteIp;
        proxy.ClockAheadSeconds = (int)Math.Clamp(ahead.TotalSeconds, int.MinValue, int.MaxValue);
        Describe(proxy, said);
        // Until it is approved, the proxy itself says how it is called.
        if (proxy.Status == ProxyStatus.Pending) proxy.Name = NameOf(said);
        if (proxy.Status != ProxyStatus.Approved)
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return new(proxy.Status) { Name = proxy.Name };
        }
        proxy.PassesOnAgents = said.PassesOnAgents;
        proxy.AgentAddress = said.PassesOnAgents && Uri.TryCreate(said.AgentAddress, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" ? Clip(said.AgentAddress, 300) : null;

        var stored = await db.Integrations.Where(i => i.ProxyId == proxyId).ToListAsync(ct);
        var orders = new List<ProxyOrder>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var i in said.Integrations.Take(ProxyProtocol.MaxIntegrations))
        {
            if (i is null || !IdPattern().IsMatch(i.Key ?? "") || !seen.Add(i.Key!)) continue;
            orders.Add(await TakeAsync(db, proxy, i, stored, ahead, now, ct));
        }
        foreach (var gone in stored.Where(i => i.ProxyState != ProxiedState.Removed && !seen.Contains(i.ProxyKey!)))
        {
            gone.ProxyState = ProxiedState.Removed;
            gone.ProxyProblem = null;
            Audit(db, proxy, gone.Id, gone.Name, "removed from the proxy", now);
        }
        var off = new List<string>();
        foreach (var i in stored)
        {
            i.Enabled = IsOn(i, approved: true);
            if (!i.Enabled) off.Add(i.Id);
        }
        await db.SaveChangesAsync(ct);
        await ForgetDeliveriesAsync(db, off, ct);
        await tx.CommitAsync(ct);
        return new(ProxyStatus.Approved) { Name = proxy.Name, Integrations = orders, TakesDns = true };
    }

    private async Task<ProxyOrder> TakeAsync(TopFeedDbContext db, IntegrationProxyEntity proxy, ProxyIntegration i, List<IntegrationEntity> stored, TimeSpan ahead, DateTimeOffset now, CancellationToken ct)
    {
        var name = Clip(i.Name, 200) ?? i.Key;
        // After a new installation the proxy may give other IDs. The same kind of system under the same name goes on with its records.
        var e = stored.FirstOrDefault(x => x.ProxyKey == i.Key)
            ?? stored.FirstOrDefault(x => x.ProxyState == ProxiedState.Removed && x.Type == i.Type && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        // A number is a value of the enumeration too, but not a name a proxy sends.
        if (!Enum.TryParse<IntegrationType>(i.Type, out var type) || type.ToString() != i.Type || !IntegrationRules.IsPulled(type))
            return new(i.Key, Paused: false, Problem: $"This TopFeed does not know the type \"{Clip(i.Type, 40)}\". Update TopFeed.");
        string? problem = null;
        if (e is not null && e.Type != i.Type) problem = "Another type of integration had this ID before. Give the new one another ID.";
        if (problem is null && i.UseFake && !store.FakeAllowed) problem = "This TopFeed is in production and takes no demo data.";
        if (e is null)
        {
            e = new IntegrationEntity
            {
                Id = await NewIdAsync(db, proxy.Name, i.Key, ct), Type = i.Type, Name = name, DryRun = true, Enabled = false,
                ProxyId = proxy.Id, ProxyKey = i.Key, ProxyState = ProxiedState.Off, CreatedAt = now, UpdatedAt = now,
            };
            db.Integrations.Add(e);
            stored.Add(e);
            Audit(db, proxy, e.Id, null, $"{name} ({i.Type}), added in dry run", now);
        }
        var before = Text(e);
        e.ProxyKey = i.Key;
        e.ProxyState = i.Enabled ? ProxiedState.On : ProxiedState.Off;
        e.ProxyProblem = problem;
        if (problem is null)
        {
            e.Name = name;
            e.UseFake = i.UseFake;
            e.IntervalMinutes = Math.Clamp(i.IntervalMinutes, 5, 10080);
            var shared = adapters.SettingsFor(type).Where(s => s is { Shared: true, IsSecret: false }).Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
            e.SettingsJson = Json.Write(i.Settings.Where(s => shared.Contains(s.Key)).Select(s => (s.Key, Value: Clip(s.Value, 2000))).Where(s => s.Value is not null).OrderBy(s => s.Key, StringComparer.Ordinal).ToDictionary(s => s.Key, s => s.Value!));
        }
        if (Text(e) is var after && after != before)
        {
            e.UpdatedAt = now;
            if (db.Entry(e).State != EntityState.Added) Audit(db, proxy, e.Id, before, after, now);
        }
        if (i.Last is { Error: { } error } failed && failed.Id != e.ProxyFailureId)
        {
            e.ProxyFailureId = failed.Id;
            e.ProxyFailedAt = e.LastRunAt = Earlier(failed.At - ahead, now);
            e.LastError = Clip(error, 1000);
            e.ConsecutiveFailures++;
        }
        if (i.Last is { Error: not null } && i.Answered is not null && i.Answered == ReadToken(e)) e.ReadRequestedAt = null;
        return new(i.Key, e.Paused, ReadToken(e), problem);

        static string Text(IntegrationEntity e) => $"{e.Name}|{e.ProxyState} in the proxy|every {e.IntervalMinutes} min|fake={e.UseFake}|{e.SettingsJson}{(e.ProxyProblem is null ? "" : $"|{e.ProxyProblem}")}";
    }

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    /// <summary>An ID that says where the integration is: "ot-hall-3-vcenter".</summary>
    private static async Task<string> NewIdAsync(TopFeedDbContext db, string proxyName, string key, CancellationToken ct)
    {
        var place = NotInId().Replace(proxyName.ToLowerInvariant(), "-").Trim('-');
        if (place.Length > 18) place = place[..18].Trim('-');
        var wanted = place.Length == 0 ? key : $"{place}-{key}";
        if (wanted.Length > 38) wanted = wanted[..38].Trim('-');
        for (var n = 1; ; n++)
        {
            var id = n == 1 ? wanted : $"{wanted}-{n}";
            // The records of an integration that was deleted keep its ID, and they must not come back with this one.
            if (!db.Integrations.Local.Any(i => i.Id == id) && !await db.Integrations.AnyAsync(i => i.Id == id, ct)
                && !await db.SourceRecords.AnyAsync(r => r.IntegrationId == id, ct)) return id;
        }
    }

    // ---------- deliveries ----------

    /// <summary>Announces a delivery. The answer names the parts to send: after a cut connection only those that are missing.</summary>
    /// <returns><inheritdoc cref="TakePartAsync" path="/returns"/></returns>
    public async Task<(ProxySnapshotAnswer Answer, string? WaitedFor)> AnnounceAsync(Guid proxyId, ProxySnapshot s, CancellationToken ct = default)
    {
        if (s.Id == Guid.Empty || s.Parts is < 0 or > ProxyProtocol.MaxParts || s.Records is < 0 or > ProxyProtocol.MaxRecords || s.DnsParts < 0 || s.DnsParts > s.Parts || s.Parts == s.DnsParts != (s.Records == 0))
            return Refused("The delivery is too large, or its description is wrong.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Integrations.AsNoTracking().FirstOrDefaultAsync(i => i.ProxyId == proxyId && i.ProxyKey == s.Integration, ct) is not { } e) return Refused("TopFeed does not know this integration yet.");
        if (e.ProxySnapshotId == s.Id) return (Done, null);
        if (!e.Enabled) return Refused("The integration is paused or switched off.");
        var known = await db.ProxySnapshots.FirstOrDefaultAsync(x => x.Id == s.Id && x.ProxyId == proxyId && x.IntegrationId == e.Id, ct);
        if (known is null)
        {
            // A read that was not finished is of no use any more.
            await db.ProxySnapshots.Where(x => x.IntegrationId == e.Id && x.CompletedAt == null).ExecuteDeleteAsync(ct);
            var now = DateTimeOffset.UtcNow;
            db.ProxySnapshots.Add(known = new ProxySnapshotEntity
            {
                Id = s.Id, ProxyId = proxyId, IntegrationId = e.Id, StartedAt = now, ReadAt = Earlier(now - (s.SentAt - s.ReadAt), now),
                Parts = s.Parts, DnsParts = s.DnsParts, DnsComplete = s.DnsComplete, Records = s.Records, IsComplete = s.IsComplete, Answers = Clip(s.Answers, 40),
                WarningsJson = Json.Write(s.Warnings.Take(50).Select(w => Clip(w, 1000)).OfType<string>()),
            });
            await db.SaveChangesAsync(ct);
        }
        var have = await db.ProxySnapshotParts.Where(p => p.SnapshotId == s.Id).Select(p => p.Number).ToListAsync(ct);
        var missing = Enumerable.Range(0, known.Parts).Except(have).ToList();
        var waitedFor = missing.Count == 0 ? await CompleteAsync(db, known, ct) : null;
        await tx.CommitAsync(ct);
        return (missing.Count == 0 ? Done : new(ProxySnapshotAnswer.Send, missing), waitedFor);
    }

    /// <summary>One part of an announced delivery. With the last one the delivery waits for the next sync run.</summary>
    /// <returns>The answer, and the integration an admin waits for: somebody pressed "Sync now".</returns>
    public async Task<(ProxySnapshotAnswer Answer, string? WaitedFor)> TakePartAsync(Guid proxyId, Guid snapshotId, int number, byte[] data, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var about = await (from s in db.ProxySnapshots where s.Id == snapshotId && s.ProxyId == proxyId
                           join i in db.Integrations on s.IntegrationId equals i.Id select new { i.Type, i.Enabled, s.Parts, s.DnsParts }).AsNoTracking().FirstOrDefaultAsync(ct);
        if (about is null || !about.Enabled || number < 0 || number >= about.Parts)
            return Refused("TopFeed does not wait for this part.");
        var records = 0;
        try
        {
            if (number >= about.Parts - about.DnsParts) ProxyRecords.UnpackZones(data);
            else records = ProxyRecords.Unpack(data, new IntegrationConfig { Id = "", Name = "", Type = Enum.Parse<IntegrationType>(about.Type) }.SourceKind).Count;
        }
        catch (InvalidDataException ex)
        {
            log.LogWarning("A delivery of integration proxy {Proxy} was refused: {Reason}", proxyId, ex.Message);
            await db.ProxySnapshots.Where(s => s.Id == snapshotId && s.CompletedAt == null).ExecuteDeleteAsync(ct);
            return Refused($"TopFeed cannot use the delivery: {ex.Message}.");
        }
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Of two parts at the same moment, one of them has to be the last.
        if (await db.ProxySnapshots.FromSql($"SELECT * FROM proxy_snapshots WHERE id = {snapshotId} AND completed_at IS NULL FOR UPDATE").SingleOrDefaultAsync(ct) is not { } snapshot)
            return await db.ProxySnapshots.AnyAsync(s => s.Id == snapshotId, ct) ? (Done, null) : Refused("TopFeed does not wait for this delivery any more.");
        if (!await db.ProxySnapshotParts.AnyAsync(p => p.SnapshotId == snapshotId && p.Number == number, ct))
        {
            db.ProxySnapshotParts.Add(new ProxySnapshotPartEntity { SnapshotId = snapshotId, Number = number, Records = records, Data = data });
            await db.SaveChangesAsync(ct);
        }
        var have = await db.ProxySnapshotParts.Where(p => p.SnapshotId == snapshotId).Select(p => new { p.Number, p.Records }).ToListAsync(ct);
        if (have.Count < snapshot.Parts)
        {
            await tx.CommitAsync(ct);
            return (new(ProxySnapshotAnswer.Send, [.. Enumerable.Range(0, snapshot.Parts).Except(have.Select(h => h.Number))]), null);
        }
        if (have.Sum(h => h.Records) != snapshot.Records)
        {
            db.ProxySnapshots.Remove(snapshot);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Refused("The delivery does not have as many records as announced.");
        }
        var waitedFor = await CompleteAsync(db, snapshot, ct);
        await tx.CommitAsync(ct);
        return (Done, waitedFor);
    }

    private static readonly ProxySnapshotAnswer Done = new(ProxySnapshotAnswer.Done, []);
    private static (ProxySnapshotAnswer, string?) Refused(string why) => (new(ProxySnapshotAnswer.Refused, [], why), null);

    private static async Task<string?> CompleteAsync(TopFeedDbContext db, ProxySnapshotEntity snapshot, CancellationToken ct)
    {
        snapshot.CompletedAt = DateTimeOffset.UtcNow;
        var e = await db.Integrations.SingleAsync(i => i.Id == snapshot.IntegrationId, ct);
        e.ProxySnapshotId = snapshot.Id;
        var asked = snapshot.Answers is not null && snapshot.Answers == ReadToken(e);
        if (asked) e.ReadRequestedAt = null;
        await db.SaveChangesAsync(ct);
        // The newest delivery counts. One that a sync run is applying right now is locked, and the run removes it.
        await db.Database.ExecuteSqlAsync($"DELETE FROM proxy_snapshots WHERE id IN (SELECT id FROM proxy_snapshots WHERE integration_id = {snapshot.IntegrationId} AND id <> {snapshot.Id} FOR UPDATE SKIP LOCKED)", ct);
        return asked ? e.Id : null;
    }

    /// <summary>Deliveries of integrations that are off are never applied: they would be old when it is on again.</summary>
    private static async Task ForgetDeliveriesAsync(TopFeedDbContext db, IReadOnlyCollection<string> integrations, CancellationToken ct)
    {
        if (integrations.Count == 0) return;
        var ids = integrations.ToArray();
        await db.Database.ExecuteSqlAsync($"DELETE FROM proxy_snapshots WHERE id IN (SELECT id FROM proxy_snapshots WHERE integration_id = ANY({ids}) FOR UPDATE SKIP LOCKED)", ct);
    }

    // ---------- what an admin decides ----------

    public async Task<IReadOnlyList<IntegrationProxyEntity>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.IntegrationProxies.AsNoTracking().OrderBy(p => p.Name).ThenBy(p => p.Id).ToListAsync(ct);
    }

    /// <summary>Approves a proxy: one that waits, or one that was rejected or revoked before.</summary>
    /// <param name="replaces">An older proxy whose integrations and records this one goes on with, for example after a new installation.</param>
    public async Task ApproveAsync(Guid id, string name, Guid? replaces, string user, CancellationToken ct = default)
    {
        if (Clip(name, 100) is not { } clean) throw new InvalidOperationException("A name is required.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var proxy = await LockAsync(db, id, ct);
        if (proxy.Status == ProxyStatus.Approved) throw new InvalidOperationException($"{proxy.Name} is approved already.");
        var now = DateTimeOffset.UtcNow;
        var before = proxy.Status;
        if (replaces is { } oldId)
        {
            if (oldId == id) throw new InvalidOperationException("A proxy cannot replace itself.");
            var old = await LockAsync(db, oldId, ct);
            if (await db.Integrations.AnyAsync(i => i.ProxyId == id, ct)) throw new InvalidOperationException($"{proxy.Name} has integrations of its own already.");
            foreach (var i in await db.Integrations.Where(i => i.ProxyId == oldId).ToListAsync(ct))
            {
                i.ProxyId = id;
                // Until the new proxy says what it has.
                i.ProxyState = ProxiedState.Removed;
                i.Enabled = false;
            }
            await db.AgentEnrollments.Where(a => a.ProxyId == oldId).ExecuteUpdateAsync(s => s.SetProperty(a => a.ProxyId, id), ct);
            await db.ProxySnapshots.Where(s => s.ProxyId == oldId).ExecuteDeleteAsync(ct);
            db.IntegrationProxies.Remove(old);
            db.ConfigAudit.Add(Entry(user, old.Name, old.Status, $"replaced by {clean} (code {ProxyProtocol.Code(proxy.SecretHash)})", now));
        }
        proxy.Status = ProxyStatus.Approved;
        proxy.Name = clean;
        proxy.DecidedAt = now;
        proxy.DecidedBy = user;
        db.ConfigAudit.Add(Entry(user, clean, before, $"approved (code {ProxyProtocol.Code(proxy.SecretHash)}, {proxy.Hostname ?? "no host name"}, {proxy.RemoteIp})", now));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Rejects a proxy that waits, or takes the approval back. It is told so at its next contact and stops.</summary>
    public async Task RevokeAsync(Guid id, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var proxy = await LockAsync(db, id, ct);
        if (proxy.Status is ProxyStatus.Rejected or ProxyStatus.Revoked) return;
        var now = DateTimeOffset.UtcNow;
        var next = proxy.Status == ProxyStatus.Pending ? ProxyStatus.Rejected : ProxyStatus.Revoked;
        db.ConfigAudit.Add(Entry(user, proxy.Name, proxy.Status, next, now));
        proxy.Status = next;
        proxy.DecidedAt = now;
        proxy.DecidedBy = user;
        await db.Integrations.Where(i => i.ProxyId == id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Enabled, false).SetProperty(i => i.ReadRequestedAt, (DateTimeOffset?)null), ct);
        await db.ProxySnapshots.Where(s => s.ProxyId == id).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        log.LogWarning("Integration proxy {Name} was {Status} by {User}", proxy.Name, next, user);
    }

    /// <summary>Forgets a proxy that is not approved (any more), with its integrations and their records.</summary>
    public async Task DeleteAsync(Guid id, string user, CancellationToken ct = default)
    {
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var proxy = await db.IntegrationProxies.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw NotThere();
            if (proxy.Status == ProxyStatus.Approved) throw new InvalidOperationException("Take the approval back first.");
            foreach (var i in await db.Integrations.Where(i => i.ProxyId == id).Select(i => i.Id).ToListAsync(ct)) await store.DeleteAsync(i, user, ct);
            await db.ProxySnapshots.Where(s => s.ProxyId == id).ExecuteDeleteAsync(ct);
            await db.AgentEnrollments.Where(a => a.ProxyId == id).ExecuteUpdateAsync(s => s.SetProperty(a => a.ProxyId, (Guid?)null), ct);
            db.IntegrationProxies.Remove(proxy);
            db.ConfigAudit.Add(Entry(user, proxy.Name, proxy.Status, "(deleted)", DateTimeOffset.UtcNow));
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task RenameAsync(Guid id, string name, string user, CancellationToken ct = default)
    {
        if (Clip(name, 100) is not { } clean) throw new InvalidOperationException("A name is required.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var proxy = await db.IntegrationProxies.FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw NotThere();
        if (proxy.Name == clean) return;
        db.ConfigAudit.Add(Entry(user, clean, proxy.Name, clean, DateTimeOffset.UtcNow));
        proxy.Name = clean;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The two things TopFeed decides about an integration of a proxy.</summary>
    public async Task SetAsync(string integrationId, bool dryRun, bool paused, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var e = await db.Integrations.FromSql($"SELECT * FROM integrations WHERE id = {integrationId} FOR UPDATE").SingleOrDefaultAsync(ct);
        if (e?.ProxyId is not { } proxyId) throw new InvalidOperationException("This integration does not belong to an integration proxy (any more).");
        if (e.DryRun == dryRun && e.Paused == paused) return;
        var now = DateTimeOffset.UtcNow;
        db.ConfigAudit.Add(new ConfigAuditEntity { At = now, User = user, Area = "integration", Key = e.Id, OldValue = $"dry={e.DryRun}|paused={e.Paused}", NewValue = $"dry={dryRun}|paused={paused}" });
        // After a pause the records are old.
        if (e.Paused && !paused) e.ReadRequestedAt = now;
        if (paused) e.ReadRequestedAt = null;
        e.DryRun = dryRun;
        e.Paused = paused;
        e.Enabled = IsOn(e, await db.IntegrationProxies.AnyAsync(p => p.Id == proxyId && p.Status == ProxyStatus.Approved, ct));
        e.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        if (!e.Enabled) await ForgetDeliveriesAsync(db, [e.Id], ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Asks the proxy to read an integration now. It does so at its next contact, and the records are used as soon as they are here.</summary>
    public async Task ReadNowAsync(string integrationId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        if (await db.Integrations.Where(i => i.Id == integrationId && i.ProxyId != null && i.Enabled).ExecuteUpdateAsync(s => s.SetProperty(i => i.ReadRequestedAt, now), ct) == 0)
            throw new InvalidOperationException("The integration is off or paused, or its proxy is not approved.");
    }

    private static async Task<IntegrationProxyEntity> LockAsync(TopFeedDbContext db, Guid id, CancellationToken ct) =>
        await db.IntegrationProxies.FromSql($"SELECT * FROM integration_proxies WHERE id = {id} FOR UPDATE").SingleOrDefaultAsync(ct) ?? throw NotThere();

    private static InvalidOperationException NotThere() => new("This proxy no longer exists.");

    private static ConfigAuditEntity Entry(string user, string proxy, string? before, string after, DateTimeOffset at) =>
        new() { At = at, User = user, Area = AuditArea, Key = proxy, OldValue = before, NewValue = after };

    /// <summary>What a proxy changed about its integrations.</summary>
    private static void Audit(TopFeedDbContext db, IntegrationProxyEntity proxy, string integrationId, string? before, string after, DateTimeOffset at) =>
        db.ConfigAudit.Add(new ConfigAuditEntity { At = at, User = $"proxy {proxy.Name}", Area = "integration", Key = integrationId, OldValue = before, NewValue = after });

    [GeneratedRegex(ProxyProtocol.IdPattern)]
    private static partial Regex IdPattern();
    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotInId();
}
