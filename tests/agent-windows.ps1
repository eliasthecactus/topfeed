<#
Checks the Windows agent with the PowerShell that runs this script. Nothing is installed or sent.

    powershell -NoProfile -ExecutionPolicy Bypass -File tests\agent-windows.ps1    Windows PowerShell 5.1
    pwsh -NoProfile -File tests\agent-windows.ps1                                  PowerShell 7

The agent collects the inventory of this computer with -DryRun. What it found is checked, not printed.
#>
$ErrorActionPreference = 'Stop'
$agent = Join-Path (Split-Path $PSScriptRoot -Parent) (Join-Path 'agent' 'topfeed-agent.ps1')
$script:failed = 0
function Check([string]$What, [bool]$Ok, [string]$Found = '') {
    if ($Ok) { Write-Host "ok      $What" } else { $script:failed++; Write-Host "FAILED  $What $Found" }
}
Write-Host "PowerShell $($PSVersionTable.PSVersion) ($($PSVersionTable.PSEdition))"

$errors = $null
[void][System.Management.Automation.Language.Parser]::ParseFile($agent, [ref]$null, [ref]$errors)
Check 'the script has no syntax error' (@($errors).Count -eq 0) (@($errors) -join '; ')

if (Get-Module -ListAvailable PSScriptAnalyzer) {
    $settings = @{ Rules = @{ PSUseCompatibleSyntax = @{ Enable = $true; TargetVersions = @('5.1', '7.4') } } }
    $found = @(Invoke-ScriptAnalyzer -Path $agent -Settings $settings | Where-Object { $_.Severity -eq 'Error' -or $_.RuleName -eq 'PSUseCompatibleSyntax' })
    Check 'PSScriptAnalyzer finds no error' ($found.Count -eq 0) (($found | ForEach-Object { "line $($_.Line): $($_.RuleName)" }) -join '; ')
} else { Write-Host 'skipped PSScriptAnalyzer is not installed' }

# 6>$null: the log lines of the agent. Only the payload is left.
$json = (& $agent -DryRun -CollectAccess 6>$null | Out-String).Trim()
Check 'the agent prints a payload' ($json.StartsWith('{')) "$($json.Length) characters"
$p = if ($json) { $json | ConvertFrom-Json } else { $null }

Check 'host name' ($p.hostname -and $p.hostname -like "$([Environment]::MachineName)*")
Check 'agent ID and version' ($p.agent_id -and $p.agent_version -match '^\d+\.\d+')
Check 'manufacturer and model' ($p.manufacturer -and $p.model)
Check 'operating system' ($p.os -and ($p.os | ConvertTo-Json -Compress) -match 'Windows')
Check 'hardware' ($p.hardware -and ($p.hardware | ConvertTo-Json -Compress -Depth 5) -match '\d')
Check 'network adapters' (@($p.network_adapters).Count -gt 0)
Check 'software' (@($p.software).Count -gt 5) "$(@($p.software).Count) entries"
$days = @($p.software | Where-Object { $_.installed_on } | ForEach-Object { [string]$_.installed_on })
Check 'days of installation' ($days.Count -gt 0 -and @($days | Where-Object { $_ -notmatch '^20\d\d-\d\d-\d\d$' }).Count -eq 0) "$($days.Count) of $(@($p.software).Count) entries"
Check 'the software list is complete' ($p.software_inventory_complete -eq $true)
Check 'accounts and access' ($null -ne $p.access)
# Windows PowerShell 5.1 can write a list as {"value":[...],"Count":n}, which TopFeed does not read.
Check 'lists are lists' ($json -notmatch '"(software|network_adapters|value)"\s*:\s*\{|"Count"\s*:')

if ($script:failed) { Write-Host "$($script:failed) check(s) failed"; exit 1 }
Write-Host 'All checks passed'
