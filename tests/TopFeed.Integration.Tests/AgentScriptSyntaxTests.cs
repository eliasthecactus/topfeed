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
    }
}
