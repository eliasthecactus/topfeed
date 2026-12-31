using System.Text.Json;
using System.Text.Json.Serialization;
using TopFeed.Host.Agent;
using TopFeed.Host.Security;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Host.Api;

public static class Endpoints
{
    public const string EnrollRateLimit = "enroll";

    /// <summary>Agent payloads use snake_case (spec 8.2).</summary>
    private static readonly JsonSerializerOptions IngestJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 16,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        // Windows PowerShell 5.1 sometimes writes a text as {"value": ..., "PSPath": ...} (see AgentTextConverter).
        Converters = { new AgentTextConverter() },
    };

    /// <summary>
    /// Check-in answers: snake_case without escaping "+" and "/" as \u002B. The bash agent reads the base64 signing key
    /// with a simple pattern, and the answer is JSON for agents only, never embedded in a page.
    /// </summary>
    public static readonly JsonSerializerOptions AgentAnswerJson = new(IngestJson) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void MapTopFeedApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1");

        // Agent enrolment (spec 8.1): anonymous. With a valid enrollment key (X-Enrollment-Key) the agent is approved at
        // once, otherwise it waits for an admin. The agent generated the secret itself; only its hash is stored.
        api.MapPost("/agent/enroll", async (HttpRequest req, ApiKeyService keys, AgentEnrollmentService enrollments, CancellationToken ct) =>
            {
                EnrollRequest? body;
                try { body = await ReadJsonAsync<EnrollRequest>(req.Body, MaxSmallBodyBytes, ct); }
                catch (Exception ex) when (BodyProblem(ex) is { } problem) { return problem; }
                if (body is null) return Results.Problem("body is required", statusCode: 400);
                var presented = req.Headers["X-Enrollment-Key"].FirstOrDefault() ?? req.Headers["X-API-Key"].FirstOrDefault();
                string? via = null;
                if (!string.IsNullOrEmpty(presented))
                {
                    var name = await keys.FindAsync(presented, "ingest", ct);
                    if (name is null) return Results.Json(new { status = "invalid_enrollment_key", message = "The enrollment key is not valid." }, statusCode: 401);
                    via = $"enrollment key {name}";
                }
                var r = await enrollments.EnrollAsync(body, via, req.HttpContext.Connection.RemoteIpAddress?.ToString(), AgentRelay.ProxyOf(req.HttpContext)?.Id, ct);
                return r.Status switch
                {
                    "invalid" => Results.Json(new { status = r.Status, message = r.Message }, statusCode: 400),
                    "throttled" => Results.Json(new { status = r.Status, message = r.Message }, statusCode: 429),
                    "rejected" => Results.Json(new { status = r.Status, message = r.Message }, statusCode: 403),
                    _ => Results.Ok(new { status = r.Status, message = r.Message }),
                };
            })
            .RequireRateLimiting(EnrollRateLimit)
            .DisableAntiforgery()
            .AllowAnonymous()
            .InArea(AccessArea.Agents);

        // Check-in (agent 1.3+): the agent asks every few minutes whether a full report or an update is due. Small and
        // cheap on both sides; the server keeps the rhythm (Agent deployment page and device page).
        // The answer is signed with the TopFeed key the agent trusts (agent 1.4+) and repeats its nonce and ID, so the
        // agent can tell it came from TopFeed and is not an old answer played again.
        api.MapPost("/agent/checkin", async (HttpRequest req, AgentEnrollmentService enrollments, AgentSigning signing, AgentRateLimiter limits, CancellationToken ct) =>
            {
                var auth = await enrollments.AuthenticateAsync(req.Headers["X-Agent-Id"].FirstOrDefault(), req.Headers["X-Agent-Secret"].FirstOrDefault(), AgentRelay.ProxyOf(req.HttpContext)?.Id, ct);
                switch (auth.Status)
                {
                    case AgentAuthStatus.Unknown:
                        return Results.Json(new { status = "enrollment_required", message = "Unknown agent credential. Send the inventory to register again." }, statusCode: 401);
                    case AgentAuthStatus.Revoked:
                        return Results.Json(new { status = "revoked", message = "The credential was revoked. Send the inventory to register again." }, statusCode: 401);
                    case AgentAuthStatus.Rejected:
                        return Results.Json(new { status = "rejected", message = "This device was rejected by an administrator." }, statusCode: 403);
                }
                if (!limits.TryAcquire(AgentLimit.CheckIn, auth.Enrollment!.Id.ToString())) return TooManyRequests();
                // The body is optional (agents before 1.4 send none), but whether there is one cannot be told from the
                // headers: HTTP/2 needs neither Content-Length nor Transfer-Encoding. So read, and take "no bytes" as no body.
                CheckInRequest? body;
                if (req.ContentLength > MaxSmallBodyBytes) return Results.Problem("body too large", statusCode: 413);
                try { body = await ReadOptionalJsonAsync<CheckInRequest>(req.Body, MaxSmallBodyBytes, ct); }
                catch (Exception ex) when (BodyProblem(ex) is { } problem) { return problem; }
                body ??= new CheckInRequest(null, null);
                var a = await enrollments.CheckInAsync(auth.Enrollment.Id, body, AgentScripts.Version, ct);
                var current = await signing.CurrentAsync(ct);
                var json = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    status = auth.Status == AgentAuthStatus.Pending ? "pending_approval" : "ok",
                    report = a.Report, reason = a.Reason, check_minutes = a.CheckMinutes, update = a.Update, latest_version = a.LatestVersion,
                    servers = a.Servers,
                    agent_id = auth.Enrollment.AgentId, nonce = body.SafeNonce,
                    // An agent with an older key (or none) learns the current one; the signature with the key it trusts vouches for it.
                    signing_key = body.SafeKeyId == current.Id ? null : current.PublicKey,
                    extensions = a.Extensions,
                    // Whether TopFeed takes accounts and access (agent 1.8 and later collect them only then, and only when the device allows it).
                    access = a.Access,
                }, AgentAnswerJson);
                var (keyId, signature) = await signing.SignAsync(AgentSigning.CheckInContext, json, body.SafeKeyId, ct);
                req.HttpContext.Response.Headers[AgentSigning.KeyIdHeader] = keyId;
                req.HttpContext.Response.Headers[AgentSigning.SignatureHeader] = signature;
                return Results.Bytes(json, "application/json; charset=utf-8");
            })
            .DisableAntiforgery()
            .AllowAnonymous()
            .InArea(AccessArea.Agents);

        // Extension download (agent 1.5+): the script of one extension the check-in answer listed. The agent checks it
        // against the SHA-256 in the signed answer, so the download itself needs no signature.
        api.MapGet("/agent/extensions/{name}", async (string name, HttpRequest req, AgentEnrollmentService enrollments, AgentRateLimiter limits, CancellationToken ct) =>
            {
                var auth = await enrollments.AuthenticateAsync(req.Headers["X-Agent-Id"].FirstOrDefault(), req.Headers["X-Agent-Secret"].FirstOrDefault(), AgentRelay.ProxyOf(req.HttpContext)?.Id, ct);
                if (auth.Status is AgentAuthStatus.Unknown or AgentAuthStatus.Revoked) return Results.Json(new { status = "enrollment_required" }, statusCode: 401);
                if (auth.Status != AgentAuthStatus.Approved) return Results.Json(new { status = "not_approved" }, statusCode: 403);
                if (!limits.TryAcquire(AgentLimit.Extension, auth.Enrollment!.Id.ToString())) return TooManyRequests();
                var ext = await enrollments.ExtensionForAsync(auth.Enrollment.Id, name, ct);
                return ext is null ? Results.NotFound() : Results.Bytes(AgentExtensions.Bytes(ext), "text/plain; charset=utf-8");
            })
            .AllowAnonymous()
            .InArea(AccessArea.Agents);

        // Push agent ingest (spec 8.2): authenticated with the agent's own credential (X-Agent-Id + X-Agent-Secret).
        // Approved: queued, processed in the sync cycle. Pending: kept on the request so the admin sees where it would go.
        api.MapPost("/ingest/device", async (HttpRequest req, AgentEnrollmentService enrollments, IDbContextFactory<TopFeedDbContext> dbf, AgentRateLimiter limits,
                SettingsStore settings, ILoggerFactory loggers, CancellationToken ct) =>
            {
                var auth = await enrollments.AuthenticateAsync(req.Headers["X-Agent-Id"].FirstOrDefault(), req.Headers["X-Agent-Secret"].FirstOrDefault(), AgentRelay.ProxyOf(req.HttpContext)?.Id, ct);
                switch (auth.Status)
                {
                    case AgentAuthStatus.Unknown:
                        return Results.Json(new { status = "enrollment_required", message = "Unknown agent credential. Enrol first: POST /api/v1/agent/enroll." }, statusCode: 401);
                    case AgentAuthStatus.Revoked:
                        return Results.Json(new { status = "revoked", message = "The credential was revoked. Enrol again." }, statusCode: 401);
                    case AgentAuthStatus.Rejected:
                        return Results.Json(new { status = "rejected", message = "This device was rejected by an administrator." }, statusCode: 403);
                }
                if (!limits.TryAcquire(AgentLimit.Ingest, auth.Enrollment!.Id.ToString())) return TooManyRequests();
                // A refused inventory is easy to miss: the agent logs it on the device only. Keep the reason where the admin looks.
                async Task<IResult> Refuse(IResult result, string reason)
                {
                    loggers.CreateLogger("TopFeed.Ingest").LogWarning("Inventory of agent {AgentId} ({Hostname}) refused: {Reason}",
                        auth.Enrollment.AgentId, auth.Enrollment.Hostname, reason);
                    await enrollments.RefusedAsync(auth.Enrollment.Id, reason, ct);
                    return result;
                }
                PushPayload? payload;
                try { payload = await ReadJsonAsync<PushPayload>(req.Body, MaxIngestBodyBytes, ct); }
                catch (Exception ex) when (BodyProblem(ex) is { } problem) { return await Refuse(problem, ex.Message); }
                if (payload is null || payload.AgentId == Guid.Empty) return await Refuse(Results.Problem("agent_id is required", statusCode: 400), "agent_id is required");
                if (payload.AgentId.ToString() != auth.Enrollment.AgentId) return await Refuse(Results.Problem("agent_id does not match the credential", statusCode: 400), "agent_id does not match the credential");
                // An explicit null is read as "no value" over the default (an empty list): take it as that. Null entries
                // in lists that are processed later without a check are refused here.
                if (payload.NetworkAdapters is null) payload = payload with { NetworkAdapters = [] };
                if (payload.Hardware?.Disks?.Any(d => d is null) == true) return await Refuse(Results.Problem("hardware.disks must not contain null", statusCode: 400), "hardware.disks must not contain null");
                if (payload.NetworkAdapters.Count > 32 || payload.Software?.Count > 5000 || payload.Hardware?.Disks?.Count > 16 || payload.CustomValues?.Count > PushIngest.MaxCustomValues)
                    return await Refuse(Results.Problem("too many adapters, disks, custom values or software entries", statusCode: 400), "too many adapters, disks, custom values or software entries");
                (payload, var oddAdapters) = PushIngest.WithoutOddAdapters(payload);
                foreach (var a in oddAdapters)
                    loggers.CreateLogger("TopFeed.Ingest").LogInformation("Inventory of agent {AgentId} ({Hostname}): network adapter {Adapter} left out, its address has {Length} characters and is no MAC address",
                        auth.Enrollment.AgentId, auth.Enrollment.Hostname, AdapterName(a), a.Mac?.Length ?? 0);
                if (PushIngest.Validate(payload) is { Count: > 0 } errors)
                    return await Refuse(Results.ValidationProblem(errors), string.Join("; ", errors.Select(kv => $"{kv.Key} {string.Join(", ", kv.Value)}")));
                var now = DateTimeOffset.UtcNow;
                if (PushIngest.ValidateTiming(payload, now) is { } timingError) return await Refuse(Results.Problem(timingError, statusCode: 400), timingError);
                // Accounts and access are kept only while TopFeed takes them (Agent deployment page); otherwise not even queued.
                if (payload.Access is not null && !(await settings.AgentAsync(ct)).CollectAccess) payload = payload with { Access = null };

                // An approval covers one machine: a different serial number or UUID sends the agent back to approval.
                if (auth.Status == AgentAuthStatus.Approved)
                {
                    switch (await enrollments.VerifyIdentityAsync(auth.Enrollment.Id, payload, ct))
                    {
                        case AgentIdentityCheck.Changed:
                            return Results.Json(new { status = "pending_approval", message = "The device reports a different serial number or UUID than the one approved. It waits for a new approval by an administrator." }, statusCode: 202);
                        case AgentIdentityCheck.Incomplete:
                            return await Refuse(Results.Json(new { status = "identity_missing", message = "The inventory has no serial number or UUID, so it cannot be checked against the approved device and was not processed. Run the agent as root (Linux, macOS) or as administrator (Windows)." }, statusCode: 422),
                                "The inventory has no serial number or UUID (the agent does not run as administrator or root).");
                    }
                }

                if (auth.Status == AgentAuthStatus.Pending)
                {
                    await enrollments.HoldPayloadAsync(auth.Enrollment.Id, payload, ct);
                    await enrollments.ReportedAsync(auth.Enrollment.Id, payload.AgentVersion, ct, payload.Hostname, AgentNotes.Clean(payload.AgentNotes));
                    return Results.Json(new { status = "pending_approval", message = "Received. The device waits for approval by an administrator." }, statusCode: 202);
                }

                await using var db = await dbf.CreateDbContextAsync(ct);
                var agent = payload.AgentId.ToString();
                if (await db.IngestQueue.AnyAsync(q => q.AgentId == agent && q.CollectedAt == payload.CollectedAt, ct))
                    return Results.Accepted(value: new { status = "duplicate" });
                var entry = new IngestQueueEntity
                {
                    Id = Guid.CreateVersion7(), AgentId = agent, CollectedAt = payload.CollectedAt, ReceivedAt = now, PayloadJson = Json.Write(payload),
                };
                db.IngestQueue.Add(entry);
                // Two copies of the same inventory at the same moment: the unique index decides, the loser is a duplicate.
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
                {
                    return Results.Accepted(value: new { status = "duplicate" });
                }
                await enrollments.ReportedAsync(auth.Enrollment.Id, payload.AgentVersion, ct, payload.Hostname, AgentNotes.Clean(payload.AgentNotes));
                return Results.Accepted(value: new { status = "accepted", ingest_id = entry.Id });
            })
            .DisableAntiforgery()
            .AllowAnonymous()
            .InArea(AccessArea.Agents);

        // Health (spec 8.3)
        app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" })).AllowAnonymous().InArea(AccessArea.Monitoring);
        app.MapGet("/health/ready", async (IDbContextFactory<TopFeedDbContext> dbf, CancellationToken ct) =>
        {
            try
            {
                await using var db = await dbf.CreateDbContextAsync(ct);
                var pending = await db.Database.GetPendingMigrationsAsync(ct);
                return pending.Any() ? Results.Json(new { status = "Unhealthy", reason = "pending migrations" }, statusCode: 503) : Results.Ok(new { status = "Healthy" });
            }
            catch (Exception)
            {
                return Results.Json(new { status = "Unhealthy", reason = "database unreachable" }, statusCode: 503);
            }
        }).AllowAnonymous().InArea(AccessArea.Monitoring);

        api.MapGet("/health", async (HttpRequest req, ApiKeyService keys, IDbContextFactory<TopFeedDbContext> dbf, SyncOrchestrator orch, IConfiguration config, CancellationToken ct) =>
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            var integrations = await db.Integrations.AsNoTracking().Where(i => i.Enabled).ToListAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var scheduler = config.GetValue("Scheduler:IntervalMinutes", 15);
            var states = integrations.Select(i => IntegrationHealth.Of(i, scheduler, now)).ToList();
            var status = states.Contains("Unhealthy") ? "Unhealthy" : states.Contains("Degraded") ? "Degraded" : "Healthy";
            if (!await keys.ValidateAsync(req.Headers["X-API-Key"], "monitoring", ct)) return Results.Ok(new { status });

            var lastRun = await db.SyncRuns.AsNoTracking().OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct);
            return Results.Ok(new
            {
                status,
                running = orch.IsRunning,
                lastRun = lastRun is null ? null : new { lastRun.StartedAt, lastRun.FinishedAt, lastRun.Status, lastRun.DryRun },
                integrations = integrations.Select(i => new { i.Id, i.Name, i.Type, i.LastSuccessAt, i.LastRecordCount, i.ConsecutiveFailures, i.LastError, i.DryRun }),
                ingestBacklog = await db.IngestQueue.CountAsync(q => q.Status == "pending", ct),
                dirtyDevices = await db.Devices.CountAsync(d => d.Dirty, ct),
                openMatchCandidates = await db.MatchCandidates.CountAsync(m => m.Status == "open", ct),
                openAlerts = await db.Alerts.CountAsync(a => a.Status == "open", ct),
            });
        }).AllowAnonymous().InArea(AccessArea.Monitoring);

        // Admin API
        var admin = api.MapGroup("/admin").RequireAuthorization(Policies.Admin);
        admin.MapPost("/run", async (HttpContext ctx, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, SyncOrchestrator orch, string? integration, CancellationToken ct) =>
        {
            if (!ctx.Request.Headers.ContainsKey("X-Requested-With") && !await antiforgery.IsRequestValidAsync(ctx))
                return Results.Problem("Missing CSRF token or X-Requested-With header.", statusCode: 400);
            return Results.Ok(await orch.RunAsync("manual (API)", integration, ct));
        });
    }

    private const long MaxSmallBodyBytes = 16 * 1024;
    private const long MaxIngestBodyBytes = 10 * 1024 * 1024;

    internal static async Task<T?> ReadJsonAsync<T>(Stream body, long maxBytes, CancellationToken ct, JsonSerializerOptions? options = null)
    {
        await using var limited = new LimitedReadStream(body, maxBytes);
        return await JsonSerializer.DeserializeAsync<T>(limited, options ?? IngestJson, ct);
    }

    /// <summary>Like <see cref="ReadJsonAsync"/> for a small body that may be missing: no bytes (or only white space) is null.</summary>
    private static async Task<T?> ReadOptionalJsonAsync<T>(Stream body, long maxBytes, CancellationToken ct)
    {
        await using var limited = new LimitedReadStream(body, maxBytes);
        using var buffer = new MemoryStream();
        await limited.CopyToAsync(buffer, ct);
        var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) bytes = bytes[3..];
        foreach (var b in bytes)
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')) return JsonSerializer.Deserialize<T>(bytes, IngestJson);
        return default;
    }

    /// <summary>The name of an adapter for the log, on one line: this one was not checked, its text comes from the device.</summary>
    private static string AdapterName(PushAdapter a)
    {
        var name = new string((a.Description ?? "").Where(c => !char.IsControl(c)).Take(100).ToArray()).Trim();
        return name.Length == 0 ? "without a name" : name;
    }

    /// <summary>429 without a body, as the rate limiter middleware answers.</summary>
    private static IResult TooManyRequests() => Results.StatusCode(StatusCodes.Status429TooManyRequests);

    /// <summary>
    /// The answer for a request body that cannot be read, or null when the exception is something else: too large
    /// (413, also from Kestrel's and the decompression's own limit), not JSON, damaged gzip, or a body that ended early (400).
    /// </summary>
    public static IResult? BodyProblem(Exception ex) => ex switch
    {
        PayloadTooLargeException => Results.Problem("body too large", statusCode: 413),
        BadHttpRequestException bad => Results.Problem(bad.StatusCode == 413 ? "body too large" : "the request body could not be read", statusCode: bad.StatusCode is >= 400 and < 500 ? bad.StatusCode : 400),
        JsonException json => Results.Problem(json.Path is { Length: > 0 } path && !json.Message.Contains(path, StringComparison.Ordinal)
            ? $"invalid JSON at {path}: {json.Message}" : $"invalid JSON: {json.Message}", statusCode: 400),
        InvalidDataException => Results.Problem("the compressed body is damaged", statusCode: 400),
        _ => null,
    };

    public sealed class PayloadTooLargeException : Exception;

    /// <summary>Caps decompressed bytes read from a request stream (protects against gzip bombs and chunked bypasses).</summary>
    private sealed class LimitedReadStream(Stream inner, long maxBytes) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            if ((_read += n) > maxBytes) throw new PayloadTooLargeException();
            return n;
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await inner.ReadAsync(buffer, ct);
            if ((_read += n) > maxBytes) throw new PayloadTooLargeException();
            return n;
        }
    }
}
