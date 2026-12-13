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
}
