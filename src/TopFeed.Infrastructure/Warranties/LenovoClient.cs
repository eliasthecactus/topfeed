using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.Common;

namespace TopFeed.Infrastructure.Warranties;

/// <summary>A device to look up. The machine type is only sent when Lenovo has several devices with the serial number.</summary>
public sealed record LenovoDevice(string Serial, string? MachineType);

public enum LenovoResult { Found, NotFound, Ambiguous }

/// <param name="Warranty">Null unless the device was found.</param>
public sealed record LenovoAnswer(string Serial, LenovoResult Result, Warranty? Warranty);

/// <summary>
/// Lenovo's eSupport API (version 2.5): the warranty of devices by serial number. Lenovo gives the client ID out through its
/// account managers. It is written from Lenovo's documentation and was not run against the real API yet.
/// </summary>
public sealed partial class LenovoClient(IHttpClientFactory httpFactory)
{
    public const string BaseUrl = "https://supportapi.lenovo.com/v2.5/";
    /// <summary>Serial numbers per request. Lenovo documents the list, but not how long it may be.</summary>
    public const int BatchSize = 50;
    /// <summary>A serial number from Lenovo's documentation, for the connection test.</summary>
    private const string SampleSerial = "PG01GTB2";
    private const string What = "Lenovo warranty lookup";

    public static IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new("clientId", "Client ID", IsSecret: true, Help: "From your Lenovo account manager or sales representative. It needs the role WebAPI.Warranty."),
        new("refreshDays", "Look up again after (days)", Required: false, Placeholder: WarrantyLookup.DefaultRefreshDays.ToString(CultureInfo.InvariantCulture),
            Help: "How often TopFeed asks for a device it already has the warranty of, for example to notice an extension. New devices are looked up in the next sync run."),
    ];

    /// <summary>Asks for up to <see cref="BatchSize"/> devices. There is one answer for each of them.</summary>
    public async Task<IReadOnlyList<LenovoAnswer>> LookUpAsync(IntegrationConfig config, IReadOnlyList<LenovoDevice> devices, CancellationToken ct)
    {
        if (devices.Count == 0) return [];
        if (config.UseFake) return devices.Select(d => DemoWarranties.Of(d.Serial)).ToList();
        var answers = Read(await SendAsync(config, devices.Select(d => d.Serial), ct).ConfigureAwait(false));
        // Several devices have this serial number: Lenovo wants the machine type with it.
        var again = devices.Where(d => d.MachineType is not null && answers.GetValueOrDefault(d.Serial)?.Result == LenovoResult.Ambiguous).ToList();
        if (again.Count > 0)
            foreach (var (serial, answer) in Read(await SendAsync(config, again.Select(d => $"{d.Serial}.{d.MachineType}"), ct).ConfigureAwait(false)))
                answers[serial] = answer;
        return devices.Select(d => answers.GetValueOrDefault(d.Serial) ?? new LenovoAnswer(d.Serial, LenovoResult.NotFound, null)).ToList();
    }

    public async Task<ConnectionTestResult> TestAsync(IntegrationConfig config, CancellationToken ct)
    {
        if (config.UseFake) return new(true, "Demo data: TopFeed makes up the warranties and does not contact Lenovo.");
        try
        {
            await SendAsync(config, [SampleSerial], ct).ConfigureAwait(false);
            return new(true, "Connected to Lenovo. The client ID may read warranties.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new(false, ex is SourceApiException or InvalidOperationException ? ex.Message : "Lenovo: " + SafeError.Describe(ex));
        }
    }

    private async Task<JsonElement> SendAsync(IntegrationConfig config, IEnumerable<string> serials, CancellationToken ct)
    {
        var clientId = config.RequiredSecret("clientId");
        // As in Lenovo's example: one field with all serial numbers, separated by commas. They are letters and digits only.
        var body = "Serial=" + string.Join(',', serials);
        using var response = await HttpSend.WithRetryAfterAsync(httpFactory.CreateClient(SourceHttpClients.Lenovo), () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "warranty")
            {
                Content = new StringContent(body, new MediaTypeHeaderValue("application/x-www-form-urlencoded")),
            };
            request.Headers.TryAddWithoutValidation("ClientID", clientId);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            // The names of the services come in this language.
            request.Headers.TryAddWithoutValidation("Accept-Language", "en");
            return request;
        }, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new SourceApiException($"Lenovo did not accept the client ID (HTTP {(int)response.StatusCode}). Check it, and that it has the role WebAPI.Warranty.", response.StatusCode);
        HttpSend.EnsureSuccess(response, What);
        return await HttpSend.ReadJsonAsync(response, What, ct).ConfigureAwait(false);
    }

    /// <summary>The answers by serial number. The order of the list is not documented, so it does not count.</summary>
    private static Dictionary<string, LenovoAnswer> Read(JsonElement json)
    {
        var items = json.ValueKind switch
        {
            JsonValueKind.Array => json.EnumerateArray().ToList(),
            JsonValueKind.Object => [json],
            _ => throw new SourceApiException($"{What}: the answer is not a list of devices."),
        };
        var answers = new Dictionary<string, LenovoAnswer>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.Where(i => i.ValueKind == JsonValueKind.Object))
        {
            // With the machine type in the question ("SERIAL.MT") it can be in the answer too.
            if (item.Str("Serial")?.Split('.')[0] is not { Length: > 0 } serial) continue;
            answers[serial] = Answer(serial.ToUpperInvariant(), item);
        }
        // Otherwise a changed format would look like devices without a warranty.
        if (items.Count > 0 && answers.Count == 0) throw new SourceApiException($"{What}: the answer has no serial numbers.{(Code(items[0]) is { } code ? $" Lenovo's error code is {code}." : "")}");
        return answers;
    }

    private static LenovoAnswer Answer(string serial, JsonElement item)
    {
        if (Code(item) is { } code && code != 0) return new(serial, code == 101 ? LenovoResult.Ambiguous : LenovoResult.NotFound, null);
        var periods = item.Array("Warranty").Select(w => new WarrantyPeriod(w.Str("Name") ?? w.Str("Description") ?? w.Str("ID"), Type(w.Str("Type")), Day(w.Str("Start")), Day(w.Str("End"))))
            .Concat(item.Array("Contract").Select(c => new WarrantyPeriod(c.Str("SLA") is { } sla ? $"Contract: {sla}" : $"Contract {c.Str("Contract")}".Trim(), "Contract", Day(c.Str("Start")), Day(c.Str("End")))))
            .Where(p => p.Start is not null || p.End is not null).ToList();
        var shipped = Day(item.Str("Shipped"));
        return periods.Count == 0 && shipped is null ? new(serial, LenovoResult.NotFound, null) : new(serial, LenovoResult.Found, Warranty.Of(periods, shipped));
    }

    /// <summary>The error code in an answer: 100 not found, 101 several devices. Lenovo documents the codes but not the name of the property.</summary>
    private static long? Code(JsonElement item)
    {
        foreach (var p in item.EnumerateObject())
        {
            if (p.Name.EndsWith("Code", StringComparison.OrdinalIgnoreCase) && item.Long(p.Name) is { } code) return code;
            if (p.Name.Contains("Error", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object && Code(p.Value) is { } inner) return inner;
        }
        return null;
    }

    private static string? Type(string? type) => string.IsNullOrWhiteSpace(type) || type.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase) ? null
        : char.ToUpperInvariant(type[0]) + type[1..].ToLowerInvariant();

    /// <summary>The day as it is written: a warranty has no time of day, and converting one could move it to the day before.</summary>
    private static DateOnly? Day(string? text)
    {
        if (text is null) return null;
        var found = text.Length >= 10 && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day
            : DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time) ? DateOnly.FromDateTime(time) : (DateOnly?)null;
        return found is { Year: > 1980 } ? found : null;
    }

    /// <summary>The machine type is the first half of Lenovo's model number: 21CB of 21CB000SMZ. Null for a name such as "ThinkPad T14 Gen 3".</summary>
    public static string? MachineType(string? model) => model?.Trim().ToUpperInvariant() is { } m && ModelNumber().IsMatch(m) ? m[..4] : null;

    [GeneratedRegex("^[0-9][0-9A-Z]{3}([0-9A-Z]{6})?$")]
    private static partial Regex ModelNumber();
}

/// <summary>Made up warranties for demo data. The same serial number always has the same one.</summary>
internal static class DemoWarranties
{
    public static LenovoAnswer Of(string serial)
    {
        var n = serial.Aggregate(17, (h, c) => (h * 31 + c) % 1_000_003);
        if (n % 10 == 0) return new(serial, LenovoResult.NotFound, null);
        var start = new DateOnly(2022, 6, 1).AddDays(n % 1500);
        var periods = new List<WarrantyPeriod> { new("3 Year Depot Support", "Base", start, start.AddYears(3).AddDays(-1)) };
        if (n % 3 == 0) periods.Add(new("5 Year Premier Support", "Upgrade", start, start.AddYears(5).AddDays(-1)));
        return new(serial, LenovoResult.Found, Warranty.Of(periods, start.AddDays(-12)));
    }
}
