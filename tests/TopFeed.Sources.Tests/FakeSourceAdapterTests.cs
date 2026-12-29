using TopFeed.Core.Model;
using TopFeed.Core.Normalization;
using TopFeed.Infrastructure.Fake;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources;
using TopFeed.Infrastructure.Sources.Fake;
using TopFeed.Infrastructure.Sources.Splashtop;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Sources.Tests;

public class FakeSourceAdapterTests
{
    private static readonly FakeFleet Fleet = FakeFleet.Create(seed: 42, clients: 120, now: new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

    private static IReadOnlyList<SourceRecord> Records(IntegrationType t) => FakeSourceAdapter.Records(Fleet, t, t.ToString());

    [Fact]
    public void Presence_flags_are_respected()
    {
        Assert.Equal(Fleet.Devices.Count(d => d.InAd), Records(IntegrationType.ActiveDirectory).Count);
        Assert.Equal(Fleet.Devices.Count(d => d.InIntune), Records(IntegrationType.Intune).Count);
        Assert.Equal(Fleet.Devices.Count(d => d.InFalcon), Records(IntegrationType.CrowdStrike).Count);
        Assert.Equal(Fleet.Devices.Count(d => d.InSplashtop), Records(IntegrationType.Splashtop).Count);
        Assert.Equal(Fleet.Devices.Count(d => d.InVCenter), Records(IntegrationType.VCenter).Count);
        Assert.Equal(Fleet.Devices.Count(d => d.HasAgent), FakeSourceAdapter.PushRecords(Fleet).Count);
        Assert.DoesNotContain(Records(IntegrationType.ActiveDirectory), r => r.RecordId == Fleet.Devices[6].DirectoryId);
    }

    [Fact]
    public void Ad_has_no_hardware_ids_and_reports_disabled_accounts()
    {
        var ad = Records(IntegrationType.ActiveDirectory);
        Assert.All(ad, r => { Assert.Null(r.Ids.Serial); Assert.Empty(r.Adapters); Assert.Equal(r.RecordId, r.Ids.AdObjectGuid); });
        var ghost = ad.Single(r => r.RecordId == Fleet.Devices[5].DirectoryId);
        Assert.NotNull(ghost.Disabled);
        Assert.Equal(Fleet.Devices.Count(d => d.InAd && d.AdDisabled), ad.Count(r => r.Disabled is not null));
    }

    [Fact]
    public void Intune_hides_serial_of_personal_devices_and_has_the_wifi_adapter()
    {
        var intune = Records(IntegrationType.Intune);
        var personal = Assert.Single(intune, r => r.Ownership == Ownership.Personal);
        Assert.Null(personal.Ids.Serial);
        var notebook = intune.First(r => r.Adapters.Count > 0);
        Assert.All(notebook.Adapters, a => Assert.Equal(AdapterType.Wifi, a.Type));
        Assert.All(notebook.Adapters, a => Assert.False(MacAddressNormalizer.CanSeedIndex(a, SourceKind.Intune)));
    }

    [Fact]
    public void Falcon_has_one_unclassified_mac_and_splashtop_only_hostname_and_os()
    {
        Assert.All(Records(IntegrationType.CrowdStrike), r => Assert.True(r.Adapters.Count <= 1 && r.Adapters.All(a => a.Type == AdapterType.Unknown)));
        Assert.All(Records(IntegrationType.Splashtop), r =>
        {
            Assert.Equal(new[] { FieldKeys.Hostname, FieldKeys.OsName }.Order(), r.Fields.Keys.Order());
            Assert.Null(r.Ids.Serial);
            Assert.Empty(r.Adapters);
        });
    }

    [Fact]
    public void VCenter_has_hosts_without_parent_and_vms_pointing_at_host_records()
    {
        var vc = Records(IntegrationType.VCenter);
        var hosts = vc.Where(r => r.ParentRecordId is null).ToList();
        Assert.Equal(3, hosts.Count);
        Assert.All(hosts, h => Assert.Equal("hypervisor", h.Field(FieldKeys.ServerRole)));
        var vms = vc.Where(r => r.ParentRecordId is not null).ToList();
        Assert.Equal(19, vms.Count);
        // One without VMware Tools: a name in vCenter, but no hostname and no network adapter.
        var noTools = Assert.Single(vms, v => v.Ids.Hostname is null);
        Assert.Equal("Appliance (old)", noTools.Field(FieldKeys.VmName));
        Assert.NotNull(noTools.Ids.Serial);
        Assert.Empty(noTools.Adapters);
        Assert.All(vms, v =>
        {
            Assert.Contains(hosts, h => h.RecordId == v.ParentRecordId);
            Assert.Equal(v.RecordId, v.Ids.VCenterVmInstanceUuid);
            Assert.NotNull(v.Ids.SmbiosUuid);
            Assert.Equal("true", v.Field(FieldKeys.IsVirtual));
        });
    }

    [Fact]
    public void Push_records_carry_cross_ids_classified_adapters_and_complete_software()
    {
        var push = FakeSourceAdapter.PushRecords(Fleet);
        Assert.All(push, p =>
        {
            Assert.Equal(SourceKind.PushAgent, p.Source);
            Assert.Equal(p.RecordId, p.Ids.AgentId);
            Assert.True(p.Software!.IsComplete);
        });
        var client = push.First(p => p.Field(FieldKeys.ChassisType) == "notebook");
        var device = Fleet.Devices.Single(d => d.AgentId == client.RecordId);
        Assert.Equal(device.DirectoryId, client.Ids.AdObjectGuid);
        Assert.Equal(device.DirectoryId, client.Ids.EntraDeviceId);
        Assert.Equal(device.IntuneId, client.Ids.IntuneDeviceId);
        Assert.Equal(device.FalconAid, client.Ids.FalconAid);
        Assert.Contains(client.Adapters, a => MacAddressNormalizer.CanSeedIndex(a, SourceKind.PushAgent));
    }

    [Fact]
    public async Task Factory_returns_fake_adapter_when_UseFake_and_real_one_otherwise()
    {
        var services = new ServiceCollection().AddTopFeedSources().BuildServiceProvider();
        var factory = services.GetRequiredService<ISourceAdapterFactory>();

        var fake = factory.Get(new IntegrationConfig { Id = "x", Type = IntegrationType.Splashtop, Name = "x", UseFake = true });
        Assert.IsType<FakeSourceAdapter>(fake);
        Assert.True((await fake.FetchAsync(new IntegrationConfig { Id = "x", Type = IntegrationType.Splashtop, Name = "x" }, CancellationToken.None)).IsComplete);

        Assert.IsType<SplashtopAdapter>(factory.Get(new IntegrationConfig { Id = "y", Type = IntegrationType.Splashtop, Name = "y" }));
        foreach (var t in new[] { IntegrationType.ActiveDirectory, IntegrationType.Intune, IntegrationType.CrowdStrike, IntegrationType.Splashtop, IntegrationType.VCenter, IntegrationType.Azure })
        {
            var settings = factory.SettingsFor(t);
            Assert.NotEmpty(settings);
        }
        Assert.Contains(factory.SettingsFor(IntegrationType.VCenter), s => s.Key == "password" && s.IsSecret);
        Assert.Contains(factory.SettingsFor(IntegrationType.Intune), s => s.Key == "clientSecret" && s.IsSecret);
    }
}
