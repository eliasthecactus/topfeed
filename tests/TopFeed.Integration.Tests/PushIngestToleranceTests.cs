using System.Security.Cryptography;
using TopFeed.Infrastructure;
using TopFeed.Host.Jobs;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace TopFeed.Integration.Tests;

/// <summary>
/// Payloads reach <see cref="PushIngest"/> also without the checks of the HTTP endpoint (the queue, held inventory of an
/// approved request): lists that are null and null entries in lists must not stop it.
/// </summary>
[Collection("pipeline")]
public sealed class PushIngestToleranceTests
{
    private static string Payload(Guid agent, DateTimeOffset collectedAt, string hostname, string rest) =>
        $$"""{"schemaVersion":"1.0","agentId":"{{agent}}","collectedAt":"{{collectedAt:O}}","hostname":"{{hostname}}"{{rest}}}""";

    [Fact]
    public void Gateway_dns_servers_and_dhcp_of_an_adapter_are_kept()
    {
        // As the agents send it (snake_case, see Endpoints.IngestJson).
        var options = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true };
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var payload = System.Text.Json.JsonSerializer.Deserialize<PushPayload>($$"""
            {"schema_version":"1.0","agent_id":"{{Guid.NewGuid()}}","collected_at":"{{at:O}}","hostname":"NET-01",
             "network_adapters":[{"mac":"84:2F:57:02:A6:F7","type":"wifi","ips":["192.168.1.226"],"gateways":["192.168.1.1"," "],
                                  "dns_servers":["192.168.1.1","192.168.1.1","8.8.8.8"],"dhcp":true},
                                 {"mac":"84:2F:57:02:A6:F8","type":"ethernet"}]}
            """, options)!;
        Assert.Empty(PushIngest.Validate(payload));
        var adapters = PushIngest.ToRecord(payload, at).Adapters;
        Assert.Equal(["192.168.1.1"], adapters[0].Gateways);
        Assert.Equal(["192.168.1.1", "8.8.8.8"], adapters[0].DnsServers);
        Assert.True(adapters[0].Dhcp);
        Assert.Null(adapters[1].Gateways);
        Assert.Null(adapters[1].Dhcp);

        var tooLong = payload with { NetworkAdapters = [payload.NetworkAdapters![0] with { DnsServers = [new string('1', 65)] }] };
        Assert.Contains("NetworkAdapters[0].DnsServers[0]", PushIngest.Validate(tooLong).Keys);
    }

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
    }

    /// <summary>Over HTTP, as an agent sends it: a tunnel adapter with a long address costs neither the inventory nor the other adapters.</summary>
    [Fact]
    public async Task An_adapter_whose_address_is_no_MAC_address_does_not_refuse_the_inventory()
    {
        await using var p = await Pipeline.CreateAsync();
        string connection;
        await using (var db = await p.DbFactory.CreateDbContextAsync()) connection = db.Database.GetConnectionString()!;
        await using var host = new Host(connection);
        using var client = host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var (agent, secret) = (Guid.NewGuid(), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        async Task<HttpResponseMessage> PostAsync(string path, string json)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Agent-Id", agent.ToString());
            request.Headers.Add("X-Agent-Secret", secret);
            return await client.SendAsync(request);
        }
        var enrolled = await PostAsync("/api/v1/agent/enroll", $$"""{"agent_id":"{{agent}}","secret":"{{secret}}","hostname":"DA-01","serial_number":"DA01SERIAL"}""");
        Assert.True(enrolled.IsSuccessStatusCode, await enrolled.Content.ReadAsStringAsync());
        string Inventory(string adapter) => $$"""
            {"schema_version":"1.0","agent_id":"{{agent}}","collected_at":"{{DateTimeOffset.UtcNow:O}}","hostname":"DA-01","serial_number":"DA01SERIAL",
             "network_adapters":[{"mac":"84:2F:57:02:A6:F7","type":"wifi","ips":["192.168.1.226"]},{{adapter}}]}
            """;

        // Other limits still refuse, with the reason on the approvals page.
        var bad = await PostAsync("/api/v1/ingest/device", Inventory($$"""{"mac":"84:2F:57:02:A6:F8","ips":["{{new string('1', 65)}}"]}"""));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("Ips[0]", (await p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().SingleAsync(e => e.AgentId == agent.ToString()))).LastRefusal);

        var tunnel = string.Join(':', Enumerable.Repeat("00", 16));
        var ok = await PostAsync("/api/v1/ingest/device", Inventory($$"""{"mac":"{{tunnel}}","type":"ethernet","description":"Teredo Tunneling Pseudo-Interface"},{"mac":null}"""));
        Assert.Equal(System.Net.HttpStatusCode.Accepted, ok.StatusCode);
        var request = await p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().SingleAsync(e => e.AgentId == agent.ToString()));
        Assert.Null(request.LastRefusal);
        Assert.NotNull(request.PendingPayloadJson);
        Assert.Contains("84:2F:57:02:A6:F7", request.PendingPayloadJson);
        Assert.DoesNotContain(tunnel, request.PendingPayloadJson);
    }

    [Fact]
    public void A_text_Windows_PowerShell_wrote_as_an_object_is_read_as_its_value()
    {
        // Agent 1.5.5 on Windows PowerShell 5.1: the Intune ID taken out of the registry with -ExpandProperty.
        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true,
            Converters = { new AgentTextConverter() },
        };
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        var payload = System.Text.Json.JsonSerializer.Deserialize<PushPayload>($$$"""
            {"schema_version":"1.0","agent_id":"{{{Guid.NewGuid()}}}","collected_at":"{{{at:O}}}","hostname":"PS51-01",
             "identity":{"intune_device_id":{"value":"6f9e0c2a-1111-4c4c-8888-0123456789ab","PSPath":"Microsoft.PowerShell.Core\\Registry::HKEY_LOCAL_MACHINE\\SOFTWARE\\Microsoft\\Enrollments\\{X}","PSChildName":"{X}"},
                         "entra_device_id":"abc","falcon_aid":null}}
            """, options)!;
        Assert.Equal("6f9e0c2a-1111-4c4c-8888-0123456789ab", payload.Identity!.IntuneDeviceId);
        Assert.Equal("abc", payload.Identity.EntraDeviceId);
        Assert.Null(payload.Identity.FalconAid);
        Assert.Empty(PushIngest.Validate(payload));
        // Another object or a list where text belongs: no value, the rest of the inventory still counts.
        var odd = System.Text.Json.JsonSerializer.Deserialize<PushPayload>(
            """{"hostname":"PS51-02","model":{"Major":10,"Minor":0},"manufacturer":["a","b"],"os":{"name":{"value":{"x":1}},"build":"26100"}}""", options)!;
        Assert.Equal("PS51-02", odd.Hostname);
        Assert.Null(odd.Model);
        Assert.Null(odd.Manufacturer);
        Assert.Null(odd.Os!.Name);
        Assert.Equal("26100", odd.Os.Build);
    }

    [Fact]
    public async Task NUL_characters_in_agent_texts_are_left_out()
    {
        // As the endpoints read a body. Firmware pads some texts with NULs, which PostgreSQL does not take.
        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true,
            Converters = { new AgentTextConverter() },
        };
        var agentId = Guid.NewGuid();
        var secret = new string('s', 40);
        var enrol = System.Text.Json.JsonSerializer.Deserialize<EnrollRequest>($$"""
            {"agent_id":"{{agentId}}","secret":"{{secret}}","hostname":"PC-NUL\u0000","serial_number":"SERNUL01\u0000\u0000","model":{"value":"Box\u0000 9"} }
            """, options)!;
        var payload = System.Text.Json.JsonSerializer.Deserialize<PushPayload>($$"""
            {"agent_id":"{{agentId}}","collected_at":"{{DateTimeOffset.UtcNow:O}}","hostname":"PC-NUL\u0000","serial_number":"SERNUL01\u0000\u0000","model":"Box\u0000 9","os":{"name":"Windows 11 Pro\u0000"} }
            """, options)!;
        await using var p = await Pipeline.CreateAsync();
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        Assert.Equal("pending", (await svc.EnrollAsync(enrol, null, "192.0.2.1")).Status);
        var id = await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.Hostname == "PC-NUL").Select(e => e.Id).SingleAsync());
        await svc.HoldPayloadAsync(id, payload);
        await svc.RefusedAsync(id, "CustomValues.a\0b: the name is not valid"); // names the agent chose are quoted as they are

        var kept = await p.QueryAsync(db => db.AgentEnrollments.AsNoTracking().SingleAsync(e => e.Id == id));
        Assert.Equal(("SERNUL01", "Box 9", "Windows 11 Pro"), (kept.Serial, kept.Model, kept.OsName));
        Assert.Equal("CustomValues.ab: the name is not valid", kept.LastRefusal);
    }

    [Fact]
    public void Null_lists_count_as_empty_and_null_entries_are_skipped()
    {
        var agent = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);

        var bare = Json.Read<PushPayload>(Payload(agent, at, "TOL-01", ""","networkAdapters":null,"software":null,"hardware":{"disks":null},"customValues":null"""));
        Assert.Null(bare.NetworkAdapters);
        Assert.Empty(PushIngest.Validate(bare));
        var record = PushIngest.ToRecord(bare, at);
        Assert.Empty(record.Adapters);
        Assert.Null(record.Software);
        Assert.Equal("TOL-01", record.Ids.Hostname);

        var holes = Json.Read<PushPayload>(Payload(agent, at, "TOL-02", """
            ,"hardware":{"ramMb":8192,"disks":[null,{"sizeGb":256},null,{"sizeGb":512}]}
            ,"networkAdapters":[null,{"mac":"AA:BB:CC:00:11:22","ips":[null,"10.1.2.3"]},{"mac":null}]
            ,"softwareInventoryComplete":true,"software":[null,{"name":"Contoso Planner","version":"3.1"},{"name":null}]
            """));
        // The HTTP endpoint still refuses such a payload; Validate reports it without failing.
        Assert.Contains("NetworkAdapters[0]", PushIngest.Validate(holes).Keys);
        Assert.Contains("Software[0]", PushIngest.Validate(holes).Keys);
        record = PushIngest.ToRecord(holes, at);
        Assert.Equal("768", record.Field(TopFeed.Core.Model.FieldKeys.DiskTotalGb));
        Assert.Equal("10.1.2.3", record.Field(TopFeed.Core.Model.FieldKeys.IpAddress));
        var adapter = Assert.Single(record.Adapters);
        Assert.Equal("AA:BB:CC:00:11:22", adapter.Mac);
        Assert.Equal("Contoso Planner", Assert.Single(record.Software!.Items).Name);
    }

    [Fact]
    public async Task A_queued_payload_that_cannot_become_a_record_fails_alone()
    {
        await using var p = await Pipeline.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        Guid tolerant = Guid.NewGuid(), nothing = Guid.NewGuid(), broken = Guid.NewGuid(), good = Guid.NewGuid();
        var rows = new (Guid Agent, string Json)[]
        {
            (nothing, "null"),
            (broken, """{"schemaVersion":"1.0","agentId":"not-a-guid"}"""),
            (tolerant, Payload(tolerant, now.AddMinutes(-5), "TOL-QUEUE-01", ""","networkAdapters":null,"hardware":{"disks":[null]},"software":[null]""")),
            (good, Payload(good, now.AddMinutes(-5), "TOL-QUEUE-02", ""","networkAdapters":[{"mac":"AA:BB:CC:00:11:33"}]""")),
        };
        await p.QueryAsync(db =>
        {
            var i = 0;
            foreach (var (agent, json) in rows)
                db.IngestQueue.Add(new IngestQueueEntity
                {
                    Id = Guid.CreateVersion7(), AgentId = agent.ToString(), CollectedAt = now.AddMinutes(-5), ReceivedAt = now.AddMinutes(-4).AddSeconds(i++),
                    PayloadJson = json,
                });
            return db.SaveChangesAsync();
        });

        await p.RunAsync();

        var queue = await p.QueryAsync(db => db.IngestQueue.AsNoTracking().ToDictionaryAsync(q => q.AgentId, q => q));
        Assert.Equal("failed", queue[nothing.ToString()].Status);
        Assert.Equal("failed", queue[broken.ToString()].Status);
        Assert.False(string.IsNullOrEmpty(queue[broken.ToString()].LastError));
        Assert.Equal("done", queue[tolerant.ToString()].Status);
        Assert.Equal("done", queue[good.ToString()].Status);
        var stored = await p.QueryAsync(db => db.SourceRecords.AsNoTracking().Where(r => r.IntegrationId == PushIngest.IntegrationId).Select(r => r.RecordId).ToListAsync());
        Assert.Contains(tolerant.ToString(), stored);
        Assert.Contains(good.ToString(), stored);
        Assert.DoesNotContain(nothing.ToString(), stored);
        Assert.DoesNotContain(broken.ToString(), stored);
    }
}

/// <summary>Small follow-ups of the external review outside the queue.</summary>
[Collection("pipeline")]
public sealed class ExternalReviewLeftoverTests
{
    [Fact]
    public async Task Instances_creating_the_signing_key_together_use_the_same_one()
    {
        await using var p = await Pipeline.CreateAsync();
        var factory = p.Services.GetRequiredService<IDbContextFactory<TopFeedDbContext>>();
        var protector = p.Services.GetRequiredService<SecretProtector>();
        for (var round = 0; round < 3; round++)
        {
            var instances = Enumerable.Range(0, 4).Select(_ => new AgentSigning(factory, protector)).ToList();
            var keys = await Task.WhenAll(instances.Select(i => Task.Run(() => i.CurrentAsync())));
            Assert.Single(keys.Select(k => k.Id).Distinct());
            var stored = await p.QueryAsync(db => db.Settings.AsNoTracking().SingleAsync(s => s.Key == AgentSigning.SettingKey));
            Assert.Equal(keys[0].Id, Assert.Single(Json.Read<AgentSigningState>(stored.ValueJson).Keys).Id);
            await p.QueryAsync(db => db.Settings.Where(s => s.Key == AgentSigning.SettingKey).ExecuteDeleteAsync());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Creating_an_asset_says_whether_TOPdesk_was_written(bool live)
    {
        await using var p = await Pipeline.CreateAsync(live);
        await p.RunAsync();
        var mapping = await p.Services.GetRequiredService<SettingsStore>().MappingAsync();
        var computer = mapping.Template("computer")!;
        var cluster = await p.QueryAsync(db => db.UnknownClusters.AsNoTracking().FirstAsync(c => !c.Resolved));
        var before = p.Topdesk.Writes.Count(w => w.Kind == "create");

        var result = await p.Resolution.CreateAssetForClusterAsync(cluster.Id, computer.Key, "NEW-EXEC-01",
            new Dictionary<string, string?> { ["serial"] = "SER-EXEC-01" }, "test");

        Assert.True(result.Ok, result.Message);
        Assert.Equal(live, result.Executed);
        Assert.Equal(before + (live ? 1 : 0), p.Topdesk.Writes.Count(w => w.Kind == "create"));

        var missing = await p.Resolution.CreateAssetForClusterAsync(Guid.NewGuid(), computer.Key, "NEW-EXEC-02", new Dictionary<string, string?>(), "test");
        Assert.False(missing.Ok);
        Assert.False(missing.Executed);
    }
}
