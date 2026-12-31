using TopFeed.Host.Agent;
using TopFeed.Infrastructure.Persistence;
using TopFeed.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace TopFeed.Integration.Tests;

public sealed class AgentExtensionRulesTests
{
    private static AgentExtension Ext(string name = "risk", string platform = AgentExtensions.Windows, string script = "\"risk_score=1\"") =>
        new() { Name = name, Platform = platform, Script = script };

    [Theory]
    [InlineData("risk", true)]
    [InlineData("risk-score_2", true)]
    [InlineData("Risk", false)]
    [InlineData("-risk", false)]
    [InlineData("../etc", false)]
    [InlineData("risk.ps1", false)]
    [InlineData("", false)]
    public void Names_are_safe_file_names(string name, bool ok) => Assert.Equal(ok, AgentExtensions.ValidName(name));

    [Fact]
    public void Validation_catches_what_an_agent_could_not_run()
    {
        Assert.Empty(AgentExtensions.Validate(Ext()));
        Assert.NotEmpty(AgentExtensions.Validate(Ext(script: "  ")));
        Assert.NotEmpty(AgentExtensions.Validate(Ext(platform: "solaris")));
        Assert.NotEmpty(AgentExtensions.Validate(Ext(platform: AgentExtensions.Linux, script: "echo a=1")));   // no #!
        Assert.Empty(AgentExtensions.Validate(Ext(platform: AgentExtensions.Linux, script: "#!/bin/sh\necho a=1")));
        Assert.NotEmpty(AgentExtensions.Validate(Ext(script: new string('x', AgentExtensions.MaxScriptBytes + 1))));
        var some = Ext(); some.AllDevices = false;
        Assert.NotEmpty(AgentExtensions.Validate(some));                                                      // no host names
        Assert.NotEmpty(AgentExtensions.Validate(new AgentExtensionsConfig { Extensions = [Ext(), Ext()] })); // same name twice
    }

    [Fact]
    public void Extensions_apply_by_platform_and_host_name()
    {
        var win = Ext();
        var unix = Ext("kernel", AgentExtensions.Unix, "#!/bin/sh\necho kernel=1");
        var some = Ext("some"); some.AllDevices = false; some.Hostnames = ["PC-1", "nb-2.corp.example.ch"];
        var off = Ext("off"); off.Enabled = false;

        Assert.True(AgentExtensions.AppliesTo(win, "windows", "PC-9"));
        Assert.False(AgentExtensions.AppliesTo(win, "linux", "PC-9"));
        Assert.False(AgentExtensions.AppliesTo(win, null, "PC-9"));          // platform not reported (agent before 1.5)
        Assert.True(AgentExtensions.AppliesTo(unix, "linux", "srv"));
        Assert.True(AgentExtensions.AppliesTo(unix, "macos", "mac"));
        Assert.True(AgentExtensions.AppliesTo(some, "windows", "pc-1"));
        Assert.True(AgentExtensions.AppliesTo(some, "windows", "PC-1.corp.example.ch"));
        Assert.True(AgentExtensions.AppliesTo(some, "windows", "NB-2"));
        Assert.False(AgentExtensions.AppliesTo(some, "windows", "PC-10"));
        Assert.False(AgentExtensions.AppliesTo(off, "windows", "PC-1"));

        var manifest = AgentExtensions.Manifest([win, unix, some, off], "windows", "PC-1");
        Assert.Equal($"risk:{AgentExtensions.Sha256(win)};some:{AgentExtensions.Sha256(some)}", manifest);
        Assert.Equal("", AgentExtensions.Manifest([win], "linux", "srv"));
    }

    [Fact]
    public void Windows_scripts_get_a_bom_and_all_scripts_unix_line_ends()
    {
        var win = Ext(script: "\"a=ä\"\r\n");
        var bytes = AgentExtensions.Bytes(win);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), AgentExtensions.Sha256(win));
        var sh = AgentExtensions.Bytes(Ext("k", AgentExtensions.Linux, "#!/bin/sh\r\necho k=1\r\n"));
        Assert.Equal((byte)'#', sh[0]);
        Assert.DoesNotContain((byte)'\r', sh);
    }

    [Fact]
    public void Commands_and_scripts_carry_the_switches_only_when_asked()
    {
        var scripts = new AgentScripts(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        var off = TopFeed.Web.Agents.AgentCommands.OneLiners("https://topfeed.example.ch");
        Assert.DoesNotContain("ALLOW", off.Windows);
        Assert.DoesNotContain("--allow", off.Unix);
        Assert.DoesNotContain("COLLECT", off.Windows);
        Assert.DoesNotContain("--collect", off.Unix);
        var on = TopFeed.Web.Agents.AgentCommands.OneLiners("https://topfeed.example.ch", allowUpdate: true, allowExtensions: true, collectAccess: true);
        Assert.Contains("$env:TOPFEED_ALLOW_UPDATE='1'", on.Windows);
        Assert.Contains("$env:TOPFEED_ALLOW_EXTENSIONS='1'", on.Windows);
        Assert.Contains("$env:TOPFEED_COLLECT_ACCESS='1'", on.Windows);
        Assert.EndsWith("--allow-update --allow-extensions --collect-access", on.Unix);

        foreach (var platform in new[] { AgentPlatform.Windows, AgentPlatform.Unix })
        {
            var plain = scripts.Render(platform, "https://topfeed.example.ch", null);
            Assert.DoesNotContain(AgentScripts.AllowUpdatePlaceholder, plain);
            Assert.DoesNotContain(AgentScripts.AllowExtensionsPlaceholder, plain);
            Assert.DoesNotContain(AgentScripts.CollectAccessPlaceholder, plain);
            Assert.Contains(platform == AgentPlatform.Windows ? "$ConfiguredCollectAccess = ''" : "CONFIGURED_COLLECT_ACCESS=''", plain);
            var allowed = scripts.Render(platform, "https://topfeed.example.ch", null, allowUpdate: true, allowExtensions: true, collectAccess: true);
            Assert.Contains(platform == AgentPlatform.Windows ? "$ConfiguredCollectAccess = '1'" : "CONFIGURED_COLLECT_ACCESS='1'", allowed);
            Assert.Contains(platform == AgentPlatform.Windows ? "$ConfiguredAllowUpdate = '1'" : "CONFIGURED_ALLOW_UPDATE='1'", allowed);
            Assert.Contains(platform == AgentPlatform.Windows ? "$ConfiguredAllowExtensions = '1'" : "CONFIGURED_ALLOW_EXTENSIONS='1'", allowed);
        }
        Assert.True(AgentVersions.HasSwitches(AgentScripts.Version));
    }
}

[Collection("pipeline")]
public sealed class AgentExtensionCheckInTests
{
    private static async Task<(Guid Id, AgentEnrollmentService Svc)> EnrollAsync(Pipeline p, string host, string version = "1.5.0")
    {
        var svc = p.Services.GetRequiredService<AgentEnrollmentService>();
        var agentId = Guid.NewGuid();
        var r = await svc.EnrollAsync(new EnrollRequest(agentId, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), host, "SER-" + host, null, null, null, null, version), "enrollment key test", "10.0.0.5");
        Assert.Equal("approved", r.Status);
        return (await p.QueryAsync(db => db.AgentEnrollments.Where(e => e.AgentId == agentId.ToString()).Select(e => e.Id).SingleAsync()), svc);
    }

    [Fact]
    public async Task Only_devices_that_allow_it_get_extensions_and_updates()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        var risk = new AgentExtension { Name = "risk", Platform = AgentExtensions.Windows, Script = "\"risk_score=7\"" };
        var kernel = new AgentExtension { Name = "kernel", Platform = AgentExtensions.Unix, Script = "#!/bin/sh\necho kernel=1" };
        await settings.SetAsync(SettingKeys.AgentExtensions, new AgentExtensionsConfig { Extensions = [risk, kernel] }, "admin");
        await settings.SetAsync(SettingKeys.Agent, new AgentConfig { AutoUpdate = true }, "admin");

        var (id, svc) = await EnrollAsync(p, "PC-EXT");
        // Off by default: no extensions, no update.
        var a = await svc.CheckInAsync(id, new CheckInRequest("1.5.0", null, Platform: "windows"), "1.6.0");
        Assert.Null(a.Extensions);
        Assert.False(a.Update);
        Assert.Null(await svc.ExtensionForAsync(id, "risk"));
        var e = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(x => x.Id == id));
        Assert.Equal("windows", e.Platform);
        Assert.False(e.AllowsUpdate);
        Assert.False(e.AllowsExtensions);

        // Allowed: the Windows extension only, and the update.
        a = await svc.CheckInAsync(id, new CheckInRequest("1.5.0", null, Platform: "windows", AllowUpdate: true, AllowExtensions: true), "1.6.0");
        Assert.Equal($"risk:{AgentExtensions.Sha256(risk)}", a.Extensions);
        Assert.True(a.Update);
        Assert.Equal("risk", (await svc.ExtensionForAsync(id, "risk"))?.Name);
        Assert.Null(await svc.ExtensionForAsync(id, "kernel"));      // other platform
        Assert.Null(await svc.ExtensionForAsync(id, "../risk"));

        // An agent before 1.5 reports no switches: it keeps updating, but gets no extensions.
        a = await svc.CheckInAsync(id, new CheckInRequest("1.4.0", null, Platform: "windows", AllowUpdate: false, AllowExtensions: true), "1.6.0");
        Assert.Null(a.Extensions);
        Assert.True(a.Update);
        e = await p.QueryAsync(db => db.AgentEnrollments.SingleAsync(x => x.Id == id));
        Assert.Null(e.AllowsUpdate);
        Assert.Null(e.AllowsExtensions);
        Assert.Null(e.Platform);
    }

    [Fact]
    public async Task A_device_no_longer_approved_gets_no_extensions()
    {
        await using var p = await Pipeline.CreateAsync();
        var settings = p.Services.GetRequiredService<SettingsStore>();
        await settings.SetAsync(SettingKeys.AgentExtensions, new AgentExtensionsConfig
        {
            Extensions = [new AgentExtension { Name = "kernel", Platform = AgentExtensions.Linux, Script = "#!/bin/sh\necho kernel=1" }],
        }, "admin");
        var (id, svc) = await EnrollAsync(p, "SRV-EXT");
        var a = await svc.CheckInAsync(id, new CheckInRequest("1.5.0", null, Platform: "linux", AllowExtensions: true), "1.5.0");
        Assert.StartsWith("kernel:", a.Extensions);
        Assert.NotNull(await svc.ExtensionForAsync(id, "kernel"));
        Assert.True((await svc.RevokeAsync(id, "admin")).Ok);
        Assert.Null(await svc.ExtensionForAsync(id, "kernel"));
    }
}
