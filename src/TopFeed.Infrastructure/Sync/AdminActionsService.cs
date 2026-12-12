using TopFeed.Infrastructure.Notifications;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Small audited admin actions used by the admin UI: alert status, software exclusion, SMTP secret and test mail.</summary>
public sealed class AdminActionsService(
    IDbContextFactory<TopFeedDbContext> dbFactory,
    SettingsStore settings,
    SecretProtector protector,
    IEmailSender email)
{
    /// <summary>Sets an alert's status: acknowledged, resolved, open (reopen) or suppressed (with <paramref name="suppressDays"/>).</summary>
    public async Task<bool> SetAlertStatusAsync(Guid alertId, string status, int? suppressDays, string user, CancellationToken ct = default)
    {
        if (status is not ("open" or "acknowledged" or "resolved" or "suppressed")) throw new ArgumentException("Invalid status.", nameof(status));
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var a = await db.Alerts.FirstOrDefaultAsync(x => x.Id == alertId, ct);
        if (a is null) return false;
        var now = DateTimeOffset.UtcNow;
        var before = a.Status + (a.SuppressedUntil is { } u ? $" until {u:yyyy-MM-dd}" : "");
        a.Status = status;
        a.ResolvedAt = status == "resolved" ? now : null;
        a.SuppressedUntil = status == "suppressed" ? now.AddDays(Math.Clamp(suppressDays ?? 30, 1, 3650)) : null;
        db.ConfigAudit.Add(new ConfigAuditEntity
        {
            At = now, User = user, Area = "alert", Key = $"{a.Type}:{a.DedupKey}", OldValue = before,
            NewValue = status + (a.SuppressedUntil is { } s ? $" until {s:yyyy-MM-dd}" : ""),
        });
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Every device is merged again in the next sync run, e.g. after the source order or the hostname suffixes changed.</summary>
    public async Task<int> RemergeAllAsync(string reason, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await DeviceDirty.MarkAsync(db, db.Devices, _ => true, reason, ct);
    }

    /// <summary>Excludes or includes a software product (excluded products are not published to TOPdesk).</summary>
    public async Task<bool> SetSoftwareExcludedAsync(Guid productId, bool excluded, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var p = await db.SoftwareProducts.FirstOrDefaultAsync(x => x.Id == productId, ct);
        if (p is null) return false;
        if (p.Excluded == excluded) return true;
        db.ConfigAudit.Add(new ConfigAuditEntity
        {
            At = DateTimeOffset.UtcNow, User = user, Area = "software", Key = p.ProductKey, OldValue = $"excluded={p.Excluded}", NewValue = $"excluded={excluded}",
        });
        p.Excluded = excluded;
        // Devices with this product get their software list recalculated. When un-excluding, existing rows may already
        // have been aged out, so re-evaluate all devices that have linked records.
        if (excluded)
        {
            var versionIds = await db.SoftwareVersions.Where(v => v.ProductId == p.Id).Select(v => v.Id).ToListAsync(ct);
            await db.Devices.Where(d => db.DeviceSoftware.Any(s => s.DeviceId == d.Id && versionIds.Contains(s.VersionId)))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, "software exclusion changed"), ct);
        }
        else
        {
            await db.Devices.Where(d => db.SourceRecords.Any(r => r.DeviceId == d.Id && !r.IsDeleted))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, true).SetProperty(d => d.DirtyReason, "software exclusion removed"), ct);
        }
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Saves notification settings. <paramref name="newSmtpPassword"/> replaces the stored password only when not empty (write-only).</summary>
    public async Task SaveNotificationsAsync(NotificationConfig config, string? newSmtpPassword, bool clearSmtpPassword, string user, CancellationToken ct = default)
    {
        var stored = await settings.NotificationsAsync(ct);
        var pw = clearSmtpPassword ? null
            : !string.IsNullOrEmpty(newSmtpPassword) ? protector.Protect(newSmtpPassword)
            : stored.SmtpPasswordProtected;
        await settings.SetAsync(SettingKeys.Notifications, config with { SmtpPasswordProtected = pw }, user, ct);
    }

    /// <summary>Sends a test mail with the stored SMTP settings. Not a sync action, so it is sent regardless of dry run.</summary>
    public async Task<(bool Ok, string Message)> SendTestMailAsync(string recipient, string user, CancellationToken ct = default)
    {
        var n = await settings.NotificationsAsync(ct);
        var smtp = new SmtpSettings
        {
            Host = n.SmtpHost, Port = n.SmtpPort, StartTls = n.SmtpStartTls, Username = n.SmtpUsername,
            Password = protector.Unprotect(n.SmtpPasswordProtected), From = n.SmtpFrom,
        };
        try
        {
            await email.SendAsync(new NotificationMessage(Core.Alerts.AlertType.Anomaly, "TopFeed test mail",
                "<p>This is a test mail from TopFeed.</p>", "This is a test mail from TopFeed.", [recipient]), smtp, ct);
            await AuditAsync("notifications", "smtp_test", null, $"test mail sent to {recipient}", user, ct);
            return (true, "Test mail sent.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, "Sending failed: " + ex.Message);
        }
    }

    public async Task AuditAsync(string area, string key, string? oldValue, string? newValue, string user, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.ConfigAudit.Add(new ConfigAuditEntity { At = DateTimeOffset.UtcNow, User = user, Area = area, Key = key, OldValue = oldValue, NewValue = newValue });
        await db.SaveChangesAsync(ct);
    }
}
