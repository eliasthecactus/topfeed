using System.Collections.Concurrent;
using System.Diagnostics;
using TopFeed.Proxy.Link;

namespace TopFeed.Proxy.Reading;

/// <summary>Where the connection to TopFeed stands.</summary>
/// <param name="Status">The last answer (<see cref="ProxyStatus"/>); null: none since the start.</param>
/// <param name="At">When that answer came.</param>
/// <param name="Error">Why there is no answer now.</param>
public sealed record Contact(string? Status = null, DateTimeOffset? At = null, string? Error = null, DateTimeOffset? ErrorSince = null, string? Message = null, string? NameInTopFeed = null, bool TakesDns = false)
{
    public bool Works => Status == ProxyStatus.Approved && Error is null;
}

/// <summary>What happens with one integration, for the pages. A copy: the worker goes on.</summary>
public sealed record ReadingState
{
    public bool Reading { get; init; }
    public ProxyAttempt? Last { get; init; }
    /// <summary>Records of the last read that worked, and when it was.</summary>
    public int? Records { get; init; }
    public DateTimeOffset? ReadAt { get; init; }
    public TimeSpan? Took { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public DateTimeOffset? DeliveredAt { get; init; }
    /// <summary>Records that wait because TopFeed does not take them now, and why.</summary>
    public bool Waiting { get; init; }
    public string? DeliveryProblem { get; init; }
    public bool Paused { get; init; }
    /// <summary>Why TopFeed does not take this integration at all.</summary>
    public string? Refused { get; init; }
    public DateTimeOffset? NextAt { get; init; }
}

/// <summary>
/// Contacts TopFeed every half minute, reads the integrations that are due and sends what they returned. Nothing is read while
/// TopFeed does not want it: the proxy is not approved, the integration is paused there or off here. What was read is kept in
/// memory until TopFeed has it, never on the disk.
/// </summary>
public sealed class ProxyWorker(ProxyConnection connection, TopFeedClient topfeed, ProxyIntegrations integrations, ISourceAdapterFactory adapters, ILogger<ProxyWorker> log) : BackgroundService
{
    /// <summary>A proxy that is not wanted asks less often. An admin can ask at once on the page Status.</summary>
    private static readonly TimeSpan RefusedInterval = TimeSpan.FromMinutes(1);
    /// <summary>After a read that failed, at the latest.</summary>
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan LongestRead = TimeSpan.FromHours(3);

    private sealed class Work(StoredIntegration integration)
    {
        public readonly StoredIntegration Integration = integration;
        public readonly CancellationTokenSource Stop = new();
        private readonly Lock gate = new();
        public ReadingState State { get; private set; } = new();
        public Task Running = Task.CompletedTask;
        public Delivery? Waiting;
        /// <summary>The request of TopFeed to read now that the last read answered.</summary>
        public string? Answered;
        /// <summary>Somebody asked for it in this proxy.</summary>
        public bool ReadNow;

        /// <summary>The loop and a read change the state at the same time: neither may lose what the other one wrote.</summary>
        public void Update(Func<ReadingState, ReadingState> change)
        {
            lock (gate) State = change(State);
        }
    }

    /// <param name="DnsParts">The DNS zones. Left out for a TopFeed that does not take them yet.</param>
    private sealed record Delivery(Guid Id, DateTimeOffset ReadAt, IReadOnlyList<byte[]> Parts, IReadOnlyList<byte[]> DnsParts, bool DnsComplete, int Records, bool IsComplete, IReadOnlyList<string> Warnings, string? Answers);

    private readonly ConcurrentDictionary<string, Work> works = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly SemaphoreSlim readers = new(3, 3);
    private Contact contact = new();

    public Contact Contact => contact;
    public ReadingState StateOf(string integrationId) => works.TryGetValue(integrationId, out var w) ? w.State : new();
    /// <summary>Raised when something the pages show has changed.</summary>
    public event Action? Changed;

    /// <summary>Contacts TopFeed now and not only after the interval.</summary>
    public void Wake()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Reads an integration now.</summary>
    public void ReadNow(string integrationId)
    {
        if (works.TryGetValue(integrationId, out var w)) w.ReadNow = true;
        Wake();
    }

    /// <summary>Waits until nothing is read or sent any more.</summary>
    public Task WhenIdleAsync() => Task.WhenAll(works.Values.Select(w => w.Running));

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        connection.Changed += Wake;
        integrations.Changed += Wake;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try { await ContactAsync(stop); }
                catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested) { log.LogError(ex, "The contact with TopFeed failed"); }
                await wake.WaitAsync(contact.Status is ProxyStatus.Rejected or ProxyStatus.Revoked or ProxyStatus.UpdateProxy or ProxyStatus.UpdateTopFeed ? RefusedInterval : ProxyProtocol.Interval, stop);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            connection.Changed -= Wake;
            integrations.Changed -= Wake;
            foreach (var w in works.Values) w.Stop.Cancel();
            // What is being sent ends here and not in the middle of the next start. The records come again with the next read.
            await Task.WhenAny(WhenIdleAsync(), Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None));
        }
    }

    /// <summary>One contact: says how things are here, and starts what is due.</summary>
    public async Task ContactAsync(CancellationToken ct = default)
    {
        Follow();
        if (connection.Settings.Url is null)
        {
            Set(new Contact());
            return;
        }
        ProxyAnswer answer;
        try
        {
            answer = await topfeed.CheckInAsync(Say(), ct);
            // TopFeed does not know this proxy (any more): register, and wait for an admin.
            if (answer.Status == ProxyStatus.Unknown) answer = await topfeed.EnrollAsync(Hello(), ct);
        }
        catch (TopFeedException ex)
        {
            if (contact.Error != ex.Message) log.LogWarning("No contact with TopFeed: {Reason}", ex.Message);
            Set(contact with { Error = ex.Message, ErrorSince = contact.ErrorSince ?? DateTimeOffset.UtcNow });
            return;
        }
        if (contact.Status != answer.Status || contact.Error is not null) log.LogInformation("TopFeed answers: {Status}", answer.Status);
        Set(new Contact(answer.Status, DateTimeOffset.UtcNow, Message: answer.Message, NameInTopFeed: answer.Name, TakesDns: answer.TakesDns));
        if (answer.Status == ProxyStatus.Approved) Start(answer.Integrations, ct);
        // Not wanted: what waits is dropped, and what is being read is not needed.
        else foreach (var (id, w) in works) Replace(id, w);
    }

    private void Set(Contact next)
    {
        contact = next;
        Changed?.Invoke();
    }

    private ProxyHello Hello() => new() { Name = connection.Settings.Name, Hostname = Environment.MachineName, ProgramVersion = ProxyApp.Version };

    private ProxyCheckIn Say() => new()
    {
        Name = connection.Settings.Name, Hostname = Environment.MachineName, ProgramVersion = ProxyApp.Version, SentAt = DateTimeOffset.UtcNow,
        PassesOnAgents = connection.Settings.PassesOnAgents, AgentAddress = connection.Settings.PassesOnAgents ? connection.Settings.AgentAddress : null,
        Integrations = [.. works.Values.Select(w => new ProxyIntegration
        {
            Key = w.Integration.Id, Type = w.Integration.Type.ToString(), Name = w.Integration.Name, Enabled = w.Integration.Enabled, UseFake = w.Integration.UseFake,
            IntervalMinutes = w.Integration.IntervalMinutes, Last = w.State.Last, Answered = w.Answered,
            Settings = adapters.SettingsFor(w.Integration.Type).Where(s => s is { Shared: true, IsSecret: false }).Select(s => (s.Key, Value: w.Integration.Settings.GetValueOrDefault(s.Key)))
                .Where(s => !string.IsNullOrWhiteSpace(s.Value)).ToDictionary(s => s.Key, s => s.Value!),
        })],
    };

    /// <summary>Follows the changes on the page Integrations: what was read with other values, or is off now, is stopped and dropped.</summary>
    private void Follow()
    {
        var list = integrations.List;
        foreach (var (id, w) in works)
            if (list.All(i => i.Id != id) && works.TryRemove(id, out _)) w.Stop.Cancel();
        foreach (var i in list)
        {
            if (!works.TryGetValue(i.Id, out var w)) works[i.Id] = new Work(i);
            else if (w.Integration.Version != i.Version) Replace(i.Id, w, i);
        }
    }

    /// <summary>Stops the work on an integration and begins anew, with what is known about its last read.</summary>
    private void Replace(string id, Work old, StoredIntegration? changed = null)
    {
        if (changed is null && old is { Waiting: null, State: { Reading: false, NextAt: null } }) return;
        old.Stop.Cancel();
        var next = new Work(changed ?? old.Integration) { Answered = old.Answered };
        // Read again soon: with the new values, or as soon as TopFeed wants it again.
        next.Update(_ => old.State with { Reading = false, Waiting = false, NextAt = null, Paused = false, Refused = null, DeliveryProblem = null });
        works[id] = next;
    }

    private void Start(IReadOnlyList<ProxyOrder> orders, CancellationToken ct)
    {
        foreach (var (id, w) in works.ToArray())
        {
            // Without an order TopFeed has not heard of it yet.
            if (orders.FirstOrDefault(o => o.Key == id) is not { } order) continue;
            w.Update(s => s with { Paused = order.Paused, Refused = order.Problem });
            if (!w.Integration.Enabled) continue;
            if (order.Paused || order.Problem is not null)
            {
                Replace(id, w);
                if (works.TryGetValue(id, out var next)) next.Update(s => s with { Paused = order.Paused, Refused = order.Problem });
                continue;
            }
            if (!w.Running.IsCompleted) continue;
            var due = w.ReadNow || w.State.NextAt is null || w.State.NextAt <= DateTimeOffset.UtcNow || order.Read is not null && order.Read != w.Answered;
            if (due || w.Waiting is not null) w.Running = Task.Run(() => RunAsync(w, due, order.Read), CancellationToken.None);
        }
        Changed?.Invoke();
    }

    private async Task RunAsync(Work w, bool read, string? order)
    {
        try
        {
            if (read) await ReadAsync(w, order, w.Stop.Token);
            if (w.Waiting is not null) await DeliverAsync(w, w.Waiting, w.Stop.Token);
        }
        catch (OperationCanceledException) when (w.Stop.IsCancellationRequested) { }
        catch (Exception ex) { log.LogError(ex, "{Integration}: unexpected error", w.Integration.Name); }
        Changed?.Invoke();
    }

    private async Task ReadAsync(Work w, string? order, CancellationToken stop)
    {
        await readers.WaitAsync(stop);
        try
        {
            w.ReadNow = false;
            w.Update(s => s with { Reading = true });
            Changed?.Invoke();
            var (id, started, timer) = (Guid.NewGuid(), DateTimeOffset.UtcNow, Stopwatch.StartNew());
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(LongestRead);
            try
            {
                var config = integrations.ConfigOf(w.Integration);
                if (config.SecretsUnreadable) throw new InvalidOperationException("The stored credentials cannot be read (were the keys of the data folder lost?). Enter them again.");
                var result = await adapters.Get(config).FetchAsync(config, limit.Token);
                var parts = ProxyRecords.Pack(result.Records);
                var dns = result.Dns is { } read ? ProxyRecords.PackZones(read.Zones) : [];
                if (parts.Count + dns.Count > ProxyProtocol.MaxParts || result.Records.Count > ProxyProtocol.MaxRecords) throw new InvalidOperationException($"The system returned more than TopFeed takes ({result.Records.Count} records).");
                stop.ThrowIfCancellationRequested();
                // A newer read replaces one that still waits.
                w.Waiting = new(id, started, parts, dns, result.Dns?.IsComplete == true, result.Records.Count, result.IsComplete, result.Warnings, order);
                w.Update(s => s with
                {
                    Last = new(id, started), Records = result.Records.Count, ReadAt = started, Took = timer.Elapsed, Warnings = result.Warnings, Waiting = true, DeliveryProblem = null,
                    NextAt = started + TimeSpan.FromMinutes(w.Integration.IntervalMinutes),
                });
                log.LogInformation("{Integration}: {Count} records read in {Seconds:0.0} s", w.Integration.Name, result.Records.Count, timer.Elapsed.TotalSeconds);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                var error = ex is OperationCanceledException ? limit.IsCancellationRequested ? $"The read took longer than {LongestRead.TotalHours:0} hours and was stopped." : "The system does not answer in time." : ex.Message;
                log.LogWarning(ex, "{Integration}: the read failed", w.Integration.Name);
                w.Update(s => s with { Last = new(id, DateTimeOffset.UtcNow, error), NextAt = started + TimeSpan.FromMinutes(Math.Min(w.Integration.IntervalMinutes, RetryAfter.TotalMinutes)) });
                // TopFeed shall know at once.
                Wake();
            }
            w.Answered = order ?? w.Answered;
        }
        finally
        {
            readers.Release();
            w.Update(s => s with { Reading = false });
        }
    }

    private async Task DeliverAsync(Work w, Delivery d, CancellationToken stop)
    {
        var dns = contact.TakesDns ? d.DnsParts : [];
        IReadOnlyList<byte[]> parts = [.. d.Parts, .. dns];
        try
        {
            // Twice: after parts that got lost, TopFeed names the ones it still misses.
            for (var i = 0; i < 3; i++)
            {
                var answer = await topfeed.AnnounceAsync(new()
                {
                    Id = d.Id, Integration = w.Integration.Id, SentAt = DateTimeOffset.UtcNow, ReadAt = d.ReadAt, Parts = parts.Count, DnsParts = dns.Count, DnsComplete = d.DnsComplete, Records = d.Records, IsComplete = d.IsComplete, Warnings = d.Warnings, Answers = d.Answers,
                }, stop);
                foreach (var n in answer.Missing.Where(n => n >= 0 && n < parts.Count).ToList())
                {
                    if (answer.Status != ProxySnapshotAnswer.Send) break;
                    answer = await topfeed.SendPartAsync(d.Id, n, parts[n], stop);
                }
                if (answer.Status == ProxySnapshotAnswer.Send) continue;
                var refused = answer.Status != ProxySnapshotAnswer.Done;
                w.Waiting = null;
                w.Update(s => s with { Waiting = false, DeliveredAt = refused ? s.DeliveredAt : DateTimeOffset.UtcNow, DeliveryProblem = refused ? answer.Message ?? "TopFeed did not take the records." : null });
                if (refused) log.LogWarning("{Integration}: TopFeed did not take the records: {Reason}", w.Integration.Name, answer.Message);
                return;
            }
            w.Update(s => s with { DeliveryProblem = "TopFeed still misses parts of the records. The proxy tries again." });
        }
        catch (TopFeedException ex)
        {
            log.LogWarning("{Integration}: the records could not be sent: {Reason}", w.Integration.Name, ex.Message);
            w.Update(s => s with { DeliveryProblem = ex.Message });
        }
    }
}
