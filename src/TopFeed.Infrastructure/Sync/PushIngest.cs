using TopFeed.Core.Normalization;
using TopFeed.Core.Transformation;
using System.ComponentModel.DataAnnotations;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace TopFeed.Infrastructure.Sync;

/// <summary>Push agent payload (spec 8.2), schema version 1.0.</summary>
public sealed record PushPayload
{
    [Required, MaxLength(10)] public string SchemaVersion { get; init; } = "1.0";
    [Required] public Guid AgentId { get; init; }
    [MaxLength(40)] public string? AgentVersion { get; init; }
    public DateTimeOffset CollectedAt { get; init; }
    [Required, MaxLength(255)] public string Hostname { get; init; } = "";
    [MaxLength(100)] public string? SerialNumber { get; init; }
    [MaxLength(64)] public string? SmbiosUuid { get; init; }
    [MaxLength(100)] public string? Manufacturer { get; init; }
    [MaxLength(200)] public string? Model { get; init; }
    [MaxLength(40)] public string? ChassisType { get; init; }
    public bool? IsVirtual { get; init; }
    [MaxLength(40)] public string? Vdi { get; init; }
    public PushOs? Os { get; init; }
    public PushHardware? Hardware { get; init; }
    public PushSecurity? Security { get; init; }
    public PushIdentity? Identity { get; init; }
    [MaxLength(32)] public List<PushAdapter> NetworkAdapters { get; init; } = [];
    public bool SoftwareInventoryComplete { get; init; }
    public bool AllUserProfilesEnumerated { get; init; } = true;
    [MaxLength(5000)] public List<PushSoftware>? Software { get; init; }
    /// <summary>Values of the admin's own scripts on the device (custom.d), stored as custom fields ("custom_" + key).</summary>
    public Dictionary<string, System.Text.Json.JsonElement>? CustomValues { get; init; }
    /// <summary>
    /// Warnings and errors the agent logged since its last accepted report (agent 1.8 and later). Not checked like the
    /// rest: a note the agent wrote oddly is cut or left out, it never costs the inventory (<see cref="AgentNotes.Clean"/>).
    /// </summary>
    [System.Text.Json.Serialization.JsonConverter(typeof(AgentNotesConverter))]
    public List<PushNote?>? AgentNotes { get; init; }
    /// <summary>
    /// Accounts and access (agent 1.8 and later, when the device and TopFeed allow it). Read leniently by
    /// <see cref="AccessPayload.Read"/>: what one device writes oddly is left out, it never costs the inventory.
    /// </summary>
    public System.Text.Json.JsonElement? Access { get; init; }
}

public sealed record PushNote(string? Level, string? Message, DateTimeOffset? FirstAt, DateTimeOffset? LastAt, int? Count);

public sealed record PushOs([property: MaxLength(40)] string? Family, [property: MaxLength(200)] string? Name, [property: MaxLength(60)] string? Version, [property: MaxLength(60)] string? Build);
/// <param name="Name">"Disk 0", "nvme0n1": agent 1.7 and later, as are the volumes.</param>
public sealed record PushDisk([property: MaxLength(200)] string? Model, long? SizeGb, [property: MaxLength(20)] string? Type,
    [property: MaxLength(60)] string? Name = null, [property: MaxLength(32)] List<PushVolume>? Volumes = null);
public sealed record PushVolume([property: MaxLength(260)] string? Name, long? SizeMb, long? UsedMb, bool? Encrypted);
public sealed record PushHardware([property: MaxLength(200)] string? Cpu, long? RamMb, [property: MaxLength(16)] List<PushDisk>? Disks);
public sealed record PushSecurity(object? Bitlocker, [property: MaxLength(20)] string? SecureBoot, object? Tpm, object? BiosPassword);
public sealed record PushIdentity(
    [property: MaxLength(64)] string? EntraDeviceId, [property: MaxLength(64)] string? AdObjectGuid, [property: MaxLength(64)] string? IntuneDeviceId,
    [property: MaxLength(64)] string? FalconAid, [property: MaxLength(64)] string? SplashtopId, [property: MaxLength(255)] string? Domain, [property: MaxLength(255)] string? LastUserUpn);
public sealed record PushAdapter([property: MaxLength(PushIngest.MaxMacLength)] string Mac, [property: MaxLength(20)] string? Type, [property: MaxLength(20)] string? Bus, bool? Physical,
    [property: MaxLength(200)] string? Description, [property: MaxLength(16)] List<string>? Ips,
    [property: MaxLength(8)] List<string>? Gateways = null, [property: MaxLength(8)] List<string>? DnsServers = null, bool? Dhcp = null);
/// <param name="InstalledOn">The day it was installed or last updated, "2026-11-03": agent 1.10 and later.</param>
public sealed record PushSoftware([property: MaxLength(300)] string Name, [property: MaxLength(100)] string? Version, [property: MaxLength(200)] string? Publisher,
    [property: MaxLength(10)] string? Scope, [property: MaxLength(64)] string? UpgradeCode, [property: MaxLength(200)] string? PackageFamilyName, [property: MaxLength(10)] string? Architecture,
    [property: MaxLength(40)] string? InstalledOn = null);

/// <summary>
/// Reads text in an agent payload also when Windows PowerShell 5.1 wrote it as an object: a value taken out of the
/// registry with <c>Select-Object -ExpandProperty</c> keeps the key's PSPath, PSChildName ... and <c>ConvertTo-Json</c> writes
/// <c>{"value": "...", "PSPath": ...}</c> (agent 1.5.5 and older, intune_device_id). Numbers and true/false are read as
/// their text. Any other object or a list where a text is expected is read as no value: one field PowerShell wrote
/// oddly must not cost the whole inventory. NUL characters, which firmware and version texts can carry, are left out:
/// PostgreSQL takes none in a text, neither to store nor to look something up. Writes plain strings.
/// </summary>
public sealed class AgentTextConverter : System.Text.Json.Serialization.JsonConverter<string>
{
    public override bool HandleNull => false;

    public override string? Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case System.Text.Json.JsonTokenType.String: return WithoutNul(reader.GetString());
            case System.Text.Json.JsonTokenType.Number:
            case System.Text.Json.JsonTokenType.True:
            case System.Text.Json.JsonTokenType.False:
                using (var doc = System.Text.Json.JsonDocument.ParseValue(ref reader)) return doc.RootElement.GetRawText();
            case System.Text.Json.JsonTokenType.StartObject:
                using (var doc = System.Text.Json.JsonDocument.ParseValue(ref reader))
                {
                    foreach (var p in doc.RootElement.EnumerateObject())
                        if (string.Equals(p.Name, "value", StringComparison.OrdinalIgnoreCase))
                            return p.Value.ValueKind switch
                            {
                                System.Text.Json.JsonValueKind.String => WithoutNul(p.Value.GetString()),
                                System.Text.Json.JsonValueKind.Null => null,
                                System.Text.Json.JsonValueKind.Number or System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => p.Value.GetRawText(),
                                _ => null,
                            };
                    return null;
                }
            case System.Text.Json.JsonTokenType.StartArray:
                reader.Skip();
                return null;
            default: throw new System.Text.Json.JsonException($"expected text, got {reader.TokenType}");
        }
    }

    private static string? WithoutNul(string? text) => text?.Replace("\0", "", StringComparison.Ordinal);

    public override void Write(System.Text.Json.Utf8JsonWriter writer, string value, System.Text.Json.JsonSerializerOptions options) => writer.WriteStringValue(value);
}

/// <summary>
/// Reads the agent notes so that no note can cost the inventory: an entry that is not a note is left out. Agent 1.8.0 on
/// Windows sent each note as PowerShell's text of it ("@{level=warn; message=...; first_at=...; last_at=...; count=3}");
/// those are read back as notes.
/// </summary>
public sealed partial class AgentNotesConverter : System.Text.Json.Serialization.JsonConverter<List<PushNote?>>
{
    public override List<PushNote?>? Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        using var doc = System.Text.Json.JsonDocument.ParseValue(ref reader);
        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Null ? null : [];
        var notes = new List<PushNote?>();
        foreach (var e in doc.RootElement.EnumerateArray())
            notes.Add(e.ValueKind switch
            {
                System.Text.Json.JsonValueKind.Object => TryObject(e, options),
                System.Text.Json.JsonValueKind.String => FromPowerShellText(e.GetString()),
                _ => null,
            });
        return notes;
    }

    private static PushNote? TryObject(System.Text.Json.JsonElement e, System.Text.Json.JsonSerializerOptions options)
    {
        try { return System.Text.Json.JsonSerializer.Deserialize<PushNote>(e, options); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or FormatException or InvalidOperationException) { return null; }
    }

    internal static PushNote? FromPowerShellText(string? text)
    {
        if (text is null) return null;
        var m = PowerShellNote().Match(text);
        if (!m.Success) return null;
        static DateTimeOffset? At(string s) => DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        return new PushNote(m.Groups["level"].Value, m.Groups["message"].Value, At(m.Groups["first"].Value), At(m.Groups["last"].Value),
            int.TryParse(m.Groups["count"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^@\{level=(?<level>[^;]*); message=(?<message>.*); first_at=(?<first>[^;]*); last_at=(?<last>[^;]*); count=(?<count>\d*)\}$",
        System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex PowerShellNote();

    public override void Write(System.Text.Json.Utf8JsonWriter writer, List<PushNote?> value, System.Text.Json.JsonSerializerOptions options) =>
        System.Text.Json.JsonSerializer.Serialize(writer, value, options);
}

public static class PushIngest
{
    public const string IntegrationId = IntegrationRules.PushAgentId;
    private const int QueueBatchSize = 500;
    private const int MaxSecurityJsonLength = 4000;
    public const int MaxCustomValues = 50;
    /// <summary>More than twice a MAC address (17 characters).</summary>
    public const int MaxMacLength = 40;

    /// <summary>
    /// The payload without the network adapters whose address is missing or too long to be a MAC address. The agent lists
    /// hidden adapters as well, and a tunnel (Teredo on Windows, ip6tnl on Linux) or InfiniBand can have a longer one.
    /// TopFeed has no use for such an adapter, and it must not cost the whole inventory.
    /// </summary>
    public static (PushPayload Payload, IReadOnlyList<PushAdapter> LeftOut) WithoutOddAdapters(PushPayload p)
    {
        static bool Odd(PushAdapter? a) => a is not null && (string.IsNullOrWhiteSpace(a.Mac) || a.Mac.Length > MaxMacLength);
        var leftOut = p.NetworkAdapters?.Where(Odd).ToList() ?? [];
        return leftOut.Count == 0 ? (p, leftOut) : (p with { NetworkAdapters = p.NetworkAdapters!.Where(a => !Odd(a)).ToList() }, leftOut);
    }


    /// <summary>
    /// Validates the payload and every nested object and list item (DataAnnotations' Validator only checks top-level
    /// properties). Returns the errors keyed by a JSON-like path, empty when the payload is valid.
    /// </summary>
    public static Dictionary<string, string[]> Validate(PushPayload p)
    {
        var errors = new Dictionary<string, List<string>>();
        void Add(string path, string message) { if (!errors.TryGetValue(path, out var l)) errors[path] = l = []; l.Add(message); }
        void Check(object? o, string prefix)
        {
            if (o is null) return;
            var results = new List<ValidationResult>();
            Validator.TryValidateObject(o, new ValidationContext(o), results, validateAllProperties: true);
            foreach (var r in results)
                Add(prefix + (r.MemberNames.FirstOrDefault() ?? "payload"), r.ErrorMessage ?? "invalid");
        }

        Check(p, "");
        Check(p.Os, "Os.");
        Check(p.Hardware, "Hardware.");
        for (var i = 0; i < (p.Hardware?.Disks?.Count ?? 0); i++)
        {
            Check(p.Hardware!.Disks![i], $"Hardware.Disks[{i}].");
            for (var j = 0; j < (p.Hardware.Disks[i]?.Volumes?.Count ?? 0); j++) Check(p.Hardware.Disks[i].Volumes![j], $"Hardware.Disks[{i}].Volumes[{j}].");
        }
        Check(p.Security, "Security.");
        foreach (var (name, value) in new[] { ("Bitlocker", p.Security?.Bitlocker), ("Tpm", p.Security?.Tpm), ("BiosPassword", p.Security?.BiosPassword) })
            if (value is not null && Json.Write(value).Length > MaxSecurityJsonLength) Add($"Security.{name}", $"must not exceed {MaxSecurityJsonLength} characters");
        Check(p.Identity, "Identity.");
        for (var i = 0; i < (p.NetworkAdapters?.Count ?? 0); i++)
        {
            var a = p.NetworkAdapters![i];
            if (a is null) { Add($"NetworkAdapters[{i}]", "must not be null"); continue; }
            Check(a, $"NetworkAdapters[{i}].");
            if (string.IsNullOrWhiteSpace(a.Mac)) Add($"NetworkAdapters[{i}].Mac", "is required");
            foreach (var (name, list) in new[] { ("Ips", a.Ips), ("Gateways", a.Gateways), ("DnsServers", a.DnsServers) })
                for (var j = 0; j < (list?.Count ?? 0); j++)
                    if (list![j] is not { Length: > 0 and <= 64 }) Add($"NetworkAdapters[{i}].{name}[{j}]", "must be 1 to 64 characters");
        }
        for (var i = 0; i < (p.Software?.Count ?? 0); i++)
        {
            var sw = p.Software![i];
            if (sw is null) { Add($"Software[{i}]", "must not be null"); continue; }
            Check(sw, $"Software[{i}].");
            if (string.IsNullOrWhiteSpace(sw.Name)) Add($"Software[{i}].Name", "is required");
        }
        if (p.CustomValues is { } custom)
        {
            if (custom.Count > MaxCustomValues) Add("CustomValues", $"must not have more than {MaxCustomValues} entries");
            foreach (var (key, value) in custom)
            {
                if (!CustomFields.IsValidKey(key)) Add($"CustomValues.{key}", "the name must be 1 to 40 lower-case letters, digits or underscores");
                if (value.ValueKind is System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Array)
                    Add($"CustomValues.{key}", "must be text, a number, true or false");
                else if (CustomText(value) is { Length: > CustomFields.MaxValueLength })
                    Add($"CustomValues.{key}", $"must not exceed {CustomFields.MaxValueLength} characters");
            }
        }
        return errors.ToDictionary(e => e.Key, e => e.Value.ToArray());
    }

    private static List<string>? Clean(List<string>? values) =>
        values?.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string? CustomText(System.Text.Json.JsonElement v) => v.ValueKind switch
    {
        System.Text.Json.JsonValueKind.String => v.GetString(),
        System.Text.Json.JsonValueKind.Number or System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => v.GetRawText(),
        _ => null,
    };

    /// <summary>Validates timing rules: no future timestamps (5 min skew), not older than 30 days.</summary>
    public static string? ValidateTiming(PushPayload p, DateTimeOffset now)
    {
        if (p.CollectedAt > now.AddMinutes(5)) return "collected_at is in the future";
        if (p.CollectedAt < now.AddDays(-30)) return "collected_at is older than 30 days";
        return null;
    }

    /// <summary>
    /// The source record of a payload. Payloads also get here without the checks of the HTTP endpoint (the queue, held
    /// inventory of an approved request), so a list that is null counts as empty and a null entry in a list is skipped.
    /// </summary>
    public static SourceRecord ToRecord(PushPayload p, DateTimeOffset receivedAt)
    {
        ArgumentNullException.ThrowIfNull(p);
        // JSON "network_adapters": null sets the property to null in spite of its type.
        var adapters = ((IEnumerable<PushAdapter?>?)p.NetworkAdapters ?? []).OfType<PushAdapter>().ToList();
        var f = new Dictionary<string, FieldValue>();
        void Put(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) f[k] = new FieldValue(v.Trim(), p.CollectedAt); }
        Put(FieldKeys.Model, p.Model);
        Put(FieldKeys.ChassisType, ChassisNormalizer.Normalize(p.ChassisType));
        Put(FieldKeys.OsFamily, p.Os?.Family);
        Put(FieldKeys.OsName, p.Os?.Name);
        // Windows: the build with patch level ("26100.2605", as since 1.0). macOS and Linux: the version ("14.5", "22.04"),
        // their build is a code name or the kernel. The build is kept apart as os_build.
        Put(FieldKeys.OsVersion, string.Equals(p.Os?.Family, "windows", StringComparison.OrdinalIgnoreCase)
            ? p.Os?.Build ?? p.Os?.Version
            : p.Os?.Version ?? p.Os?.Build);
        Put(FieldKeys.OsBuild, p.Os?.Build);
        Put(FieldKeys.Cpu, p.Hardware?.Cpu);
        if (p.Hardware?.RamMb is > 0) Put(FieldKeys.RamMb, p.Hardware.RamMb.Value.ToString());
        var disk = p.Hardware?.Disks?.Sum(d => d?.SizeGb ?? 0);
        if (disk is > 0) Put(FieldKeys.DiskTotalGb, disk.Value.ToString());
        Put(FieldKeys.Domain, p.Identity?.Domain);
        Put(FieldKeys.LastLoggedOnUser, p.Identity?.LastUserUpn);
        if (p.IsVirtual is not null) Put(FieldKeys.IsVirtual, p.IsVirtual.Value ? "true" : "false");
        if (p.Security?.Bitlocker is not null) Put(FieldKeys.BitLocker, Json.Write(p.Security.Bitlocker));
        Put(FieldKeys.SecureBoot, p.Security?.SecureBoot);
        if (p.Security?.Tpm is not null) Put(FieldKeys.Tpm, Json.Write(p.Security.Tpm));
        if (p.Security?.BiosPassword is not null) Put(FieldKeys.BiosPassword, Json.Write(p.Security.BiosPassword));
        if (p.Vdi is not null) Put("vdi", p.Vdi);
        Put(FieldKeys.AgentVersion, p.AgentVersion);
        var ip = adapters.SelectMany(a => a.Ips ?? []).FirstOrDefault(i => !string.IsNullOrWhiteSpace(i));
        Put(FieldKeys.IpAddress, ip);
        foreach (var (key, value) in p.CustomValues ?? [])
            if (CustomFields.IsValidKey(key)) Put(CustomFields.Prefix + key, CustomText(value));
        var access = AccessPayload.Read(p.Access);
        foreach (var (key, value) in access?.Fields() ?? []) Put(key, value);

        return new SourceRecord
        {
            Source = SourceKind.PushAgent,
            IntegrationId = IntegrationId,
            RecordId = p.AgentId.ToString(),
            CollectedAt = p.CollectedAt,
            LastSeen = receivedAt < p.CollectedAt ? receivedAt : p.CollectedAt,
            Ids = new Identifiers
            {
                Serial = p.SerialNumber, Manufacturer = p.Manufacturer, SmbiosUuid = p.SmbiosUuid, Hostname = p.Hostname,
                EntraDeviceId = p.Identity?.EntraDeviceId, AdObjectGuid = p.Identity?.AdObjectGuid, IntuneDeviceId = p.Identity?.IntuneDeviceId,
                FalconAid = p.Identity?.FalconAid, SplashtopId = p.Identity?.SplashtopId, AgentId = p.AgentId.ToString(),
            },
            Fields = f,
            Adapters = adapters.Where(a => !string.IsNullOrWhiteSpace(a.Mac)).Select(a => new NetworkAdapter(
                a.Mac,
                Enum.TryParse<AdapterType>(a.Type?.Replace("_", ""), true, out var t) ? t : AdapterType.Unknown,
                Enum.TryParse<BusType>(a.Bus, true, out var b) ? b : BusType.Unknown,
                a.Physical, a.Description, Clean(a.Ips), Clean(a.Gateways), Clean(a.DnsServers), a.Dhcp)).ToList(),
            // What a virtual machine says about the kind of its disks is made up by the hypervisor.
            Drives = DriveList.Clean(((IEnumerable<PushDisk?>?)p.Hardware?.Disks ?? []).OfType<PushDisk>().Select(d => new Drive(d.Name ?? "", d.Model, p.IsVirtual == true ? "virtual" : d.Type, d.SizeGb,
                d.Volumes?.Where(v => v?.Name is not null).Select(v => new DriveVolume(v.Name!, v.SizeMb, v.UsedMb, v.Encrypted)).ToList()))),
            Software = p.Software is null ? null : new SoftwareReport(
                p.Software.Where(s => !string.IsNullOrWhiteSpace(s?.Name)).Select(s => new SoftwareItem(s.Name, s.Version, s.Publisher,
                    string.Equals(s.Scope, "user", StringComparison.OrdinalIgnoreCase) ? SoftwareScope.User : SoftwareScope.Machine,
                    s.UpgradeCode, s.PackageFamilyName, s.Architecture, Core.Software.InstallDate.Read(s.InstalledOn))).ToList(),
                p.SoftwareInventoryComplete, p.AllUserProfilesEnumerated),
            Access = access,
            Ownership = Ownership.Corporate,
        };
    }

    /// <summary>Processes pending queue entries (ordered by server receive time) into source records.</summary>
    /// <remarks>Drains the whole queue in batches of <see cref="QueueBatchSize"/> so a backlog never waits for later runs.</remarks>
    public static async Task<int> ProcessQueueAsync(TopFeedDbContext db, Core.Matching.MatchSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        var total = 0;
        while (true)
        {
            var batch = await ProcessBatchAsync(db, settings, now, ct);
            if (batch.Taken == 0) break;
            total += batch.Records;
            if (batch.Taken < QueueBatchSize) break;
        }
        await db.IngestQueue.Where(q => q.Status != "pending" && q.ReceivedAt < now.AddDays(-7)).ExecuteDeleteAsync(ct);
        return total;
    }

    private static async Task<(int Taken, int Records)> ProcessBatchAsync(TopFeedDbContext db, Core.Matching.MatchSettings settings, DateTimeOffset now, CancellationToken ct)
    {
        var pending = await db.IngestQueue.Where(q => q.Status == "pending").OrderBy(q => q.ReceivedAt).Take(QueueBatchSize).ToListAsync(ct);
        if (pending.Count == 0) return (0, 0);
        var latestPerAgent = pending.GroupBy(q => q.AgentId).Select(g => g.OrderByDescending(q => q.CollectedAt).ThenByDescending(q => q.ReceivedAt).First()).ToList();
        foreach (var q in pending.Except(latestPerAgent)) q.Status = "superseded";
        var records = new List<SourceRecord>();
        var ids = latestPerAgent.Select(q => q.AgentId).ToList();
        var prior = await db.SourceRecords.AsNoTracking()
            .Where(r => r.IntegrationId == IntegrationId && ids.Contains(r.RecordId))
            .Select(r => new { r.RecordId, r.NormalizedJson, r.LastSeenAt }).ToListAsync(ct);
        var watermark = prior.ToDictionary(r => r.RecordId,
            r => Json.Read<SourceRecord>(r.NormalizedJson).CollectedAt ?? r.LastSeenAt);
        foreach (var q in latestPerAgent)
        {
            if (q.CollectedAt <= watermark.GetValueOrDefault(q.AgentId))
            {
                q.Status = "superseded";
                continue;
            }
            try
            {
                // A payload that cannot be read or turned into a record fails alone; the rest of the batch goes on.
                records.Add(ToRecord(Json.Read<PushPayload>(q.PayloadJson), q.ReceivedAt));
                q.Status = "done";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                q.Attempts++;
                q.LastError = ex.Message;
                q.Status = "failed";
            }
        }
        await RecordStore.UpsertAsync(db, IntegrationId, records, isFullSnapshot: false, isComplete: true, settings, now, ct);
        await db.SaveChangesAsync(ct);
        return (pending.Count, records.Count);
    }
}
