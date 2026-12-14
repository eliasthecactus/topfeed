using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace TopFeed.Host.Agent;

/// <summary>Ready-made files for deployment tools, built around a rendered agent script (Agent deployment page).</summary>
public enum AgentPackage
{
    /// <summary>Intune platform script or GPO computer startup script: installs the agent when it is missing, no parameters.</summary>
    WindowsInstall,
    /// <summary>Intune Remediations, detection script: healthy when installed, scheduled and reported recently.</summary>
    WindowsDetect,
    /// <summary>Intune Remediations, remediation script: installs the agent again (keeps its ID and approval).</summary>
    WindowsRepair,
    /// <summary>Intune shell script for macOS, or any tool that runs a script as root on macOS or Linux.</summary>
    UnixInstall,
    /// <summary>Ansible playbook for Linux.</summary>
    Ansible,
}

/// <summary>
/// Builds the deployment packages. The agent script itself is unchanged: each package carries the rendered script (server
/// address, enrollment key and options filled in) and runs it with <c>-Install</c> / <c>--install</c>, because Intune
/// platform scripts, Remediations and GPO startup scripts start a script without parameters.
/// </summary>
public static class AgentPackages
{
    /// <summary>An agent that has not reported for this long counts as broken in the Remediations detection.</summary>
    public const int MaxDaysWithoutReport = 7;

    public static string FileName(AgentPackage p) => p switch
    {
        AgentPackage.WindowsInstall => "topfeed-agent-install.ps1",
        AgentPackage.WindowsDetect => "topfeed-agent-detect.ps1",
        AgentPackage.WindowsRepair => "topfeed-agent-remediate.ps1",
        AgentPackage.UnixInstall => "topfeed-agent-install.sh",
        AgentPackage.Ansible => "topfeed-agent.yml",
        _ => throw new ArgumentOutOfRangeException(nameof(p)),
    };

    /// <summary>The agent platform whose rendered script the package needs; null for the detection script.</summary>
    public static AgentPlatform? PlatformOf(AgentPackage p) => p switch
    {
        AgentPackage.WindowsInstall or AgentPackage.WindowsRepair => AgentPlatform.Windows,
        AgentPackage.UnixInstall or AgentPackage.Ansible => AgentPlatform.Unix,
        _ => null,
    };

    /// <param name="script">The rendered agent script of <see cref="PlatformOf"/>; ignored for the detection script.</param>
    public static string Build(AgentPackage p, string script, string version) => p switch
    {
        AgentPackage.WindowsInstall => WindowsInstaller(script, version, force: false),
        AgentPackage.WindowsRepair => WindowsInstaller(script, version, force: true),
        AgentPackage.WindowsDetect => WindowsDetection(version),
        AgentPackage.UnixInstall => UnixInstaller(script, version),
        AgentPackage.Ansible => AnsiblePlaybook(script, version),
        _ => throw new ArgumentOutOfRangeException(nameof(p)),
    };

    // Windows line endings: Intune and Notepad show the file as written, and PowerShell reads both.
    private static string Crlf(string s) => s.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private static string WindowsInstaller(string script, string version, bool force)
    {
        var bytes = AgentScripts.Bytes(script);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        string packed;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) gz.Write(bytes);
            packed = Convert.ToBase64String(ms.ToArray());
        }
        var purpose = force
            ? """
              # TopFeed agent: remediation script for Intune Remediations (Devices > Scripts and remediations > Remediations).
              # Runs when the detection script (topfeed-agent-detect.ps1) finds the agent missing, stopped or silent, and installs
              # the agent again. An installed agent keeps its ID, its approval and its settings.
              """
            : """
              # TopFeed agent: installation for Intune (Devices > Scripts and remediations > Platform scripts) or as a GPO
              # computer startup script. Runs as SYSTEM, without parameters. Installs the agent when it is missing and leaves an
              # installed agent alone (it updates itself if updates from TopFeed are allowed).
              """;
        return Crlf($$"""
            {{purpose.TrimEnd()}}
            #
            # Intune settings: "Run this script using the logged on credentials" No, "Enforce script signature check" No,
            # "Run script in 64 bit PowerShell Host" Yes.
            #
            # The agent script (version {{version}}) is inside, gzip-compressed and Base64-encoded, with the server address and
            # the settings of the Agent deployment page written into it. Its SHA-256 is checked before it runs. To read it:
            #   $b=[Convert]::FromBase64String($packed); $g=New-Object IO.Compression.GZipStream((New-Object IO.MemoryStream(,$b)),'Decompress'); (New-Object IO.StreamReader($g)).ReadToEnd()
            # Exit code 0: installed (or already there); 1: failed, see %ProgramData%\TopFeed\agent.log and the output.

            $ErrorActionPreference = 'Stop'
            $force = ${{(force ? "true" : "false")}}
            $taskName = 'TopFeed Agent'
            $installDir = Join-Path $env:ProgramData 'TopFeed'

            if (-not $force -and (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) -and (Test-Path -LiteralPath (Join-Path $installDir 'config.json'))) {
                Write-Output 'The TopFeed agent is already installed.'
                exit 0
            }

            $packed = '{{packed}}'
            $expected = '{{hash}}'

            try {
                $gzip = New-Object IO.Compression.GZipStream((New-Object IO.MemoryStream(, [Convert]::FromBase64String($packed))), [IO.Compression.CompressionMode]::Decompress)
                $buffer = New-Object IO.MemoryStream
                $gzip.CopyTo($buffer)
                $bytes = $buffer.ToArray()
                $sha = [Security.Cryptography.SHA256]::Create()
                $actual = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '')
                if ($actual -ne $expected) { throw 'The embedded agent script is damaged (SHA-256 does not match). Download the package again.' }

                # A folder of its own that only SYSTEM and Administrators can open, so nobody can swap the script before it runs.
                $work = Join-Path $env:SystemRoot ('Temp\topfeed-' + [guid]::NewGuid().ToString('N'))
                $acl = New-Object Security.AccessControl.DirectorySecurity
                $acl.SetSecurityDescriptorSddlForm('O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)')
                if ($PSVersionTable.PSVersion.Major -lt 6) { [void][IO.Directory]::CreateDirectory($work, $acl) }
                else { [IO.FileSystemAclExtensions]::Create((New-Object IO.DirectoryInfo $work), $acl) }
                $file = Join-Path $work 'topfeed-agent.ps1'
                [IO.File]::WriteAllBytes($file, $bytes)

                # 64-bit Windows PowerShell also when Intune or GPO starts this script in a 32-bit host.
                $system = if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) { 'Sysnative' } else { 'System32' }
                $powershell = Join-Path $env:SystemRoot "$system\WindowsPowerShell\v1.0\powershell.exe"
                & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $file -Install
                $code = $LASTEXITCODE
            } catch {
                Write-Output "TopFeed agent installation failed: $($_.Exception.Message)"
                $code = 1
            } finally {
                if ($work -and (Test-Path -LiteralPath $work)) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
            }
            if ($code -eq 0) { Write-Output 'TopFeed agent installed.' }
            exit $code

            """);
    }

    private static string WindowsDetection(string version) => Crlf($$"""
        # TopFeed agent: detection script for Intune Remediations (Devices > Scripts and remediations > Remediations).
        # Exit code 0: the agent is healthy. Exit code 1: Intune runs the remediation script (topfeed-agent-remediate.ps1),
        # which installs the agent again. Healthy means: the scheduled task exists and is not disabled, the installation is
        # complete, and the agent reported within the last {{MaxDaysWithoutReport}} days (or was installed less than that ago).
        #
        # Intune settings: "Run this script using the logged-on credentials" No, "Enforce script signature check" No,
        # "Run script in 64-bit PowerShell" Yes. Schedule: daily. Written for agent {{version}}.

        $maxDays = {{MaxDaysWithoutReport}}
        $installDir = Join-Path $env:ProgramData 'TopFeed'
        $task = Get-ScheduledTask -TaskName 'TopFeed Agent' -ErrorAction SilentlyContinue
        if (-not $task) { Write-Output 'Not healthy: the scheduled task "TopFeed Agent" is missing.'; exit 1 }
        if ($task.State -eq 'Disabled') { Write-Output 'Not healthy: the scheduled task "TopFeed Agent" is disabled.'; exit 1 }
        foreach ($name in 'topfeed-agent.ps1', 'config.json') {
            if (-not (Test-Path -LiteralPath (Join-Path $installDir $name))) { Write-Output "Not healthy: $installDir\$name is missing."; exit 1 }
        }

        $now = [DateTimeOffset]::UtcNow
        $last = $null
        try {
            $state = Get-Content -LiteralPath (Join-Path $installDir 'state.json') -Raw -ErrorAction Stop | ConvertFrom-Json
            if ($state.last_report_at) { $last = [DateTimeOffset]::FromUnixTimeSeconds([long]$state.last_report_at) }
        } catch { }
        if (-not $last) {
            try {
                $config = Get-Content -LiteralPath (Join-Path $installDir 'config.json') -Raw | ConvertFrom-Json
                if ($config.installed_at) { $last = [DateTimeOffset]::Parse($config.installed_at, [Globalization.CultureInfo]::InvariantCulture) }
            } catch { }
        }
        if ($last -and ($now - $last).TotalDays -gt $maxDays) {
            Write-Output ("Not healthy: the last report was {0:N0} days ago ({1:yyyy-MM-dd HH:mm} UTC)." -f ($now - $last).TotalDays, $last.UtcDateTime)
            exit 1
        }
        Write-Output ('Healthy' + $(if ($last) { (', last report {0:yyyy-MM-dd HH:mm} UTC.' -f $last.UtcDateTime) } else { '.' }))
        exit 0

        """);

    // Long enough that no line of the agent script can be it.
    private const string HereDocEnd = "TOPFEED_AGENT_SCRIPT_END_7c1e";

    private static string UnixInstaller(string script, string version)
    {
        if (script.Split('\n').Any(l => l.TrimEnd('\r') == HereDocEnd)) throw new InvalidOperationException("The agent script contains the here-document marker.");
        return $$"""
            #!/bin/bash
            # TopFeed agent: installation for Intune (Devices > macOS > Shell scripts), Jamf or any tool that runs a script as
            # root on macOS or Linux, without parameters. Installs the agent when it is missing and leaves an installed agent
            # alone (it updates itself if updates from TopFeed are allowed). Set FORCE=1 to install it again.
            #
            # Intune settings: "Run script as signed-in user" No, "Max number of times to retry if script fails" 3.
            # The agent script (version {{version}}) follows below as it is, with the server address and the settings of the
            # Agent deployment page written into it. Exit code 0: installed (or already there).

            if [ "$(id -u)" != "0" ]; then echo "Run this script as root." >&2; exit 1; fi
            if [ "$(uname -s)" = "Darwin" ]; then conf="/Library/Application Support/TopFeed/agent.conf"; else conf="/etc/topfeed/agent.conf"; fi
            if [ "${FORCE:-0}" != "1" ] && [ -f "$conf" ]; then echo "The TopFeed agent is already installed."; exit 0; fi

            work="$(mktemp -d)" || exit 1
            trap 'rm -rf "$work"' EXIT
            cat > "$work/topfeed-agent.sh" <<'{{HereDocEnd}}'
            {{script.TrimEnd('\n')}}
            {{HereDocEnd}}
            /bin/bash "$work/topfeed-agent.sh" --install
            code=$?
            if [ "$code" = "0" ]; then echo "TopFeed agent installed."; fi
            exit "$code"

            """;
    }

    private static string AnsiblePlaybook(string script, string version)
    {
        var indented = string.Join("\n", script.TrimEnd('\n').Split('\n').Select(l => l.Length == 0 ? "" : "              " + l));
        return $$"""
            # TopFeed agent for Linux with Ansible. Installs the agent on hosts that do not have it; an installed agent is left
            # alone (it updates itself if updates from TopFeed are allowed). Run: ansible-playbook -i <inventory> topfeed-agent.yml
            # The agent script (version {{version}}) is inside, with the server address and the settings of the Agent deployment
            # page written into it (marked !unsafe, so Ansible copies it as it is). Keep this file like a password if it
            # contains an enrollment key.
            - name: TopFeed agent
              hosts: all
              become: true
              tasks:
                - name: Look for an installed agent
                  ansible.builtin.stat:
                    path: /etc/topfeed/agent.conf
                  register: topfeed_agent_conf

                - name: Install the agent
                  when: not topfeed_agent_conf.stat.exists
                  block:
                    - name: Copy the agent script
                      ansible.builtin.copy:
                        dest: /root/topfeed-agent.sh
                        owner: root
                        group: root
                        mode: "0700"
                        content: !unsafe |
            {{indented}}

                    - name: Run the installation
                      ansible.builtin.command: /bin/bash /root/topfeed-agent.sh --install
                  always:
                    - name: Remove the copy
                      ansible.builtin.file:
                        path: /root/topfeed-agent.sh
                        state: absent

            """;
    }
}
