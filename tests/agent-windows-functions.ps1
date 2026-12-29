<#
Checks single functions of the Windows agent with made-up data. Nothing is read from this computer, installed or sent,
so it also runs in PowerShell 7 on Linux and macOS:

    powershell -NoProfile -ExecutionPolicy Bypass -File tests\agent-windows-functions.ps1
    pwsh -NoProfile -File tests/agent-windows-functions.ps1
#>
$ErrorActionPreference = 'Stop'
$agent = Join-Path (Split-Path $PSScriptRoot -Parent) (Join-Path 'agent' 'topfeed-agent.ps1')
$script:failed = 0
function Check([string]$What, [bool]$Ok, [string]$Found = '') {
    if ($Ok) { Write-Host "ok      $What" } else { $script:failed++; Write-Host "FAILED  $What $Found" }
}
Write-Host "PowerShell $($PSVersionTable.PSVersion) ($($PSVersionTable.PSEdition))"

# Only the functions of the agent, without its main part.
$ast = [System.Management.Automation.Language.Parser]::ParseFile($agent, [ref]$null, [ref]$null)
foreach ($f in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)) { . ([scriptblock]::Create($f.Extent.Text)) }

# --- Network adapters -------------------------------------------------------------------------------------------------
foreach ($x in @(
        @('Realtek PCIe GbE Family Controller', 14, 'pci', 'ethernet'),
        @('Realtek PCIe 2.5GbE Family Controller', 14, 'pci', 'ethernet'),
        @('Realtek PCIe 5GbE Family Controller', 14, 'pci', 'ethernet'),
        @('Some Vendor 2.5G Ethernet Adapter', 14, 'pci', 'ethernet'),
        @('Realtek USB GbE Family Controller', 14, 'usb', 'usb_dock'),
        @('Realtek 8852CE WiFi 6E PCI-E NIC', 9, 'pci', 'wifi'),
        @('Intel(R) Ethernet Connection (17) I219-LM', 14, 'pci', 'ethernet'),
        @('Intel(R) Wi-Fi 6E AX211 160MHz', 9, 'pci', 'wifi'),
        @('Fibocom L850-GL LTE Module', 0, 'usb', 'cellular'),
        @('Snapdragon X55 5G', 0, 'pci', 'cellular'),
        @('Generic Mobile Broadband Adapter', 8, 'usb', 'cellular'),
        @('Bluetooth Device (Personal Area Network)', 10, 'usb', 'bluetooth'))) {
    $type = Get-AdapterType $x[0] $x[1] $x[2]
    Check "$($x[0]) is $($x[3])" ($type -eq $x[3]) "(found $type)"
}

# --- BIOS password ----------------------------------------------------------------------------------------------------
# Stands in for the interfaces of the makers: by namespace and class what they answer.
$script:wmi = @{}
$getCim = ${function:Get-Cim}
function Get-Cim([string]$Class, [string]$Namespace = 'root/cimv2') { return $script:wmi["$Namespace/$Class"] }
function Entry([hashtable]$Values) { return [pscustomobject]$Values }
function Bios([string]$Maker, [hashtable]$Answers) {
    $script:wmi = $Answers
    $found = Get-BiosPassword $Maker
    if ($null -eq $found) { return 'nothing' }
    return "$($found.admin) $($found.poweron) $($found.method)"
}
$hp = 'root/HP/InstrumentedBIOS/HP_BIOSPassword'; $dell = 'root/dcim/sysman/wmisecurity/PasswordObject'
$monitor = 'root/dcim/sysman/DCIM_BIOSPassword'; $lenovo = 'root/wmi/Lenovo_BiosPasswordSettings'
foreach ($x in @(
        @('HP with a setup password', 'HP', @{ $hp = @((Entry @{ Name = 'Setup Password'; IsSet = 1 }), (Entry @{ Name = 'Power-On Password'; IsSet = 0 })) }, 'set not_set hp_wmi'),
        @('HP, older name of the maker', 'Hewlett-Packard', @{ $hp = @((Entry @{ Name = 'Setup Password'; IsSet = 0 }), (Entry @{ Name = 'Power-On Password'; IsSet = 1 })) }, 'not_set set hp_wmi'),
        @('HP that knows only one of the two', 'HP', @{ $hp = Entry @{ Name = 'Setup Password'; IsSet = 1 } }, 'set unknown hp_wmi'),
        @('HP server without the interface', 'HPE', @{}, 'nothing'),
        @('Dell', 'Dell Inc.', @{ $dell = @((Entry @{ NameId = 'Admin'; IsPasswordSet = 1 }), (Entry @{ NameId = 'System'; IsPasswordSet = 0 })) }, 'set not_set dell_wmi'),
        @('Dell with Command | Monitor', 'Dell Inc.', @{ $monitor = @((Entry @{ AttributeName = 'AdminPwd'; IsSet = $false }), (Entry @{ AttributeName = 'SystemPwd'; IsSet = $true })) }, 'not_set set dell_dcm'),
        @('Dell without either', 'Dell Inc.', @{}, 'nothing'),
        @('Lenovo without a password', 'LENOVO', @{ $lenovo = Entry @{ PasswordState = 0 } }, 'not_set not_set lenovo_wmi'),
        @('Lenovo with a supervisor and a power-on password', 'LENOVO', @{ $lenovo = Entry @{ PasswordState = 3 } }, 'set set lenovo_wmi'),
        @('Lenovo with drive passwords only', 'LENOVO', @{ $lenovo = Entry @{ PasswordState = 12 } }, 'not_set not_set lenovo_wmi'),
        @('Lenovo with a system management password', 'LENOVO', @{ $lenovo = Entry @{ PasswordState = 64 } }, 'set not_set lenovo_wmi'),
        @('Lenovo with a certificate', 'LENOVO', @{ $lenovo = Entry @{ PasswordState = 128 } }, 'certificate not_set lenovo_wmi'),
        @('Lenovo with an answer that is no number', 'LENOVO', @{ $lenovo = Entry @{ PasswordState = $null } }, 'nothing'),
        @('an answer that is neither yes nor no', 'HP', @{ $hp = Entry @{ Name = 'Setup Password'; IsSet = 7 } }, 'nothing'),
        @('a virtual machine', 'VMware, Inc.', @{ $lenovo = Entry @{ PasswordState = 2 } }, 'nothing'),
        @('a computer without a maker', '', @{}, 'nothing'))) {
    $found = Bios $x[1] $x[2]
    Check "BIOS password: $($x[0])" ($found -eq $x[3]) "(found $found)"
}
Set-Item function:Get-Cim $getCim

# --- Day of installation ----------------------------------------------------------------------------------------------
foreach ($x in @(
        @('a day', '20261103', '2026-11-03'), @('a day with spaces', ' 20261103 ', '2026-11-03'), @('a number', 20261103, '2026-11-03'),
        @('a day in the format of a language', '03/11/2026', $null), @('a day that does not exist', '20261332', $null), @('zeros', '00000000', $null),
        @('seconds', '1793664000', $null), @('an empty text', '', $null), @('no value', $null, $null))) {
    $found = Get-InstallDay $x[1]
    Check "day of installation: $($x[0])" ($found -eq $x[2]) "(found $found)"
}

# --- Changes of the software list -------------------------------------------------------------------------------------
$dir = Join-Path ([IO.Path]::GetTempPath()) "topfeed-agent-test-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $dir | Out-Null
$StatePath = Join-Path $dir 'state.json'
$CheckInMinutes = 10
$NoSoftware = $false
$anna = 'S-1-5-21-1-1-1-1001'
$ben = 'S-1-5-21-1-1-1-1002'
function App([string]$Name, [string]$Version) { return [ordered]@{ name = $Name; version = $Version } }
function Pkg([string]$Family, [string]$Version) { return [pscustomobject]@{ PackageFamilyName = $Family; Version = $Version } }

# Stands in for the computer and for TopFeed.
$script:machine = @((App '7-Zip' '23.01'), (App 'Contoso Reader' '24.1'))
$script:loggedOn = @{ $anna = @(App 'Notes' '1.0') }
$script:store = @(Pkg 'Vendor.App_abc' '1.0.0.0')
$script:answer = @{ status = 'ok'; report = $false; reason = 'nothing due' }
$script:accepts = $true
$script:sent = 0
function Get-InstalledSoftware {
    $parts = [ordered]@{ machine = $script:machine }
    foreach ($u in $script:loggedOn.Keys) { $parts[$u] = @($script:loggedOn[$u]) }
    return @{ parts = $parts; store = $script:store; users = @($anna, $ben); all_profiles = $false }
}
function Get-AppxDisplay($Package) { return @{ name = $Package.PackageFamilyName; publisher = $null } }
function Get-Inventory([bool]$WithSoftware) { if ($WithSoftware) { $script:lastSoftware = (Get-SoftwareInfo).items }; return @{} }
function Send-Inventory { $script:sent++; return $script:accepts }
function Invoke-CheckIn { return @{ Code = 200; Answer = [pscustomobject]$script:answer; Server = 'https://topfeed.test'; Verified = $true } }
function Read-AgentSecret { return 'secret' }
function Get-AgentId { return 'agent' }
function Get-ServerList { return @('https://topfeed.test') }
function Write-AgentLog([string]$Message) { $script:logged = $Message }
# One scheduled run as the main part of the agent does it; true when it sent a report.
function Run {
    $before = $script:sent
    if ($script:rested) { Save-AgentState @{ next_check_at = 0 } }
    $script:rested = $true
    $result = Invoke-ScheduledRun 'https://topfeed.test' $null 4 $false
    if ($result -eq $true) { Save-ReportState }
    return $script:sent -gt $before
}

try {
    Check 'without an earlier report nothing is compared' (-not (Run))
    $script:answer.report = $true
    Check 'a report TopFeed asks for goes out' (Run)
    Check 'the report has the software of all parts' (@($script:lastSoftware).Count -eq 4) "($(@($script:lastSoftware).Count) entries)"
    $script:answer.report = $false
    Check 'the same software is no change' (-not (Run))
    $script:machine = @($script:machine[1], $script:machine[0])
    Check 'another order is no change' (-not (Run))

    $script:machine = @((App '7-Zip' '24.08'), (App 'Contoso Reader' '24.1'))
    Check 'an update is reported' (Run)
    Check 'the log says why' ($script:logged -like 'Report due: software was installed*') "($($script:logged))"
    Check 'but only once' (-not (Run))
    $script:machine = @(App '7-Zip' '24.08')
    Check 'a removal is reported' (Run)
    $script:store = @(Pkg 'Vendor.App_abc' '1.1.0.0')
    Check 'an update of a Store app is reported' (Run)

    $script:loggedOn = @{}
    Check 'a user who logs off is no change' (-not (Run))
    $script:answer.report = $true
    [void](Run)
    $script:answer.report = $false
    $script:loggedOn = @{ $anna = @(App 'Notes' '1.0') }
    Check 'nor is logging on again after a report without them' (-not (Run))
    $script:loggedOn = @{ $anna = @(App 'Notes' '1.0'); $ben = @() }
    Check 'nor is a new user without own software' (-not (Run))
    $script:loggedOn = @{ $anna = @(App 'Notes' '1.0'); $ben = @(App 'Editor' '2.0') }
    Check 'software of a new user is reported' (Run)
    $script:loggedOn = @{ $anna = @(); $ben = @(App 'Editor' '2.0') }
    Check 'removing the only software of a user is reported' (Run)

    $machine = $script:machine
    $script:machine = @()
    $script:store = @()
    Check 'a list that could not be read is no change' (-not (Run))
    $script:machine = $machine
    $script:store = @(Pkg 'Vendor.App_abc' '1.1.0.0')
    Check 'and still none once it can be read again' (-not (Run))

    $script:machine = @(App '7-Zip' '25.00')
    $script:answer.status = 'pending_approval'
    Check 'a device waiting for approval does not report a change' (-not (Run))
    $script:answer.status = 'ok'
    $script:accepts = $false
    Check 'a change is sent' (Run)
    Check 'and sent again when TopFeed did not take it' (Run)
    $script:accepts = $true
    Check 'until it did' ((Run) -and -not (Run))

    $script:machine = @(App '7-Zip' '25.01')
    $NoSoftware = $true
    Check 'with -NoSoftware nothing is compared' (-not (Run))
    $NoSoftware = $false
    Save-AgentState @{ next_check_at = (Get-Now) + 600 }
    $script:rested = $false
    Check 'and nothing before the next check-in is due' (-not (Run))
    Check 'the change waits for that check-in' (Run)
} finally { Remove-Item $dir -Recurse -Force }

if ($script:failed) { Write-Host "$($script:failed) check(s) failed"; exit 1 }
Write-Host 'All checks passed'
