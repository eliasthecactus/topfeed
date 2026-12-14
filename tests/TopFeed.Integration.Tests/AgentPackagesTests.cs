using System.Diagnostics;
using System.Text;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using TopFeed.Host.Agent;

namespace TopFeed.Integration.Tests;

/// <summary>The deployment packages of the Agent deployment page (Intune, Remediations, GPO, macOS, Ansible).</summary>
public sealed class AgentPackagesTests
{
    private const string Server = "https://topfeed.example.ch";
    private const string Key = "tf_abcdefgh_0123456789abcdefghijklmnopqrstuv";
    private static readonly AgentScripts Scripts = new(new ConfigurationBuilder().Build());

    private static string Rendered(AgentPlatform p) => Scripts.Render(p, Server, null, Key, allowUpdate: true);

    private static string Build(AgentPackage p) =>
        AgentPackages.Build(p, AgentPackages.PlatformOf(p) is { } pf ? Rendered(pf) : "", AgentScripts.Version);

    private static byte[] EmbeddedWindowsScript(string package, out string expectedHash)
    {
        var packed = Regex.Match(package, @"\$packed = '([A-Za-z0-9+/=]+)'").Groups[1].Value;
        expectedHash = Regex.Match(package, @"\$expected = '([0-9A-F]{64})'").Groups[1].Value;
        using var gz = new GZipStream(new MemoryStream(Convert.FromBase64String(packed)), CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        return output.ToArray();
    }

    [Theory]
    [InlineData(AgentPackage.WindowsInstall, "$force = $false")]
    [InlineData(AgentPackage.WindowsRepair, "$force = $true")]
    public void Windows_packages_carry_the_rendered_script_unchanged(AgentPackage package, string force)
    {
        var text = Build(package);
        var script = EmbeddedWindowsScript(text, out var hash);
        Assert.Equal(AgentScripts.Bytes(Rendered(AgentPlatform.Windows)), script);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(script)), hash);
        Assert.Contains(force, text);
        Assert.Contains("-File $file -Install", text);
        // Intune takes platform scripts and remediation scripts up to 200 KB.
        Assert.True(AgentScripts.Bytes(text).Length < 200 * 1024, $"{AgentScripts.Bytes(text).Length} bytes");
        // Intune shows the file as it is; ASCII only, so no encoding can garble it.
        Assert.DoesNotMatch("[^\\x00-\\x7F]", text);
        Assert.DoesNotContain("__TOPFEED_", Encoding.UTF8.GetString(script));
    }

    [Fact]
    public void Detection_checks_task_installation_and_last_report()
    {
        var text = Build(AgentPackage.WindowsDetect);
        Assert.Contains("Get-ScheduledTask -TaskName 'TopFeed Agent'", text);
        Assert.Contains("last_report_at", text);
        Assert.Contains($"$maxDays = {AgentPackages.MaxDaysWithoutReport}", text);
        Assert.Contains("exit 1", text);
        Assert.DoesNotMatch("[^\\x00-\\x7F]", text);
    }

    [Theory]
    [InlineData(AgentPackage.WindowsInstall)]
    [InlineData(AgentPackage.WindowsRepair)]
    [InlineData(AgentPackage.WindowsDetect)]
    public void Windows_packages_parse_without_errors(AgentPackage package)
    {
        var pwsh = Find("pwsh");
        if (pwsh is null) return;   // PowerShell is not installed on this machine.
        var file = Path.Combine(Path.GetTempPath(), $"tf-pkg-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(file, Build(package));
        try
        {
            var (code, output) = Run(pwsh, ["-NoProfile", "-NonInteractive", "-Command",
                $"$e=$null; [void][System.Management.Automation.Language.Parser]::ParseFile('{file}',[ref]$null,[ref]$e); if ($e) {{ $e | % {{ $_.ToString() }}; exit 1 }}"]);
            Assert.True(code == 0, output);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Windows_install_package_unpacks_and_checks_the_script_in_PowerShell()
    {
        var pwsh = Find("pwsh");
        if (pwsh is null || OperatingSystem.IsWindows()) return;   // On Windows it would really install.
        var dir = Directory.CreateTempSubdirectory("tf-pkg-").FullName;
        var file = Path.Combine(dir, "install.ps1");
        File.WriteAllText(file, Build(AgentPackage.WindowsInstall));
        try
        {
            // No scheduled task here, so the package goes on: it unpacks the script, checks its SHA-256 and stops only at
            // the Windows folder it cannot create on this system.
            var (code, output) = Run(pwsh, ["-NoProfile", "-NonInteractive", "-Command",
                $"function Get-ScheduledTask {{ $null }}; $env:ProgramData='{dir}'; $env:SystemRoot='{dir}'; & '{file}'"]);
            Assert.Equal(1, code);
            Assert.DoesNotContain("damaged", output);
            Assert.Contains("installation failed", output);

            var damaged = File.ReadAllText(file).Replace("$expected = '", "$expected = '00");
            File.WriteAllText(file, damaged);
            (code, output) = Run(pwsh, ["-NoProfile", "-NonInteractive", "-Command",
                $"function Get-ScheduledTask {{ $null }}; $env:ProgramData='{dir}'; $env:SystemRoot='{dir}'; & '{file}'"]);
            Assert.Contains("damaged", output);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Unix_package_writes_the_script_unchanged_and_needs_root()
    {
        var text = Build(AgentPackage.UnixInstall);
        Assert.StartsWith("#!/bin/bash\n", text);
        var dir = Directory.CreateTempSubdirectory("tf-pkg-").FullName;
        try
        {
            var file = Path.Combine(dir, "install.sh");
            File.WriteAllText(file, text);
            Assert.Equal(0, Run("/bin/bash", ["-n", file]).Code);
            if (Environment.UserName != "root")
            {
                var (code, output) = Run("/bin/bash", [file]);
                Assert.Equal(1, code);
                Assert.Contains("as root", output);
            }

            // Run the here-document for real, with the root check and the installation replaced by a copy.
            var copy = Path.Combine(dir, "agent.sh");
            // Only the wrapper's own lines: the agent script has the same root check.
            var rootCheck = "\"$(id -u)\" != \"0\"";
            var at = text.IndexOf(rootCheck, StringComparison.Ordinal);
            var probe = (text[..at] + "1 = 0" + text[(at + rootCheck.Length)..])
                .Replace("/bin/bash \"$work/topfeed-agent.sh\" --install", $"cp \"$work/topfeed-agent.sh\" '{copy}'");
            File.WriteAllText(file, probe);
            var run = Run("/bin/bash", [file], ("FORCE", "1"));
            Assert.True(run.Code == 0, run.Output);
            Assert.Equal(Rendered(AgentPlatform.Unix).TrimEnd('\n') + "\n", File.ReadAllText(copy));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Ansible_playbook_holds_the_script_as_unsafe_literal_block()
    {
        var text = Build(AgentPackage.Ansible);
        Assert.Contains("content: !unsafe |", text);
        Assert.Contains("creates", text.Replace("stat.exists", "creates"));
        // Every line of the script sits 14 spaces deep, below "content:" (12): taking them off gives the script back.
        var lines = text.Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimStart().StartsWith("content: !unsafe |", StringComparison.Ordinal)) + 1;
        var end = Array.FindIndex(lines, start, l => l.Length > 0 && !l.StartsWith(new string(' ', 14), StringComparison.Ordinal));
        var body = string.Join("\n", lines[start..end].Select(l => l.Length == 0 ? "" : l[14..])).TrimEnd('\n');
        Assert.Equal(Rendered(AgentPlatform.Unix).TrimEnd('\n'), body);

        var python = Find("python3");
        if (python is null) return;
        var file = Path.Combine(Path.GetTempPath(), $"tf-pkg-{Guid.NewGuid():N}.yml");
        File.WriteAllText(file, text);
        try
        {
            // PyYAML (when installed) reads the playbook; !unsafe is Ansible's tag, so it is mapped to a plain string here.
            var (code, output) = Run(python, ["-c",
                "import sys,yaml\n" +
                "try:\n import yaml\nexcept ImportError:\n sys.exit(0)\n" +
                "yaml.SafeLoader.add_constructor('!unsafe', lambda l, n: l.construct_scalar(n))\n" +
                $"d = yaml.safe_load(open('{file}'))\n" +
                "c = d[0]['tasks'][1]['block'][0]['ansible.builtin.copy']['content']\n" +
                $"sys.exit(0 if c.startswith('#!') and d[0]['become'] is True else 3)"]);
            Assert.True(code == 0, output);
        }
        finally { File.Delete(file); }
    }

    private static string? Find(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    private static (int Code, string Output) Run(string exe, string[] args, params (string Name, string Value)[] env)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (n, v) in env) psi.Environment[n] = v;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit(60_000);
        return (p.ExitCode, stdout.Result + stderr.Result);
    }
}
