using System.Net;
using System.Xml.Linq;
using TopFeed.Core.Model;
using TopFeed.Infrastructure.Integrations;
using TopFeed.Infrastructure.Sources.VCenter;
using Microsoft.Extensions.Logging.Abstractions;

namespace TopFeed.Sources.Tests;

public class VCenterAdapterTests
{
    private static IntegrationConfig Config(params (string K, string V)[] extra) => new()
    {
        Id = "vc1", Type = IntegrationType.VCenter, Name = "vCenter 1",
        Settings = new Dictionary<string, string> { ["baseUrl"] = "https://vc.example.ch", ["username"] = "svc@vsphere.local" }
            .Where(s => extra.All(e => e.K != s.Key)).Concat(extra.Select(e => KeyValuePair.Create(e.K, e.V))).ToDictionary(),
        Secrets = new Dictionary<string, string> { ["password"] = "s3cret!" },
    };

    private const string VmInfo = """
        {
          "name": "srv-app01", "power_state": "POWERED_ON", "guest_OS": "WINDOWS_9_SERVER_64",
          "cpu": { "count": 4, "cores_per_socket": 2 }, "memory": { "size_MiB": 16384 },
          "identity": { "name": "srv-app01", "bios_uuid": "421A2B3C-4D5E-6F70-8192-A3B4C5D6E7F8", "instance_uuid": "50123456-789a-bcde-f012-3456789abcde" },
          "nics": { "4001": { "label": "Network adapter 2", "type": "E1000E", "mac_address": "00:50:56:aa:bb:cd", "backing": { "type": "STANDARD_PORTGROUP", "network": "network-9", "network_name": "Backup" } },
                    "4000": { "label": "Network adapter 1", "type": "VMXNET3", "mac_address": "00:50:56:aa:bb:cc", "mac_type": "ASSIGNED",
                              "backing": { "type": "DISTRIBUTED_PORTGROUP", "network": "dvportgroup-20" } } },
          "disks": { "16000": { "label": "Hard disk 3", "type": "SATA", "capacity": 10737418240 }, "2000": { "label": "Hard disk 1", "type": "SCSI", "capacity": 107374182400 },
                     "2001": { "label": "Hard disk 2", "type": "SCSI", "capacity": 53687091200 } }
        }
        """;

    private static FakeHandler Handler() => new FakeHandler()
        .Json("POST", "/api/session", "\"session-123\"")
        .Status("DELETE", "/api/session", HttpStatusCode.NoContent)
        .Json("GET", "/api/vcenter/cluster", """[{ "cluster": "domain-c8", "name": "cl-prod" }]""")
        .Json("GET", "/api/vcenter/host", """[{ "host": "host-10", "name": "esx-01.corp.example.ch", "connection_state": "CONNECTED", "power_state": "POWERED_ON" }]""")
        .Json("GET", "/api/vcenter/host?clusters=domain-c8", """[{ "host": "host-10", "name": "esx-01.corp.example.ch" }]""")
        .Json("GET", "/api/vcenter/vm?hosts=host-10", """
            [ { "vm": "vm-1", "name": "srv-app01", "power_state": "POWERED_ON" },
              { "vm": "vm-2", "name": "lx-off", "power_state": "POWERED_OFF" },
              { "vm": "vm-3", "name": "vCLS-1234", "power_state": "POWERED_ON" },
              { "vm": "vm-4", "name": "tpl-win", "power_state": "POWERED_OFF" },
              { "vm": "vm-5", "name": "no-tools", "power_state": "POWERED_ON" } ]
            """)
        .Json("GET", "/api/vcenter/vm/vm-1", VmInfo)
        .Json("GET", "/api/vcenter/vm/vm-1/guest/identity", """
            { "name": "WINDOWS_9_SERVER_64", "family": "WINDOWS", "host_name": "srv-app01.corp.example.ch", "ip_address": "10.10.1.10",
              "full_name": { "id": "x", "default_message": "Microsoft Windows Server 2022 (64-bit)", "args": [] } }
            """)
        .Json("GET", "/api/vcenter/vm/vm-1/guest/local-filesystem", """
            { "C:\\": { "capacity": 104857600000, "free_space": 26214400000, "filesystem": "NTFS", "mappings": [ { "disk": "2000" } ] },
              "D:\\": { "capacity": 50000000000, "free_space": 1000, "mappings": [ { "disk": "2001" }, { "disk": "16000" } ] },
              "E:\\": { "capacity": 1000, "free_space": 10 } }
            """)
        .Json("GET", "/api/vcenter/network", """[{ "network": "dvportgroup-20", "name": "VLAN 110 Servers", "type": "DISTRIBUTED_PORTGROUP" }]""")
        .Json("GET", "/api/vcenter/vm/vm-1/guest/networking/interfaces", """
            [ { "mac_address": "00:15:5d:00:00:01", "ip": { "ip_addresses": [ { "ip_address": "172.20.0.1", "prefix_length": 20, "state": "PREFERRED" } ] } },
              { "mac_address": "00:50:56:AA:BB:CC", "nic": "4000", "dns": { "ip_addresses": [ "10.10.0.10", "10.10.0.11", "fec0:0:0:ffff::1" ], "search_domains": [ "corp.example.ch" ] },
                "ip": { "dhcp": { "ipv4_enabled": false, "ipv6_enabled": true },
                        "ip_addresses": [ { "ip_address": "fe80::1", "prefix_length": 64 }, { "ip_address": "2001:db8::10", "prefix_length": 64 },
                                          { "ip_address": "10.10.1.9", "prefix_length": 24 }, { "ip_address": "10.10.1.10", "prefix_length": 24 } ] } } ]
            """)
        .Json("GET", "/api/vcenter/vm/vm-1/guest/networking/routes", """
            [ { "network": "0.0.0.0", "prefix_length": 0, "gateway_address": "10.10.1.1", "interface_index": 1 },
              { "network": "10.10.1.0", "prefix_length": 24, "interface_index": 1 }, { "network": "10.99.0.0", "prefix_length": 16, "gateway_address": "10.10.1.254", "interface_index": 1 } ]
            """)
        .Json("GET", "/api/vcenter/vm/vm-2", """
            { "name": "lx-off", "power_state": "POWERED_OFF", "guest_OS": "UBUNTU_64", "cpu": { "count": 2 }, "memory": { "size_MiB": 4096 },
              "identity": { "bios_uuid": "11111111-2222-3333-4444-555555555555", "instance_uuid": "66666666-7777-8888-9999-aaaaaaaaaaaa" }, "nics": {} }
            """)
        .Json("GET", "/api/vcenter/vm/vm-4", """
            { "name": "tpl-win", "power_state": "POWERED_OFF", "template": true,
              "identity": { "bios_uuid": "21111111-2222-3333-4444-555555555555", "instance_uuid": "76666666-7777-8888-9999-aaaaaaaaaaaa" } }
            """)
        .Json("GET", "/api/vcenter/vm/vm-5", """
            { "name": "no-tools", "power_state": "POWERED_ON", "guest_OS": "OTHER_LINUX_64", "cpu": { "count": 1 }, "memory": { "size_MiB": 1024 },
              "identity": { "bios_uuid": "31111111-2222-3333-4444-555555555555", "instance_uuid": "86666666-7777-8888-9999-aaaaaaaaaaaa" } }
            """)
        .Status("GET", "/api/vcenter/vm/vm-5/guest/identity", HttpStatusCode.ServiceUnavailable);

    [Fact]
    public async Task A_vm_with_a_windows_for_workstations_has_no_server_type()
    {
        var handler = Handler().Json("GET", "/api/vcenter/vm/vm-1", VmInfo.Replace("WINDOWS_9_SERVER_64", "WINDOWS_11_64"))
            .Json("GET", "/api/vcenter/vm/vm-1/guest/identity", """{ "host_name": "vdi-01", "full_name": { "default_message": "Microsoft Windows 11 (64-bit)" } }""");
        var result = await new VCenterAdapter(new FakeHttpClientFactory(handler), NullLogger<VCenterAdapter>.Instance).FetchAsync(Config(), CancellationToken.None);

        var client = result.Records.Single(r => r.Field(FieldKeys.Hostname) == "vdi-01");
        Assert.Equal(("true", null), (client.Field(FieldKeys.IsVirtual), client.Field(FieldKeys.ServerType)));
        Assert.All(result.Records.Where(r => r.ParentRecordId is not null && r != client), r => Assert.Equal("virtual", r.Field(FieldKeys.ServerType)));
    }

    [Fact]
    public async Task Fetch_maps_hosts_and_vms()
    {
        var handler = Handler();
        var adapter = new VCenterAdapter(new FakeHttpClientFactory(handler), NullLogger<VCenterAdapter>.Instance);

        var result = await adapter.FetchAsync(Config(), CancellationToken.None);

        Assert.True(result.IsComplete);
        Assert.Empty(result.Warnings);
        var host = Assert.Single(result.Records, r => r.ParentRecordId is null);
        Assert.Equal("host-10", host.RecordId);
        Assert.Equal("hypervisor", host.Field(FieldKeys.ServerRole));
        Assert.Equal("VMware ESXi", host.Field(FieldKeys.OsName));
        Assert.Equal("cl-prod", host.Field(FieldKeys.Cluster));

        var vms = result.Records.Where(r => r.ParentRecordId is not null).ToList();
        Assert.Equal(3, vms.Count); // vCLS excluded by default regex, template skipped

        var vm = vms.Single(v => v.RecordId == "50123456-789a-bcde-f012-3456789abcde");
        Assert.Equal(SourceKind.VCenter, vm.Source);
        Assert.Equal("vc1", vm.IntegrationId);
        Assert.Equal("host-10", vm.ParentRecordId);
        Assert.Equal("421a2b3c-4d5e-6f70-8192-a3b4c5d6e7f8", vm.Ids.SmbiosUuid);
        Assert.Equal(vm.RecordId, vm.Ids.VCenterVmInstanceUuid);
        Assert.Equal("srv-app01.corp.example.ch", vm.Ids.Hostname);
        Assert.Equal("VMware-42 1a 2b 3c 4d 5e 6f 70-81 92 a3 b4 c5 d6 e7 f8", vm.Ids.Serial);
        Assert.Equal("Microsoft Windows Server 2022 (64-bit)", vm.Field(FieldKeys.OsName));
        Assert.Equal("16384", vm.Field(FieldKeys.RamMb));
        Assert.Equal("4", vm.Field(FieldKeys.CpuCores));
        Assert.Equal("true", vm.Field(FieldKeys.IsVirtual));
        Assert.Equal("virtual", vm.Field(FieldKeys.ServerType));
        Assert.Equal("powered_on", vm.Field(FieldKeys.PowerState));
        Assert.Equal("esx-01.corp.example.ch", vm.Field(FieldKeys.HypervisorHost));
        Assert.Equal("cl-prod", vm.Field(FieldKeys.Cluster));
        Assert.NotNull(vm.LastSeen);
        // The adapters vCenter gave the VM, not the one of Hyper-V inside it: its address must not identify the VM.
        Assert.Equal(["Network adapter 1 (VMXNET3)", "Network adapter 2 (E1000E)"], vm.Adapters.Select(a => a.Description));
        var nic = vm.Adapters[0];
        Assert.Equal(AdapterType.Virtual, nic.Type);
        Assert.True(MacRejectReasonNone(nic));
        Assert.Equal(["10.10.1.10", "10.10.1.9", "2001:db8::10"], nic.IpAddresses!);
        Assert.Equal(["10.10.1.1"], nic.Gateways!);
        Assert.Equal(["10.10.0.10", "10.10.0.11"], nic.DnsServers!);
        Assert.False(nic.Dhcp);
        Assert.Equal(("VLAN 110 Servers", "Backup"), (nic.Network, vm.Adapters[1].Network));
        Assert.Null(vm.Adapters[1].IpAddresses); // not connected in the guest

        // Only C: is on one disk for sure; a volume over two disks, or on none vCenter knows, is on none of them.
        Assert.Equal([("Hard disk 1", 100L, 75), ("Hard disk 2", 50L, null), ("Hard disk 3", 10L, (int?)null)], vm.Drives!.Select(d => (d.Name, d.SizeGb!.Value, d.UsedPercent)));
        Assert.Equal("C:", Assert.Single(vm.Drives![0].Volumes!).Name);
        Assert.Null(vm.Drives[1].Volumes);
        Assert.Empty(vm.UnreadFields);

        var off = vms.Single(v => v.Field("vm_name") == "lx-off");
        Assert.Equal([SourceRecord.UnreadDriveVolumes, SourceRecord.UnreadAdapterDetails], off.UnreadFields);
        Assert.Null(off.LastSeen);
        Assert.Equal("powered_off", off.Field(FieldKeys.PowerState));
        Assert.Equal("UBUNTU_64", off.Field(FieldKeys.OsName));

        var noTools = vms.Single(v => v.Field("vm_name") == "no-tools");
        Assert.Null(noTools.Ids.Hostname);
        Assert.NotNull(noTools.LastSeen);

        // Session header used on every API call, session closed at the end.
        Assert.All(handler.Requests.Where(r => r.Method == HttpMethod.Get), r => Assert.Equal("session-123", r.Headers.GetValues("vmware-api-session-id").Single()));
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Delete);
    }

    private static bool MacRejectReasonNone(NetworkAdapter a) =>
        Core.Normalization.MacAddressNormalizer.CheckRecordSide(a, SourceKind.VCenter) == Core.Normalization.MacRejectReason.None;

    [Fact]
    public async Task Failed_vm_detail_marks_result_incomplete()
    {
        var handler = Handler().Status("GET", "/api/vcenter/vm/vm-2", HttpStatusCode.InternalServerError);
        var adapter = new VCenterAdapter(new FakeHttpClientFactory(handler), NullLogger<VCenterAdapter>.Instance);

        var result = await adapter.FetchAsync(Config(), CancellationToken.None);

        Assert.False(result.IsComplete);
        Assert.Contains(result.Warnings, w => w.Contains("vm-2"));
    }

    [Fact]
    public async Task Vm_is_read_also_when_its_file_systems_cannot_be()
    {
        var handler = Handler().Status("GET", "/api/vcenter/vm/vm-1/guest/local-filesystem", HttpStatusCode.Forbidden);
        var result = await new VCenterAdapter(new FakeHttpClientFactory(handler), NullLogger<VCenterAdapter>.Instance).FetchAsync(Config(), CancellationToken.None);
        Assert.True(result.IsComplete);
        var vm = result.Records.Single(r => r.Field("vm_name") == "srv-app01");
        Assert.Equal([SourceRecord.UnreadDriveVolumes], vm.UnreadFields);
        Assert.Equal(3, vm.Drives!.Count);
    }

    [Fact]
    public async Task Vm_is_read_also_when_its_network_cannot_be()
    {
        var handler = Handler().Status("GET", "/api/vcenter/vm/vm-1/guest/networking/interfaces", HttpStatusCode.Forbidden)
            .Status("GET", "/api/vcenter/network", HttpStatusCode.Forbidden);
        var result = await new VCenterAdapter(new FakeHttpClientFactory(handler), NullLogger<VCenterAdapter>.Instance).FetchAsync(Config(), CancellationToken.None);
        Assert.True(result.IsComplete);
        Assert.Empty(result.Warnings);
        var vm = result.Records.Single(r => r.Field("vm_name") == "srv-app01");
        Assert.Equal([SourceRecord.UnreadAdapterDetails], vm.UnreadFields);
        Assert.Equal(("00:50:56:aa:bb:cc", null, null), (vm.Adapters[0].Mac, vm.Adapters[0].IpAddresses, vm.Adapters[0].Network));
        Assert.Equal("Backup", vm.Adapters[1].Network);
    }

    [Fact]
    public async Task Login_failure_does_not_leak_password()
    {
        var handler = new FakeHandler().Status("POST", "/api/session", HttpStatusCode.Unauthorized);
        var adapter = new VCenterAdapter(new FakeHttpClientFactory(handler), NullLogger<VCenterAdapter>.Instance);

        var test = await adapter.TestAsync(Config(), CancellationToken.None);

        Assert.False(test.Ok);
        Assert.Contains("401", test.Message);
        Assert.DoesNotContain("s3cret", test.Message);
    }

    [Theory]
    [InlineData("svc-topfeed", true)]
    [InlineData("svc-topfeed@vsphere.local", false)]
    [InlineData("CORP\\svc-topfeed", false)]
    public async Task Refused_login_names_the_missing_domain(string user, bool hint)
    {
        var handler = new FakeHandler().Status("POST", "/api/session", HttpStatusCode.Unauthorized);
        var test = await new VCenterAdapter(new FakeHttpClientFactory(handler), NullLogger<VCenterAdapter>.Instance).TestAsync(Config(("username", user)), CancellationToken.None);
        Assert.Contains("refused the user name or password", test.Message);
        Assert.Equal(hint, test.Message.Contains("has no domain"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, """{ "error_type": "UNAUTHENTICATED", "messages": [ { "args": [], "default_message": "Unable to authenticate user", "id": "x" } ] }""", "vCenter says: Unable to authenticate user")]
    [InlineData(HttpStatusCode.Forbidden, """{ "error_type": "UNAUTHORIZED", "messages": [] }""", "vCenter says: UNAUTHORIZED")]
    [InlineData(HttpStatusCode.Unauthorized, "", "Propagate to children\".")]
    public async Task A_user_without_a_role_is_not_mistaken_for_a_wrong_password(HttpStatusCode status, string body, string ends)
    {
        var handler = Handler().Json("GET", "/api/vcenter/host", body, status);
        var test = await new VCenterAdapter(new FakeHttpClientFactory(handler), NullLogger<VCenterAdapter>.Instance).TestAsync(Config(), CancellationToken.None);
        Assert.False(test.Ok);
        Assert.Contains("accepted the user name and password", test.Message);
        Assert.Contains("Global Permissions", test.Message);
        Assert.EndsWith(ends, test.Message);
    }

    [Fact]
    public async Task Custom_exclude_regex_is_applied()
    {
        var adapter = new VCenterAdapter(new FakeHttpClientFactory(Handler()), NullLogger<VCenterAdapter>.Instance);
        var result = await adapter.FetchAsync(Config(("excludeVmNameRegex", "^lx-")), CancellationToken.None);
        Assert.DoesNotContain(result.Records, r => r.Field("vm_name") == "lx-off");
        Assert.Equal(3, result.Records.Count); // host + srv-app01 + no-tools; vCLS detail answers 404 (= gone)
    }

    private static string Soap(string body) => $"""<soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/"><soapenv:Body>{body}</soapenv:Body></soapenv:Envelope>""";

    /// <summary>The SOAP side of vCenter: vm-1 and vm-2 on a first page, vm-5 on a second one.</summary>
    private static FakeHandler WithNotes(FakeHandler handler, string objects, string nextObjects = "", bool fail = false) => handler.On("POST", "/sdk", r =>
    {
        var sent = r.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
        if (fail && sent.Contains("<RetrievePropertiesEx ")) return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("svc@vsphere.local") };
        var answer = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Soap(sent.Contains("<RetrieveServiceContent ") ? """<RetrieveServiceContentResponse xmlns="urn:vim25"><returnval><propertyCollector>propertyCollector</propertyCollector><sessionManager>SessionManager</sessionManager></returnval></RetrieveServiceContentResponse>"""
                : sent.Contains("<RetrievePropertiesEx ") ? $"""<RetrievePropertiesExResponse xmlns="urn:vim25"><returnval>{(nextObjects.Length > 0 ? "<token>1</token>" : "")}{objects}</returnval></RetrievePropertiesExResponse>"""
                : sent.Contains("<ContinueRetrievePropertiesEx ") ? $"""<ContinueRetrievePropertiesExResponse xmlns="urn:vim25"><returnval>{nextObjects}</returnval></ContinueRetrievePropertiesExResponse>""" : "")),
        };
        if (sent.Contains("<Login ")) answer.Headers.Add("Set-Cookie", "vmware_soap_session=\"abc\"; Path=/; HttpOnly");
        return answer;
    });

    private static string VmObject(string id, string? notes) =>
        $"""<objects><obj type="VirtualMachine">{id}</obj>{(notes is null ? "" : $"<propSet><name>config.annotation</name><val>{notes}</val></propSet>")}<propSet><name>name</name><val>x</val></propSet></objects>""";

    [Fact]
    public async Task Notes_of_virtual_machines_are_read_only_when_switched_on()
    {
        var off = WithNotes(Handler(), VmObject("vm-1", "File server"));
        var without = await new VCenterAdapter(new FakeHttpClientFactory(off), NullLogger<VCenterAdapter>.Instance).FetchAsync(Config(), CancellationToken.None);
        Assert.DoesNotContain(off.Requests, r => r.RequestUri!.AbsolutePath == "/sdk");
        Assert.All(without.Records, r => { Assert.Null(r.Field(FieldKeys.Description)); Assert.DoesNotContain(FieldKeys.Description, r.UnreadFields); });

        var on = WithNotes(Handler(), VmObject("vm-1", "File server &amp; print\nOwner: IT") + VmObject("vm-2", null), VmObject("vm-5", "Second page"));
        var result = await new VCenterAdapter(new FakeHttpClientFactory(on), NullLogger<VCenterAdapter>.Instance).FetchAsync(Config(("includeNotes", "true")), CancellationToken.None);
        SourceRecord Vm(string name) => result.Records.Single(r => r.Field(FieldKeys.VmName) == name);
        Assert.True(result.IsComplete);
        Assert.Equal("File server & print Owner: IT", Vm("srv-app01").Field(FieldKeys.Description));
        Assert.Equal("Second page", Vm("no-tools").Field(FieldKeys.Description));
        Assert.Null(Vm("lx-off").Field(FieldKeys.Description)); // read, and there are none: emptied notes go away
        Assert.All(result.Records, r => Assert.DoesNotContain(FieldKeys.Description, r.UnreadFields));
        var asked = Assert.Single(on.Bodies, b => b.Contains("<RetrievePropertiesEx "));
        Assert.Contains("""<propSet><type>VirtualMachine</type><pathSet>name</pathSet><pathSet>config.annotation</pathSet></propSet><objectSet><obj type="VirtualMachine">vm-1</obj></objectSet>""", asked);
        Assert.Contains("</objectSet><reportMissingObjectsInResults>true</reportMissingObjectsInResults></specSet>", asked);
        XDocument.Parse(asked);
        Assert.Single(on.Bodies, b => b.Contains("<Logout "));
    }

    [Fact]
    public async Task Notes_that_could_not_be_read_leave_the_stored_ones_and_the_result_complete()
    {
        // vm-1: the user may not read them. vm-5: not in the answer.
        const string Refused = """<objects><obj type="VirtualMachine">vm-1</obj><propSet><name>name</name><val>x</val></propSet><missingSet><path>config.annotation</path><fault/></missingSet></objects>""";
        var some = await new VCenterAdapter(new FakeHttpClientFactory(WithNotes(Handler(), Refused + VmObject("vm-2", "Off since May"))), NullLogger<VCenterAdapter>.Instance)
            .FetchAsync(Config(("includeNotes", "true")), CancellationToken.None);
        Assert.Equal(["no-tools", "srv-app01"], some.Records.Where(r => r.UnreadFields.Contains(FieldKeys.Description)).Select(r => r.Field(FieldKeys.VmName)).Order());
        Assert.Equal("Off since May", some.Records.Single(r => r.Field(FieldKeys.VmName) == "lx-off").Field(FieldKeys.Description));

        var none = await new VCenterAdapter(new FakeHttpClientFactory(WithNotes(Handler(), "", fail: true)), NullLogger<VCenterAdapter>.Instance)
            .FetchAsync(Config(("includeNotes", "true")), CancellationToken.None);
        Assert.True(none.IsComplete);
        Assert.Contains("HTTP 500", Assert.Single(none.Warnings, w => w.StartsWith("The notes of the virtual machines")));
        Assert.DoesNotContain(none.Warnings, w => w.Contains("svc@"));
        Assert.Equal(3, none.Records.Count(r => r.UnreadFields.Contains(FieldKeys.Description)));
    }

    [Theory]
    [InlineData("Veeam Backup: Job name: [Daily], Time: [28.12.2026 02:00:12], Backup host: [VBR01], Backup folder: [D:\\Backup]", null)]
    [InlineData("File server\nVeeam Backup: Job name: [Daily VMs], Time: [12/28/2026 2:00:12 AM], Backup host: [VBR01]\nOwner: [IT]", "File server Owner: [IT]")]
    [InlineData("Not in the Veeam Backup: too large", "Not in the Veeam Backup: too large")]
    public void The_time_of_the_last_backup_is_not_part_of_the_notes(string notes, string? expected) =>
        Assert.Equal(expected, VCenterMapper.WithNotes(new SourceRecord { Source = SourceKind.VCenter, RecordId = "x" }, true, notes).Field(FieldKeys.Description));

    [Fact]
    public void Soap_systemInfo_is_parsed()
    {
        var xml = XDocument.Parse("""
            <soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/"><soapenv:Body>
            <RetrievePropertiesExResponse xmlns="urn:vim25"><returnval><objects>
              <obj type="HostSystem">host-10</obj>
              <propSet><name>hardware.systemInfo</name><val xsi:type="HostSystemInfo" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
                <vendor>HPE</vendor><model>ProLiant DL380 Gen11</model><uuid>30393137-3536-5a43-3332-303130313032</uuid><serialNumber>CZ20101012</serialNumber>
              </val></propSet>
            </objects></returnval></RetrievePropertiesExResponse></soapenv:Body></soapenv:Envelope>
            """);
        var into = new Dictionary<string, HostHardware>();
        VCenterSoapHardware.Parse(xml, into);
        var hw = into["host-10"];
        Assert.Equal("HPE", hw.Vendor);
        Assert.Equal("CZ20101012", hw.Serial);
        Assert.Equal("ProLiant DL380 Gen11", hw.Model);
    }
}
