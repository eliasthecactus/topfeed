using System.Text.RegularExpressions;

namespace TopFeed.Integration.Tests;

public sealed class AgentScriptSyntaxTests
{
    private static string WindowsAgent()
    {
        using var stream = typeof(TopFeed.Host.Agent.AgentScripts).Assembly.GetManifestResourceStream("TopFeed.Agent.topfeed-agent.ps1")!;
        return new StreamReader(stream).ReadToEnd();
    }

    [Fact]
    public void No_method_call_gets_an_operator_with_a_comma_as_its_argument()
    {
        // In [Type]::Method($x -replace 'a', 'b') PowerShell splits at the comma: two arguments. That broke reading the
        // saved credential on Windows ("Cannot find an overload for FromBase64String and the argument count: 2"),
        // so every run registered again. Such an expression needs its own parentheses.
        var bad = Regex.Matches(WindowsAgent(), @"::\w+\(\s*\$[\w.]+\s+-(replace|split|join|f)\s+'[^']*'\s*,")
            .Select(m => m.Value).ToList();
        Assert.Empty(bad);
    }

    [Fact]
    public void The_update_passes_no_switch_with_a_value_to_the_new_script()
    {
        // powershell.exe 5.1 passes "$false" after -File as text, which a switch does not take: the new script stopped
        // before its first line and every update from 1.5 to 1.6.2 failed on devices without -AllowExtensions.
        var bad = Regex.Matches(WindowsAgent(), @"\$argList\s*\+=\s*'-\w+:\$(true|false)'").Select(m => m.Value).ToList();
        Assert.Empty(bad);
        Assert.Contains("$env:TOPFEED_ALLOW_EXTENSIONS = if ($AllowExtensions)", WindowsAgent());
        Assert.Contains("$env:TOPFEED_COLLECT_ACCESS = if ($CollectAccess)", WindowsAgent());
    }

    private static string UnixAgent()
    {
        using var stream = typeof(TopFeed.Host.Agent.AgentScripts).Assembly.GetManifestResourceStream("TopFeed.Agent.topfeed-agent.sh")!;
        return new StreamReader(stream).ReadToEnd();
    }

    [Fact]
    public void Both_agents_have_the_same_version_and_ask_before_they_collect_accounts()
    {
        var (ps, sh) = (WindowsAgent(), UnixAgent());
        Assert.Equal(TopFeed.Host.Agent.AgentScripts.Version, Regex.Match(ps, @"\$AgentVersion = '([0-9.]+)'").Groups[1].Value);
        Assert.Equal(TopFeed.Host.Agent.AgentScripts.Version, Regex.Match(sh, "AGENT_VERSION=\"([0-9.]+)\"").Groups[1].Value);
        Assert.True(TopFeed.Infrastructure.Sync.AgentVersions.HasAccess(TopFeed.Host.Agent.AgentScripts.Version));
        // Off unless the device allows it, and not while TopFeed's answer says no.
        Assert.Contains("if ($CollectAccess -and $script:AccessWanted -ne $false) { $payload.access = Get-AccessInfo }", ps);
        Assert.Contains("[ \"$COLLECT_ACCESS\" = 1 ] && [ \"$ACCESS_WANTED\" != false ] && ACCESS_JSON=\"$(access_json)\"", sh);
        Assert.Contains("collect_access = [bool]$CollectAccess", ps);
        Assert.Contains("\"collect_access\":%s", sh);
        // Of an SSH key the agents compute the fingerprint (the Unix agent with ssh-keygen -l), it is all they send.
        Assert.Contains("ssh-keygen -l -E sha256", sh);
        Assert.Contains("SHA256:", ps);
    }

    [Fact]
    public void Both_agents_report_a_change_of_the_software_between_two_reports()
    {
        // What they do is checked in tests/agent-windows-functions.ps1 and tests/agent-unix-changes.sh.
        Assert.True(TopFeed.Infrastructure.Sync.AgentVersions.ReportsChanges(TopFeed.Host.Agent.AgentScripts.Version));
        Assert.False(TopFeed.Infrastructure.Sync.AgentVersions.ReportsChanges("1.8.1"));
        Assert.False(TopFeed.Infrastructure.Sync.AgentVersions.ReportsChanges(null));
        Assert.Contains("Test-SoftwareChanged $state (Get-InstalledSoftware)", WindowsAgent());
        Assert.Contains("&& software_changed; then", UnixAgent());
    }
}
