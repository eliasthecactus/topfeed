using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TopFeed.Core.Dns;
using TopFeed.Core.Model;
using TopFeed.Core.Reconciliation;
using TopFeed.Host.Card;
using TopFeed.Host.Jobs;
using TopFeed.Infrastructure.Explore;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using TopFeed.Infrastructure.Topdesk;

namespace TopFeed.Integration.Tests;

/// <summary>The keys in the address of a card, and the TOPdesk addresses that may show one.</summary>
public sealed class AssetCardKeyTests
{
    private const string Asset = "0b5a3c1e-7d0c-4f4e-9d59-2f6a3b0c9e11";
    private static AssetCardSigner Signer() => new(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void A_key_names_its_asset_and_only_with_the_secret_it_was_made_with()
    {
        var signer = Signer();
        var key = signer.KeyFor(Asset)!;
        Assert.Equal(key, signer.KeyFor(Asset));
        Assert.Equal(Asset, signer.AssetIdOf(key));
        Assert.True(key.Length <= 60, "the documentation asks for a field of 60 characters");
        Assert.Matches("^[A-Za-z0-9._-]+$", key); // goes into an address as it is
        Assert.Null(Signer().AssetIdOf(key));
    }

    [Fact]
    public void An_altered_key_or_one_of_another_asset_is_none()
    {
        var signer = Signer();
        var key = signer.KeyFor(Asset)!;
        const string other = "1b5a3c1e-7d0c-4f4e-9d59-2f6a3b0c9e11";
        for (var i = 0; i < key.Length; i++)
            Assert.Null(signer.AssetIdOf(key[..i] + (key[i] == 'A' ? 'B' : 'A') + key[(i + 1)..]));
        Assert.Null(signer.AssetIdOf(other + key[Asset.Length..]));
        Assert.Null(signer.AssetIdOf(key[..^1]));
        Assert.Null(signer.AssetIdOf(key + "A"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData(".AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("a b.AAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("{topfeed_card_key}")]
    public void Something_else_is_no_key(string? text) => Assert.Null(Signer().AssetIdOf(text));

    [Fact]
    public void An_ID_that_cannot_stand_in_an_address_gets_no_key()
    {
        Assert.Null(Signer().KeyFor(null));
        Assert.Null(Signer().KeyFor(""));
        Assert.Null(Signer().KeyFor("a/b"));
        Assert.Null(Signer().KeyFor("a\n"));
        Assert.Null(Signer().KeyFor(new string('a', 101)));
    }

    [Theory]
    [InlineData("https://example.topdesk.net", "https://example.topdesk.net")]
    [InlineData(" https://Example.TOPdesk.net/tas/secure/index.html?a=b ", "https://example.topdesk.net")]
    [InlineData("example.topdesk.net", "https://example.topdesk.net")]
    [InlineData("https://topdesk.example.ch:8443/", "https://topdesk.example.ch:8443")]
    [InlineData("https://[2001:db8::1]:8443", "https://[2001:db8::1]:8443")]
    [InlineData("http://topdesk.example.ch", null)]
    [InlineData("http://localhost:8080", null)]
    [InlineData("https://*.topdesk.net", null)]
    [InlineData("https://a.example; script-src *", null)]
    [InlineData("https://user@a.example", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("*", null)]
    [InlineData("", null)]
    public void Only_a_plain_https_address_can_show_a_card(string address, string? origin) => Assert.Equal(origin, TopdeskCardConfig.Origin(address));

    [Fact]
    public void Http_on_this_computer_is_for_development_and_stored_addresses_are_checked_again()
    {
        Assert.Equal("http://localhost:8080", TopdeskCardConfig.Origin("http://localhost:8080/x", allowLocalHttp: true));
        Assert.Null(TopdeskCardConfig.Origin("http://topdesk.example.ch", allowLocalHttp: true));
        var stored = new TopdeskCardConfig { Enabled = true, Origins = ["https://a.example", "https://b.example 'unsafe-inline'", "https://A.example/"] };
        Assert.Equal(["https://a.example"], stored.AllowedOrigins(false));
    }
}

/// <summary>Writing the keys into the TOPdesk assets.</summary>
[Collection("pipeline")]
public sealed class AssetCardSyncTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    private static async Task SwitchOnAsync(Pipeline p, bool enabled = true)
    {
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with
        {
            CardKeyFieldId = FakeTopdeskClient.CardKeyField, SoftwareCardKeyFieldId = FakeTopdeskClient.CardKeyField,
        }, "test");
        await settings.SetAsync(SettingKeys.TopdeskCard, new TopdeskCardConfig { Enabled = enabled, Origins = ["https://example.topdesk.net"] }, "test");
    }

    private static List<FakeTopdeskWrite> KeyWrites(Pipeline p, int from = 0) =>
        p.Topdesk.Writes.Skip(from).Where(w => w.Payload.ContainsKey(FakeTopdeskClient.CardKeyField)).ToList();

    private static async Task<AssetCardSigner> SignerAsync(Pipeline p) => (await p.Services.GetRequiredService<AssetCardKeys>().CurrentAsync())!;

    private static async Task<(List<string> Hardware, List<string> Software)> AssetsAsync(Pipeline p) => (
        await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived && !d.IgnoreDynamicSync).Select(d => d.TopdeskAssetId).ToListAsync()),
        await p.QueryAsync(db => db.SoftwareVersions.Where(v => v.TopdeskAssetId != null && v.Status != "archived").Select(v => v.TopdeskAssetId!).ToListAsync()));

    private static async Task<string?> KeyOnAsync(Pipeline p, string asset) => (await p.Topdesk.GetAssetAsync(asset, None))!.Fields.GetValueOrDefault(FakeTopdeskClient.CardKeyField);

    [Fact]
    public async Task Every_asset_gets_its_key_once_and_new_keys_are_written_again()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        Assert.Empty(KeyWrites(p));
        await SwitchOnAsync(p);

        await p.RunAsync();

        var signer = await SignerAsync(p);
        var (hardware, software) = await AssetsAsync(p);
        Assert.NotEmpty(hardware);
        Assert.NotEmpty(software);
        foreach (var asset in hardware.Concat(software)) Assert.Equal(signer.KeyFor(asset), await KeyOnAsync(p, asset));
        var progress = await p.Services.GetRequiredService<AssetCardKeys>().ProgressAsync(await p.Services.GetRequiredService<SettingsStore>().MappingAsync());
        Assert.Equal((progress.HardwareAll, progress.SoftwareAll), (progress.Hardware, progress.Software));
        Assert.Equal((hardware.Count, software.Count), (progress.HardwareAll, progress.SoftwareAll));

        var written = p.Topdesk.Writes.Count;
        await p.RunAsync();
        Assert.Empty(KeyWrites(p, written));

        // Neither the history of a device nor its values know the key.
        Assert.False(await p.QueryAsync(db => db.FieldHistory.AnyAsync(h => h.FieldKey == AssetCardKeys.FieldKey)));
        Assert.DoesNotContain(await p.QueryAsync(db => db.Devices.Select(d => d.MergedJson).ToListAsync()), j => j.Contains(AssetCardKeys.FieldKey, StringComparison.Ordinal));

        written = p.Topdesk.Writes.Count;
        await p.Services.GetRequiredService<AssetCardKeys>().ReplaceAsync("test");
        var renewed = await SignerAsync(p);
        Assert.Null(renewed.AssetIdOf(signer.KeyFor(hardware[0])));
        await p.RunAsync();
        Assert.Equal(hardware.Count + software.Count, KeyWrites(p, written).Count);
        foreach (var asset in hardware.Concat(software)) Assert.Equal(renewed.KeyFor(asset), await KeyOnAsync(p, asset));
    }

    [Fact]
    public async Task A_key_changed_by_hand_in_TOPdesk_is_put_right()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await SwitchOnAsync(p);
        await p.RunAsync();
        await p.RunAsync();
        var signer = await SignerAsync(p);
        var (hardware, software) = await AssetsAsync(p);
        foreach (var asset in new[] { hardware[0], software[0] })
            await p.Topdesk.UpdateAssetAsync(asset, new Dictionary<string, string?> { [FakeTopdeskClient.CardKeyField] = "typed by hand" }, None);

        await p.RunAsync();

        Assert.Equal(signer.KeyFor(hardware[0]), await KeyOnAsync(p, hardware[0]));
        Assert.Equal(signer.KeyFor(software[0]), await KeyOnAsync(p, software[0]));
    }

    [Fact]
    public async Task Nothing_is_written_while_the_card_is_off_or_in_a_dry_run()
    {
        await using (var off = await Pipeline.CreateAsync(live: true))
        {
            await SwitchOnAsync(off, enabled: false);
            await off.RunAsync();
            await off.RunAsync();
            Assert.Empty(KeyWrites(off));
        }

        await using var dry = await Pipeline.CreateAsync();
        await SwitchOnAsync(dry);
        await dry.RunAsync();
        Assert.Empty(dry.Topdesk.Writes);
        Assert.True(await dry.QueryAsync(db => db.PendingChanges.AnyAsync(c => c.After != null && c.After.Contains(FakeTopdeskClient.CardKeyField))), "a dry run shows the keys it would write");
    }

    /// <summary>
    /// With "Field IDs to read" set, the list of the assets may not have the field with the key. (Hardware needs every
    /// mapped field in that setting, the key like any other: a write starts from the value that was read.)
    /// </summary>
    [Fact]
    public async Task A_list_without_the_key_field_does_not_write_the_keys_of_software_again_and_again()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        p.TopdeskOverride = ListWithoutKeys.For(p.Topdesk);
        await SwitchOnAsync(p);
        await p.RunAsync();
        await p.RunAsync();
        var signer = await SignerAsync(p);
        var (_, software) = await AssetsAsync(p);
        foreach (var asset in software) Assert.Equal(signer.KeyFor(asset), await KeyOnAsync(p, asset));

        var written = p.Topdesk.Writes.Count;
        await p.RunAsync();
        Assert.DoesNotContain(KeyWrites(p, written), w => software.Contains(w.Target));
    }

    /// <summary>A field the software template does not have: one refused write, and everything else of the run still goes out.</summary>
    [Fact]
    public async Task A_refused_key_of_a_software_asset_does_not_stop_the_other_writes()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await SwitchOnAsync(p);
        await settings.SetAsync(SettingKeys.TopdeskMapping, await settings.MappingAsync() with { SoftwareCardKeyFieldId = "no_such_field" }, "test");

        Assert.Equal("partial", (await p.Orchestrator.RunAsync("manual")).Status);

        var pending = await p.QueryAsync(db => db.PendingChanges.AsNoTracking().Where(c => c.After != null && c.After.Contains("no_such_field")).ToListAsync());
        var (hardware, software) = await AssetsAsync(p);
        Assert.Equal(software.Count, pending.Count);
        Assert.All(pending, c => Assert.Equal("Failed", c.State));
        var signer = await SignerAsync(p);
        foreach (var asset in hardware) Assert.Equal(signer.KeyFor(asset), await KeyOnAsync(p, asset));
    }

    [Fact]
    public async Task No_list_and_no_report_has_the_keys()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await SwitchOnAsync(p);
        await p.RunAsync();
        await p.RunAsync();
        var signer = await SignerAsync(p);
        await using var db = await p.DbFactory.CreateDbContextAsync();
        Assert.True(await db.Devices.AnyAsync(d => TopFeedDbContext.JsonText(d.TopdeskFieldsJson, FakeTopdeskClient.CardKeyField) != null));

        // Explore, and with it the feed for Excel and Power BI.
        var data = await ExploreLoader.LoadAsync(db, await p.Services.GetRequiredService<SettingsStore>().MappingAsync(), new Dictionary<string, (string, string)>(), s => s, DateTimeOffset.UtcNow, None);
        Assert.DoesNotContain(data.Fields, f => f.Key.Contains(FakeTopdeskClient.CardKeyField, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(data.Devices.SelectMany(d => d.Fields.Values), v => signer.AssetIdOf(v) is not null);

        // The audit log has that keys were made, but not with what.
        var stored = Json.TryRead<AssetCardSecret>(await db.Settings.Where(s => s.Key == AssetCardKeys.SettingKey).Select(s => s.ValueJson).SingleAsync())!.SecretProtected!;
        var audit = await db.ConfigAudit.AsNoTracking().Where(a => a.Key == "topdesk_card").ToListAsync();
        Assert.Contains(audit, a => a.NewValue == "card keys created");
        Assert.DoesNotContain(audit, a => $"{a.OldValue}{a.NewValue}".Contains(stored, StringComparison.Ordinal));
    }

    public class ListWithoutKeys : DispatchProxy
    {
        private ITopdeskClient _inner = null!;

        public static ITopdeskClient For(ITopdeskClient inner)
        {
            var client = Create<ITopdeskClient, ListWithoutKeys>();
            ((ListWithoutKeys)(object)client)._inner = inner;
            return client;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            object? result;
            try { result = method!.Invoke(_inner, args); }
            catch (TargetInvocationException ex) when (ex.InnerException is { } inner) { ExceptionDispatchInfo.Throw(inner); throw; }
            return result is IAsyncEnumerable<TopdeskAsset> assets
                ? assets.Select(a => a.TemplateId != FakeTopdeskClient.SoftwareTemplateId ? a : a with { Fields = a.Fields.Where(f => f.Key != FakeTopdeskClient.CardKeyField).ToDictionary(f => f.Key, f => f.Value) })
                : result;
        }
    }
}

/// <summary>The page inside TOPdesk, through the whole application.</summary>
[Collection("pipeline")]
public sealed class AssetCardPageTests
{
    private const string Topdesk = "https://example.topdesk.net";

    private sealed class Host(string connectionString) : WebApplicationFactory<Program>
    {
        private readonly string _keys = Directory.CreateTempSubdirectory("topfeed-keys-").FullName;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:TopFeed", connectionString);
            builder.UseSetting("DataProtection:KeyDirectory", _keys);
            builder.UseSetting("LocalAdmin:Password", Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "-aZ");
            builder.ConfigureTestServices(s => s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SchedulerService))));
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Directory.Delete(_keys, recursive: true);
        }

        /// <summary>Someone who is not signed in.</summary>
        public HttpClient Browser(string scheme = "https") => CreateClient(new() { BaseAddress = new Uri(scheme + "://localhost"), AllowAutoRedirect = false });

        public Task SetAsync(bool enabled, params string[] origins) =>
            Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.TopdeskCard, new TopdeskCardConfig { Enabled = enabled, Origins = [.. origins] }, "test");

        public async Task<string> KeyAsync(string asset) => (await Services.GetRequiredService<AssetCardKeys>().EnsureAsync("test")).KeyFor(asset)!;
    }

    private static async Task<Host> StartAsync(Pipeline p)
    {
        await using var db = await p.DbFactory.CreateDbContextAsync();
        return new Host(db.Database.GetConnectionString()!);
    }

    private static string Policy(HttpResponseMessage r) => r.Headers.GetValues("Content-Security-Policy").Single();

    private static async Task<(HttpStatusCode Status, string Html)> CardAsync(HttpClient browser, string key)
    {
        var r = await browser.GetAsync($"/embed/asset?key={key}");
        return (r.StatusCode, WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task Only_the_card_can_be_framed_and_only_by_TOPdesk_while_it_is_on()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await using var host = await StartAsync(p);
        using var browser = host.Browser();
        var device = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && d.LastSeenAt != null).OrderBy(d => d.TopdeskName).FirstAsync());
        var address = $"/embed/asset?key={await host.KeyAsync(device.TopdeskAssetId)}";

        // Off, or on without an address that can be allowed: nothing, and not in a frame.
        foreach (var origins in new string[]?[] { null, [], ["https://*.topdesk.net"] })
        {
            if (origins is not null) await host.SetAsync(true, origins);
            var off = await browser.GetAsync(address);
            Assert.Equal(HttpStatusCode.NotFound, off.StatusCode);
            Assert.Contains("frame-ancestors 'none'", Policy(off), StringComparison.Ordinal);
            Assert.Equal("DENY", off.Headers.GetValues("X-Frame-Options").Single());
            Assert.DoesNotContain(device.TopdeskName, await off.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        await host.SetAsync(true, Topdesk);
        var on = await browser.GetAsync(address);
        var html = await on.Content.ReadAsStringAsync();
        Assert.Equal((HttpStatusCode.OK, "text/html"), (on.StatusCode, on.Content.Headers.ContentType?.MediaType));
        Assert.Contains(device.TopdeskName, html, StringComparison.Ordinal);
        Assert.Equal($"default-src 'none'; style-src 'self'; img-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors {Topdesk}", Policy(on));
        Assert.False(on.Headers.Contains("X-Frame-Options"));
        Assert.True(on.Headers.CacheControl!.NoStore);
        Assert.False(on.Headers.Contains("Set-Cookie"));
        // The policy blocks these, so the page must do without.
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" style=", html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/card.css")).StatusCode);

        // No other page.
        foreach (var other in new[] { "/", "/login", "/inventory", "/topdesk-card", "/embed", "/card.css" })
        {
            var r = await browser.GetAsync(other);
            Assert.Contains("frame-ancestors 'none'", Policy(r), StringComparison.Ordinal);
            Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
        }

        // Without HTTPS the key would be readable on the way.
        using var plain = host.Browser("http");
        var unsafeAnswer = await plain.GetAsync(address);
        Assert.NotEqual(HttpStatusCode.OK, unsafeAnswer.StatusCode);
        Assert.DoesNotContain(device.TopdeskName, await unsafeAnswer.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_valid_key_there_is_a_message_and_no_data()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await using var host = await StartAsync(p);
        await host.SetAsync(true, Topdesk);
        using var browser = host.Browser();
        var device = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null).OrderBy(d => d.TopdeskName).FirstAsync());
        var key = await host.KeyAsync(device.TopdeskAssetId);

        foreach (var wrong in new[] { "", key[..^2] + "zz", device.TopdeskAssetId, "%3Cscript%3E" })
        {
            var r = await browser.GetAsync($"/embed/asset?key={wrong}");
            var html = await r.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            Assert.EndsWith("frame-ancestors " + Topdesk, Policy(r), StringComparison.Ordinal); // the message shows inside TOPdesk
            Assert.Contains("No card for this asset yet", html, StringComparison.Ordinal);
            Assert.DoesNotContain(device.TopdeskName, html, StringComparison.Ordinal);
            Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/embed/asset")).StatusCode);

        var (status, unknown) = await CardAsync(browser, await host.KeyAsync("an-asset-TopFeed-does-not-have"));
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Contains("does not know this asset", unknown, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await CardAsync(browser, key)).Status);
        await host.Services.GetRequiredService<AssetCardKeys>().ReplaceAsync("test");
        Assert.Equal(HttpStatusCode.NotFound, (await CardAsync(browser, key)).Status);
        Assert.Equal(HttpStatusCode.OK, (await CardAsync(browser, await host.KeyAsync(device.TopdeskAssetId))).Status);
    }

    /// <summary>Every value TopFeed can have on a device, each with a text of its own: only the chosen ones are on the card.</summary>
    [Fact]
    public async Task A_device_card_has_the_chosen_values_only_and_shows_them_as_text()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        var keys = typeof(FieldKeys).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f is { IsLiteral: true } && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!).Distinct().ToList();
        Assert.Contains(FieldKeys.PrimaryUser, keys);
        static string Mark(string key, string kind) => $"[{kind}:{key}]";
        Guid id;
        string asset;
        await using (var db = await p.DbFactory.CreateDbContextAsync())
        {
            var agents = db.SourceRecords.Where(r => r.Source == nameof(SourceKind.PushAgent) && !r.IsDeleted && r.SupersededBy == null && r.DeviceId != null).Select(r => r.DeviceId!.Value);
            var d = await db.Devices.Where(d => d.TopdeskReadAt != null && d.DeviceType == "Computer" && agents.Contains(d.Id)).OrderBy(d => d.TopdeskName).FirstAsync();
            (id, asset) = (d.Id, d.TopdeskAssetId);
            var merged = Json.Read<Dictionary<string, TopFeed.Core.Merging.MergedField>>(d.MergedJson);
            var sample = merged.Values.First();
            d.MergedJson = Json.Write(keys.ToDictionary(k => k, k => sample with { Value = Mark(k, "now"), Reason = "[reason]" }));
            d.TopdeskName = "<b>PC</b>";
            d.TopdeskFieldsJson = Json.Write(new Dictionary<string, string?> { ["note"] = "[topdesk]" });
            // Accounts, groups, SSH keys and remote access of the agent's report: every text of it replaced.
            foreach (var r in await db.SourceRecords.Where(r => r.DeviceId == id && r.Source == nameof(SourceKind.PushAgent)).ToListAsync())
            {
                var record = JsonNode.Parse(r.NormalizedJson)!;
                record["access"] = JsonNode.Parse("""
                    {"accounts":[{"name":"[access]","fullName":"[access]"}],"groups":[{"name":"[access]","members":["[access]"]}],"profiles":[{"name":"[access]"}],
                     "sshKeys":[{"user":"[access]","fingerprint":"[access]"}],"remote":{"rdp":true,"rdpNla":false,"firewallEnabled":false,"firewallProfilesOff":["Public"]}}
                    """);
                r.NormalizedJson = record.ToJsonString();
            }
            await db.FieldHistory.Where(h => h.DeviceId == id).ExecuteDeleteAsync();
            var now = DateTimeOffset.UtcNow;
            db.FieldHistory.AddRange(keys.Select(k => new DeviceFieldHistoryEntity { DeviceId = id, FieldKey = k, OldValue = Mark(k, "old"), NewValue = Mark(k, "new"), Source = "[source]", Reason = "[reason]", At = now.AddMinutes(k == FieldKeys.PrimaryUser ? 1 : 0) }));
            await db.Alerts.Where(a => a.DeviceId == id).ExecuteDeleteAsync();
            db.Alerts.AddRange(
                new AlertEntity { Id = Guid.CreateVersion7(), Type = "HardwareChange", DedupKey = "a", DeviceId = id, Title = "<b>PC</b>: memory <img src=x>", Details = "[details]", Status = "open", FirstRaisedAt = now, LastRaisedAt = now },
                new AlertEntity { Id = Guid.CreateVersion7(), Type = "AgentGap", DedupKey = "b", DeviceId = id, Title = "Seen by hand", Details = "[details]", Status = "acknowledged", FirstRaisedAt = now, LastRaisedAt = now },
                new AlertEntity { Id = Guid.CreateVersion7(), Type = "AgentGap", DedupKey = "c", DeviceId = id, Title = "[resolved]", Details = "[details]", Status = "resolved", FirstRaisedAt = now, LastRaisedAt = now },
                new AlertEntity { Id = Guid.CreateVersion7(), Type = "AgentGap", DedupKey = "d", DeviceId = id, Title = "[suppressed]", Details = "[details]", Status = "suppressed", FirstRaisedAt = now, LastRaisedAt = now });
            await db.SaveChangesAsync();
        }
        await using var host = await StartAsync(p);
        await host.SetAsync(true, Topdesk);
        using var browser = host.Browser();
        var raw = await (await browser.GetAsync($"/embed/asset?key={await host.KeyAsync(asset)}")).Content.ReadAsStringAsync();
        var html = WebUtility.HtmlDecode(raw);

        string[] shown = [FieldKeys.Hostname, FieldKeys.Manufacturer, FieldKeys.Model, FieldKeys.Serial, FieldKeys.OsName, FieldKeys.OsVersion, FieldKeys.Cpu, FieldKeys.RamMb, FieldKeys.PrimaryUser, FieldKeys.Domain];
        Assert.Equal(shown.Order(), keys.Where(k => html.Contains(Mark(k, "now"), StringComparison.Ordinal)).Order());
        Assert.Contains(Mark(FieldKeys.PrimaryUser, "old"), html, StringComparison.Ordinal);
        Assert.All(keys.Where(k => html.Contains(Mark(k, "old"), StringComparison.Ordinal) || html.Contains(Mark(k, "new"), StringComparison.Ordinal)), k => Assert.Contains(k, AssetCardService.ChangeFields));
        foreach (var never in new[] { "[access]", "[topdesk]", "[reason]", "[source]", "[details]", "[resolved]", "[suppressed]" }) Assert.DoesNotContain(never, html, StringComparison.Ordinal);
        Assert.DoesNotContain(FieldKeys.LastLoggedOnUser, AssetCardService.ChangeFields);

        // Remote access and firewall only when an admin put them on the card, and then nothing else of the agent's report.
        Assert.DoesNotContain("Remote access", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Firewall", html, StringComparison.Ordinal);
        await host.Services.GetRequiredService<SettingsStore>().SetAsync(SettingKeys.TopdeskCard, new TopdeskCardConfig { Enabled = true, Origins = [Topdesk], ShowRemoteAccess = true }, "test");
        var (_, more) = await CardAsync(browser, await host.KeyAsync(asset));
        Assert.Contains("Remote access", more, StringComparison.Ordinal);
        Assert.Contains("On, without Network Level Authentication", more, StringComparison.Ordinal);
        Assert.Contains("Off in Public", more, StringComparison.Ordinal);
        foreach (var never in new[] { "[access]", Mark(FieldKeys.LocalAdmins, "now"), Mark(FieldKeys.LastLoggedOnUser, "now") }) Assert.DoesNotContain(never, more, StringComparison.Ordinal);

        // Text from sources and TOPdesk stays text.
        Assert.DoesNotContain("<b>", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", raw, StringComparison.Ordinal);
        Assert.Contains("&lt;b&gt;PC&lt;/b&gt;", raw, StringComparison.Ordinal);
        Assert.Contains("Memory <img src=x>", html, StringComparison.Ordinal);
        Assert.Contains("acknowledged", html, StringComparison.Ordinal);
        Assert.Contains($"/inventory/{id}", html, StringComparison.Ordinal);
    }

    /// <summary>From the objects an agent sends to the words on the card.</summary>
    [Fact]
    public async Task A_device_card_says_whether_the_drive_is_encrypted_and_what_TPM_there_is()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await using var host = await StartAsync(p);
        await host.SetAsync(true, Topdesk);
        using var browser = host.Browser();
        var devices = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && d.DeviceType == "Computer"
            && db.SourceRecords.Any(r => r.DeviceId == d.Id && r.Source == nameof(SourceKind.PushAgent) && !r.IsDeleted && r.SupersededBy == null)).OrderBy(d => d.TopdeskName).Take(12).ToListAsync());
        var cards = new List<string>();
        foreach (var d in devices) cards.Add((await CardAsync(browser, await host.KeyAsync(d.TopdeskAssetId))).Html);
        Assert.NotEmpty(cards);
        Assert.All(cards, c =>
        {
            Assert.Contains("<dt>Drive encryption</dt><dd>On (BitLocker, XTS-AES 256)", c, StringComparison.Ordinal);
            Assert.Contains("<dt>TPM</dt><dd>2.0</dd>", c, StringComparison.Ordinal);
            Assert.Contains("<dt>Secure Boot</dt>", c, StringComparison.Ordinal);
            Assert.DoesNotContain("os_volume", c, StringComparison.Ordinal);
        });
        Assert.Contains(cards, c => c.Contains("but not D:", StringComparison.Ordinal)); // some have a second drive without encryption
        Assert.Contains(cards, c => c.Contains("<dt>Intune compliance</dt><dd>Compliant</dd>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_cards_of_a_virtual_machine_its_host_and_a_device_without_protection()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await using var host = await StartAsync(p);
        await host.SetAsync(true, Topdesk);
        using var browser = host.Browser();
        var (vm, esx) = await p.QueryAsync(async db =>
        {
            var r = await db.Relations.AsNoTracking().Where(r => r.ParentDeviceId != null && db.Devices.Any(d => d.Id == r.ChildDeviceId && d.TopdeskReadAt != null)).OrderBy(r => r.ChildDeviceId).FirstAsync();
            return (await db.Devices.AsNoTracking().SingleAsync(d => d.Id == r.ChildDeviceId), await db.Devices.AsNoTracking().SingleAsync(d => d.Id == r.ParentDeviceId));
        });

        var (_, onVm) = await CardAsync(browser, await host.KeyAsync(vm.TopdeskAssetId));
        Assert.Contains("Runs on", onVm, StringComparison.Ordinal);
        Assert.Contains(esx.TopdeskName, onVm, StringComparison.OrdinalIgnoreCase);
        var (_, onHost) = await CardAsync(browser, await host.KeyAsync(esx.TopdeskAssetId));
        Assert.Contains("Virtual machines (", onHost, StringComparison.Ordinal);
        // By hostname, not by the name of the asset. Without a hostname from a source the one in TOPdesk, then the name.
        var hostname = (string)JsonNode.Parse(vm.MergedJson)![FieldKeys.Hostname]!["value"]!;
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == vm.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskName, "ASSET-4711")));
        async Task<string> OnHostAsync() => (await CardAsync(browser, await host.KeyAsync(esx.TopdeskAssetId))).Html;
        onHost = await OnHostAsync();
        Assert.Contains($"<li>{hostname}</li>", onHost, StringComparison.Ordinal);
        Assert.DoesNotContain("ASSET-4711", onHost, StringComparison.Ordinal);
        var field = DeviceValue.HostnameFields(await p.Services.GetRequiredService<SettingsStore>().MappingAsync())[0];
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == vm.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.MergedJson, "{}")
            .SetProperty(d => d.TopdeskFieldsJson, $$"""{"{{field}}":"from-topdesk"}""")));
        Assert.Contains("<li>from-topdesk</li>", await OnHostAsync(), StringComparison.Ordinal);
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == vm.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskFieldsJson, $$"""{"{{field}}":""}""")));
        Assert.Contains("<li>ASSET-4711</li>", await OnHostAsync(), StringComparison.Ordinal);
        // The same for the host on the card of the virtual machine.
        var hostsName = (string)JsonNode.Parse(esx.MergedJson)![FieldKeys.Hostname]!["value"]!;
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == esx.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.TopdeskName, "ASSET-0815")));
        async Task<string> OnVmAsync() => (await CardAsync(browser, await host.KeyAsync(vm.TopdeskAssetId))).Html;
        onVm = await OnVmAsync();
        Assert.Contains($"<dt>Host</dt><dd>{hostsName}</dd>", onVm, StringComparison.Ordinal);
        Assert.DoesNotContain("ASSET-0815", onVm, StringComparison.Ordinal);
        await p.QueryAsync(db => db.Devices.Where(d => d.Id == esx.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.MergedJson, "{}").SetProperty(d => d.TopdeskFieldsJson, "{}")));
        Assert.Contains("<dt>Host</dt><dd>ASSET-0815</dd>", await OnVmAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain("No security sensor", onHost, StringComparison.Ordinal); // a hypervisor has none
        Assert.DoesNotContain("No push agent", onHost, StringComparison.Ordinal);

        // A computer without its sensor, then without any source.
        var pc = await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && d.DeviceType == "Computer"
            && db.SourceRecords.Any(r => r.DeviceId == d.Id && r.Source == "CrowdStrike" && !r.IsDeleted && r.SupersededBy == null)
            && db.SourceRecords.Any(r => r.DeviceId == d.Id && r.Source == "Intune" && !r.IsDeleted && r.SupersededBy == null)).OrderBy(d => d.TopdeskName).FirstAsync());
        var key = await host.KeyAsync(pc.TopdeskAssetId);
        Assert.DoesNotContain("No security sensor", (await CardAsync(browser, key)).Html, StringComparison.Ordinal);
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == pc.Id && r.Source == "CrowdStrike").ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true)));
        Assert.Contains("No security sensor: not in CrowdStrike", (await CardAsync(browser, key)).Html, StringComparison.Ordinal);
        await p.QueryAsync(db => db.SourceRecords.Where(r => r.DeviceId == pc.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsDeleted, true)));
        var (_, orphan) = await CardAsync(browser, key);
        Assert.Contains("No source reports this device", orphan, StringComparison.Ordinal);
        Assert.DoesNotContain("No security sensor", orphan, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_physical_device_has_the_button_of_its_manufacturer()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await using var host = await StartAsync(p);
        await host.SetAsync(true, Topdesk);
        using var browser = host.Browser();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var devices = (await p.QueryAsync(db => db.Devices.AsNoTracking().Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived).OrderBy(d => d.TopdeskName).ToListAsync()))
            .Select(d => (d.TopdeskAssetId, d.DeviceClass, d.ServerType, Merged: JsonNode.Parse(d.MergedJson)!)).ToList();
        static string? Value(JsonNode merged, string key) => (string?)merged[key]?["value"];
        async Task<(string Asset, string Serial, string Card)> OfAsync(string manufacturer, int length)
        {
            var d = devices.First(d => Value(d.Merged, FieldKeys.Manufacturer) == manufacturer && Value(d.Merged, FieldKeys.Serial)?.Length == length);
            return (d.TopdeskAssetId, Value(d.Merged, FieldKeys.Serial)!, (await CardAsync(browser, await host.KeyAsync(d.TopdeskAssetId))).Html);
        }

        var dell = await OfAsync("Dell Inc.", 7);
        Assert.Contains($"href=\"https://www.dell.com/support/home/en-us/product-support/servicetag/{dell.Serial}\"", dell.Card, StringComparison.Ordinal);
        Assert.Contains(">Dell page</a>", dell.Card, StringComparison.Ordinal);
        // The demo data has one with the serial number of another manufacturer: Dell has no page for that.
        Assert.DoesNotContain("Dell page", (await OfAsync("Dell Inc.", 9)).Card, StringComparison.Ordinal);
        var lenovo = await OfAsync("LENOVO", 9);
        Assert.Contains($"href=\"https://pcsupport.lenovo.com/products/{lenovo.Serial.ToLowerInvariant()}\"", lenovo.Card, StringComparison.Ordinal);
        var hpe = await OfAsync("HPE", 10);
        Assert.Contains($"href=\"https://partsurfer.hpe.com/Search.aspx?SearchText={hpe.Serial}\"", hpe.Card, StringComparison.Ordinal);
        var hp = await OfAsync("HP", 10);
        Assert.DoesNotContain("HP page", hp.Card, StringComparison.Ordinal);

        // An own link and a changed address count at once, and no device is merged again for them.
        await p.QueryAsync(db => db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Dirty, false)));
        await settings.SetAsync(SettingKeys.SupportLinks, new SupportLinksConfig
        {
            Addresses = new() { ["dell"] = "https://dell.example/{serial}" },
            Own = [new("HP", "https://hp.example/?sn={serial}&m={model}"), new("VMware", "https://vmware.example/{serial}")],
        }, "test");
        Assert.False(await p.QueryAsync(db => db.Devices.AnyAsync(d => d.Dirty)));
        Assert.Contains($"href=\"https://dell.example/{dell.Serial}\"", (await CardAsync(browser, await host.KeyAsync(dell.Asset))).Html, StringComparison.Ordinal);
        hp = await OfAsync("HP", 10);
        Assert.Matches($"href=\"https://hp\\.example/\\?sn={hp.Serial}&m=HP%20EliteBook[^\" ]+\"[^>]*>HP page</a>", hp.Card);

        // A virtual machine has none, also with an own link for the name in its data.
        var vm = devices.First(d => d.ServerType == "Virtual" && Value(d.Merged, FieldKeys.Manufacturer)?.StartsWith("VMware", StringComparison.Ordinal) == true && Value(d.Merged, FieldKeys.Serial) is not null);
        Assert.DoesNotContain("VMware page", (await CardAsync(browser, await host.KeyAsync(vm.TopdeskAssetId))).Html, StringComparison.Ordinal);

        // The settings page counts physical devices and has one of each manufacturer to try the address with.
        var uses = await p.QueryAsync(db => ManufacturerUse.LoadAsync(db, CancellationToken.None));
        var physical = devices.Where(d => d.DeviceClass != "Virtual" && d.DeviceClass != "VdiPersistent" && d.ServerType != "Virtual").ToList();
        Assert.Equal(physical.Count(d => Value(d.Merged, FieldKeys.Manufacturer) is not null), uses.Sum(u => u.Devices));
        Assert.Equal(physical.Count(d => Value(d.Merged, FieldKeys.Manufacturer) == "HP"), Assert.Single(uses, u => u.Manufacturer == "HP").Devices);
        Assert.DoesNotContain(uses, u => u.Manufacturer.StartsWith("VMware", StringComparison.Ordinal));
        Assert.All(uses.Where(u => u.Manufacturer is "Dell Inc." or "LENOVO" or "HPE" or "Apple"), u => Assert.NotNull(SupportPages.Of(new(), u.Manufacturer, u.Model, u.Serial, u.Server)));
    }

    [Fact]
    public async Task A_device_card_lists_the_names_in_DNS()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await using var host = await StartAsync(p);
        await host.SetAsync(true, Topdesk);
        using var browser = host.Browser();
        var asset = await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskReadAt != null && !d.TopdeskArchived).OrderBy(d => d.TopdeskName).Select(d => d.TopdeskAssetId).FirstAsync());
        var key = await host.KeyAsync(asset);
        Assert.DoesNotContain("DNS names", (await CardAsync(browser, key)).Html, StringComparison.Ordinal);
        async Task<string> WithAsync(params DeviceDnsName[] names)
        {
            await p.QueryAsync(db => db.Devices.Where(d => d.TopdeskAssetId == asset).ExecuteUpdateAsync(s => s.SetProperty(d => d.DnsNamesJson, Json.Write(names))));
            return (await CardAsync(browser, key)).Html;
        }

        var few = await WithAsync(new("files.example.ch", DnsType.CNAME, "srv01.corp.example.ch", "example.ch", "ad"), new("<b>x</b>.example.ch", DnsType.A, "10.10.1.15", "example.ch", "ad"));
        Assert.Contains("<h2>DNS names</h2>", few, StringComparison.Ordinal);
        Assert.Contains("<li><span>files.example.ch</span> <span class=\"to\">→ srv01.corp.example.ch</span></li>", few, StringComparison.Ordinal);
        var raw = await browser.GetStringAsync($"/embed/asset?key={key}");
        Assert.Contains("&lt;b&gt;x&lt;/b&gt;.example.ch", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>x</b>", raw, StringComparison.Ordinal);
        // Those with an address first.
        Assert.True(few.IndexOf("→ 10.10.1.15<", StringComparison.Ordinal) < few.IndexOf("files.example.ch</span>", StringComparison.Ordinal));
        Assert.DoesNotContain(" more</p>", few, StringComparison.Ordinal);

        var many = await WithAsync([.. Enumerable.Range(10, 15).Select(n => new DeviceDnsName($"www{n}.example.ch", DnsType.CNAME, "srv01.corp.example.ch", "example.ch", "ad"))]);
        Assert.Contains("www21.example.ch", many, StringComparison.Ordinal);
        Assert.DoesNotContain("www22.example.ch", many, StringComparison.Ordinal);
        Assert.Contains("+ 3 more</p>", many, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_software_card_has_its_devices_the_weeks_and_the_other_versions()
    {
        await using var p = await Pipeline.CreateAsync(live: true);
        await p.RunAsync();
        await using var host = await StartAsync(p);
        await host.SetAsync(true, Topdesk);
        using var browser = host.Browser();
        var sw = await p.QueryAsync(async db =>
        {
            var v = await db.SoftwareVersions.AsNoTracking().Where(v => v.TopdeskAssetId != null && v.InstallCount > 0).OrderBy(v => v.Id).FirstAsync();
            var other = new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = v.ProductId, Version = "99.8.7", InstallCount = 7, CreatedAt = DateTimeOffset.UtcNow };
            db.SoftwareVersions.Add(other);
            db.SoftwareVersions.Add(new SoftwareVersionEntity { Id = Guid.CreateVersion7(), ProductId = v.ProductId, Version = "99.0.0-unused", InstallCount = 0, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            return (Version: v, Other: other);
        });
        var key = await host.KeyAsync(sw.Version.TopdeskAssetId!);

        await p.QueryAsync(async db =>
        {
            var last = await db.SoftwareTrends.MaxAsync(t => (DateOnly?)t.Week) ?? new DateOnly(2026, 12, 28);
            await db.SoftwareTrends.ExecuteDeleteAsync();
            db.SoftwareTrends.Add(new SoftwareTrendEntity { Week = last, VersionId = sw.Version.Id, Devices = 3 });
            return await db.SaveChangesAsync();
        });
        var (_, first) = await CardAsync(browser, key);
        Assert.Contains("installed on", first, StringComparison.Ordinal);
        Assert.Contains($"href=\"/software/{sw.Version.ProductId}?version={Uri.EscapeDataString(sw.Version.Version)}\"", first, StringComparison.Ordinal);
        Assert.Contains("99.8.7", first, StringComparison.Ordinal);
        Assert.DoesNotContain("99.0.0-unused", first, StringComparison.Ordinal);
        Assert.Contains("from the second week on", first, StringComparison.Ordinal);
        Assert.DoesNotContain("<svg", first, StringComparison.Ordinal);

        // Three weeks earlier it was counted too, two weeks earlier only others were, and one week earlier nothing was.
        await p.QueryAsync(async db =>
        {
            var last = await db.SoftwareTrends.MaxAsync(t => t.Week);
            db.SoftwareTrends.AddRange(
                new SoftwareTrendEntity { Week = last.AddDays(-21), VersionId = sw.Version.Id, Devices = 1 },
                new SoftwareTrendEntity { Week = last.AddDays(-14), VersionId = sw.Other.Id, Devices = 7 });
            return await db.SaveChangesAsync();
        });
        var (_, html) = await CardAsync(browser, key);
        Assert.Equal(2, html.Split("class=\"bar\"").Length - 1);
        Assert.Contains(": 1 device<", html, StringComparison.Ordinal);
        Assert.Contains(": 0 devices<", html, StringComparison.Ordinal);
        Assert.Contains(": not counted<", html, StringComparison.Ordinal);
        Assert.Contains(": 3 devices<", html, StringComparison.Ordinal);

        await p.QueryAsync(db => db.SoftwareProducts.Where(x => x.Id == sw.Version.ProductId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Excluded, true)));
        Assert.Equal(HttpStatusCode.NotFound, (await CardAsync(browser, key)).Status);
    }
}

/// <summary>What the card leaves out of the addresses of a device.</summary>
public sealed class AssetCardAddressTests
{
    [Fact]
    public void Addresses_are_listed_once_IPv4_first_and_without_those_nobody_can_reach()
    {
        string? Value(string key) => key switch
        {
            FieldKeys.IpAddress => "2001:db8::5",
            FieldKeys.PrivateIpAddresses => "10.0.0.5, 169.254.1.2;fe80::1 10.0.0.5/24, 127.0.0.1, not-an-address, 192.168.7.9",
            _ => null,
        };
        Assert.Equal(["10.0.0.5", "192.168.7.9", "2001:db8::5"], AssetCardService.Addresses(Value, []));
        Assert.Empty(AssetCardService.Addresses(_ => null, []));
    }
}

/// <summary>Encryption, TPM, Secure Boot and compliance in the words of the card.</summary>
public sealed class AssetCardSecurityTests
{
    private const string BitLockerOn = """{"os_volume":"on","method":"XtsAes256","protectors":["tpm"]}""";

    [Theory]
    [InlineData(BitLockerOn, null, null, "On (BitLocker, XTS-AES 256)")]
    [InlineData(BitLockerOn, "false", true, "On (BitLocker, XTS-AES 256)")]
    [InlineData("""{"os_volume":"on","method":"FileVault","protectors":[]}""", null, true, "On (FileVault)")]
    [InlineData("on", null, null, "On")]
    [InlineData("""{"os_volume":"off","method":"None","protectors":[]}""", "true", false, "Off")]
    [InlineData("""{"os_volume":"off","method":"FileVault","protectors":[]}""", null, false, "Off")]
    // Encrypted, but anybody can read the drive until the protection is on again.
    [InlineData("""{"os_volume":"off","method":"XtsAes128","protectors":["tpm"]}""", null, false, "BitLocker is suspended or not finished")]
    // LUKS on some drive, but not on the one with the operating system.
    [InlineData("""{"os_volume":"on","method":"LUKS","protectors":[]}""", null, false, "Off")]
    [InlineData(null, "true", null, "On")]
    [InlineData(null, "false", null, "Off")]
    [InlineData(null, null, false, "Off")]
    [InlineData("""{"os_volume":null}""", null, null, null)]
    [InlineData("{broken", null, null, null)]
    [InlineData(null, null, null, null)]
    public void Drive_encryption(string? agent, string? intune, bool? systemVolume, string? expected) =>
        Assert.Equal(expected, SecurityFacts.Encryption(agent, intune, systemVolume));

    [Theory]
    [InlineData("""{"present":true,"version":"2.0","enabled":true,"activated":true}""", "2.0")]
    [InlineData("""{"present":true,"version":"1.2","enabled":true,"activated":false}""", "1.2, switched off")]
    [InlineData("""{"present":true,"version":null,"enabled":true,"activated":true}""", "Yes")]
    [InlineData("""{"present":false,"version":null,"enabled":false,"activated":false}""", "None")]
    [InlineData("""{"version":"2.0"}""", null)]
    [InlineData("[]", null)]
    [InlineData(null, null)]
    public void Tpm(string? json, string? expected) => Assert.Equal(expected, SecurityFacts.Tpm(json));

    [Theory]
    [InlineData("enabled", "Windows", "On")]
    [InlineData("disabled", "linux", "Off")]
    [InlineData("unsupported", "windows", "Not available")]
    [InlineData("unsupported", "macos", null)]
    [InlineData(null, "windows", null)]
    public void Secure_Boot(string? value, string family, string? expected) => Assert.Equal(expected, SecurityFacts.SecureBoot(value, family));

    [Theory]
    [InlineData("""{"admin":"set","poweron":"not_set","method":"hp_wmi"}""", "Set", "Not set", "Set")]
    [InlineData("""{"admin":"set","poweron":"set"}""", "Set", "Set", "Set, also at power-on")]
    [InlineData("""{"admin":"not_set","poweron":"set"}""", "Not set", "Set", "Not set, only at power-on")]
    [InlineData("""{"admin":"not_set","poweron":"unknown"}""", "Not set", null, "Not set")]
    [InlineData("""{"admin":"certificate","poweron":"not_set"}""", "Certificate", "Not set", "Certificate")]
    [InlineData("""{"admin":"unknown","poweron":"set"}""", null, "Set", "Only at power-on")]
    // Nobody can say, which is not the same as none.
    [InlineData("""{"admin":"unknown","poweron":"unknown"}""", null, null, null)]
    [InlineData("""{"admin":"unknown","poweron":"not_set"}""", null, "Not set", null)]
    [InlineData("{broken", null, null, null)]
    [InlineData(null, null, null, null)]
    public void Bios_password(string? json, string? admin, string? powerOn, string? card)
    {
        Assert.Equal((admin, powerOn), (SecurityFacts.BiosPassword(json), SecurityFacts.PowerOnPassword(json)));
        var facts = SecurityFacts.Of(key => key == FieldKeys.BiosPassword ? json : null, []);
        Assert.Equal(card, facts.Select(f => f.Value).SingleOrDefault());
    }

    [Theory]
    [InlineData(BitLockerOn, null, null, "On", "BitLocker, XTS-AES 256")]
    [InlineData("""{"os_volume":"off","method":"XtsAes128","protectors":["tpm"]}""", null, false, "Suspended or not finished", null)]
    [InlineData("""{"os_volume":"on","method":"LUKS","protectors":[]}""", null, false, "Off", null)]
    [InlineData(null, "true", null, "On", null)]
    [InlineData(null, null, null, null, null)]
    public void Encryption_to_count_devices_by(string? agent, string? intune, bool? systemVolume, string? state, string? method) =>
        Assert.Equal((state, method), (SecurityFacts.EncryptionState(agent, intune, systemVolume), SecurityFacts.EncryptionMethod(agent, systemVolume)));

    [Theory]
    [InlineData("compliant", "Compliant")]
    [InlineData("noncompliant", "Not compliant")]
    [InlineData("inGracePeriod", "Not compliant, in the grace period")]
    [InlineData("unknown", null)]
    public void Compliance(string value, string? expected) => Assert.Equal(expected, SecurityFacts.Compliance(value));

    [Fact]
    public void Another_volume_without_encryption_is_named_and_a_device_without_any_of_it_has_no_facts()
    {
        List<Drive> drives = [new("Disk 0", Volumes: [new("C:", Encrypted: true)]), new("Disk 1", Volumes: [new("D:", Encrypted: false), new("E:", Encrypted: true), new("F:")])];
        var facts = SecurityFacts.Of(key => key == FieldKeys.BitLocker ? BitLockerOn : null, drives);
        Assert.Equal([("Drive encryption", "On (BitLocker, XTS-AES 256), but not D:")], facts);
        Assert.Empty(SecurityFacts.Of(_ => null, []));
    }
}
