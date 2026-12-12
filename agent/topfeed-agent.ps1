<#
.SYNOPSIS
    TopFeed push agent for Windows. Collects hardware, OS, security, identity, network and software inventory
    and sends it to the TopFeed server.

.DESCRIPTION
    Works with Windows PowerShell 5.1 and PowerShell 7. Run as administrator (or SYSTEM) for full data:
    BitLocker, TPM and the software of all user profiles need elevated rights.

    On its first run the agent registers with the server using a secret it generates itself. Without an enrollment key
    the device then waits until an administrator approves it in TopFeed (Agent approvals); its inventory is kept
    until then. With an enrollment key (for mass rollout) it is approved at once. Afterwards the agent always
    authenticates with its own secret; the enrollment key is not stored.

    Ways to run it:

      1. One-liner from the server (the server fills in its own URL):
           irm https://topfeed.example.ch/agent/windows | iex
         Installs the agent as a scheduled task when run elevated, otherwise sends one report.
         Options as environment variables: TOPFEED_ENROLLMENT_KEY, TOPFEED_SERVER, TOPFEED_INTERVAL_HOURS,
         TOPFEED_DRY_RUN=1, TOPFEED_NO_SOFTWARE=1, TOPFEED_NON_PERSISTENT_VDI=1, TOPFEED_INSECURE=1,
         TOPFEED_ALLOW_UPDATE=1, TOPFEED_ALLOW_EXTENSIONS=1, TOPFEED_ACTION=install|run|uninstall.

      2. One-liner with parameters:
           & ([scriptblock]::Create((irm https://topfeed.example.ch/agent/windows))) -Install -EnrollmentKey tf_xxx

      3. Downloaded script with parameters:
           .\topfeed-agent.ps1 -Server https://topfeed.example.ch -Install

      4. Downloaded script with the server (and optionally an enrollment key) written into the configuration block
         below (the admin UI offers such a download), then simply:  .\topfeed-agent.ps1 -Install

    Schedule: the installed agent checks in with TopFeed every 10 minutes. The check-in is a small request without any
    inventory; TopFeed answers whether a full report is due (its report interval, "Request data now" or faster reports
    on the device page) and whether the agent should update itself. When TopFeed cannot be asked, the agent reports on
    its own every -IntervalHours.

    Update: & "$env:ProgramData\TopFeed\topfeed-agent.ps1" -Update (elevated) downloads the current script from the
    server and installs it with the same settings. Running the install command again does the same.

    Signature: -Install saves TopFeed's signing key (written into the script by the server). From then on the agent
    replaces itself only with a script signed with that key, and follows a check-in answer only when it is signed with
    that key and repeats the check-in's random value. That holds with -Insecure as well, so such agents can update
    themselves too. TopFeed hands over a new key in an answer signed with the old one.

    Own values: put PowerShell scripts (*.ps1) or batch files (*.cmd, *.bat) into %ProgramData%\TopFeed\custom.d.
    Each one prints lines "name=value", for example "risk_score=42"; names are lower-case letters, digits and
    underscores. The agent runs them on every report as SYSTEM (at most 60 seconds each) and sends the values;
    TopFeed stores them as custom fields. The folder survives updates of the agent (not -Uninstall). -DryRun shows
    the values under custom_values.

    Extensions: with -AllowExtensions the agent also runs the scripts an admin adds on TopFeed's Extensions page. It
    takes them only from a check-in answer signed with TopFeed's key, checks each download against the SHA-256 in that
    answer and keeps them in %ProgramData%\TopFeed\managed.d (do not put own scripts there). Same rules as custom.d;
    for the same name the value from custom.d wins.

.PARAMETER Server        Base URL of the TopFeed server, e.g. https://topfeed.example.ch
.PARAMETER EnrollmentKey Optional enrollment key (tf_...): the device is approved without waiting for an admin. Alias -ApiKey.
.PARAMETER Install       Install to %ProgramData%\TopFeed and register a scheduled task running as SYSTEM.
.PARAMETER Uninstall     Remove the scheduled task and the installation folder.
.PARAMETER DryRun        Collect and print the payload, send nothing.
.PARAMETER Update        Replace the installed script with the current one from the server, keeping the settings.
.PARAMETER Scheduled     Used by the scheduled task: check in first and report only when TopFeed says so.
.PARAMETER IntervalHours Report interval when TopFeed cannot be asked (default 4). Normally TopFeed sets the rhythm.
.PARAMETER NoSoftware    Do not collect installed software. Remembered by -Install.
.PARAMETER NonPersistentVdi  The device is a non-persistent VDI desktop (reset at logoff, e.g. pooled Citrix MCS/PVS,
                         Horizon instant clones, pooled AVD). TopFeed then leaves it out of matching and alerts.
                         Use it in the golden image. Remembered by -Install.
.PARAMETER AllowUpdate   Allow TopFeed to update the agent (device page, automatic updates). Off by default: without it
                         only -Update on the device replaces the script. Remembered by -Install.
.PARAMETER AllowExtensions  Run extensions from TopFeed: scripts an admin adds on TopFeed's Extensions page, run as SYSTEM
                         like the scripts in custom.d. Off by default. Remembered by -Install.
.PARAMETER Insecure      Accept a server certificate the device does not trust (self-signed). Alias -SkipCertificateCheck.
                         The connection is still encrypted, but the server is not verified. Remembered by -Install.
                         -Insecure:$false verifies the certificate again, also when the script or the installation has
                         it switched on.
#>
[CmdletBinding()]
param(
    [string]$Server,
    [Alias('ApiKey')][string]$EnrollmentKey,
    [switch]$Install,
    [switch]$Uninstall,
    [switch]$Update,
    [switch]$Scheduled,
    [switch]$DryRun,
    [int]$IntervalHours = 0,
    [switch]$NoSoftware,
    [switch]$NonPersistentVdi,
    [switch]$AllowUpdate,
    [switch]$AllowExtensions,
    [Alias('SkipCertificateCheck')][switch]$Insecure
)

# ---------------------------------------------------------------------------------------------------------------------
# Configuration. Write your server here to run the script without parameters. The enrollment key is optional:
# without it the device waits for approval by an administrator. (The admin UI download fills these in for you.)
$ConfiguredServer = '__TOPFEED_SERVER__'
$ConfiguredEnrollmentKey = '__TOPFEED_ENROLLMENT_KEY__'
# Set to '1' to accept a server certificate the device does not trust (same as -Insecure).
$ConfiguredInsecure = '__TOPFEED_INSECURE__'
# TopFeed's signing key (filled in by the server). -Install saves it; afterwards the agent replaces itself and follows
# TopFeed's check-in answers only when they are signed with it.
$ConfiguredSigningKey = '__TOPFEED_SIGNING_KEY__'
# Set to '1' to allow updates started by TopFeed (same as -AllowUpdate) and extensions from TopFeed (-AllowExtensions).
$ConfiguredAllowUpdate = '__TOPFEED_ALLOW_UPDATE__'
$ConfiguredAllowExtensions = '__TOPFEED_ALLOW_EXTENSIONS__'
# ---------------------------------------------------------------------------------------------------------------------

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 can serialize arrays as {"value":[...],"Count":n}; this removes the cause.
if ($PSVersionTable.PSVersion.Major -lt 6) { Remove-TypeData System.Array -ErrorAction SilentlyContinue }
$AgentVersion = '1.5.2'
$SchemaVersion = '1.0'
$InstallDir = Join-Path $(if ($env:ProgramData) { $env:ProgramData } else { [IO.Path]::GetTempPath() }) 'TopFeed'
$ConfigPath = Join-Path $InstallDir 'config.json'
$StatePath = Join-Path $InstallDir 'state.json'
$LogPath = Join-Path $InstallDir 'agent.log'
$CustomDir = Join-Path $InstallDir 'custom.d'
# Extensions from TopFeed (only with -AllowExtensions); managed by the agent, do not put own scripts here.
$ManagedDir = Join-Path $InstallDir 'managed.d'
$CustomScriptTimeoutSeconds = 60
$TaskName = 'TopFeed Agent'
$CheckInMinutes = 10

# ---------------------------------------------------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------------------------------------------------

function Write-AgentLog {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'), $Level, $Message
    if ($Level -eq 'ERROR') { Write-Warning $Message } else { Write-Host $line }
    try {
        if ((Test-Path $InstallDir) -and (Test-InstallItemTrusted $LogPath)) {
            if ((Test-Path $LogPath) -and (Get-Item $LogPath).Length -gt 1MB) { Move-Item $LogPath "$LogPath.1" -Force }
            Add-Content -Path $LogPath -Value $line -Encoding UTF8
        }
    } catch { }
}

function Test-Admin {
    try {
        $id = [Security.Principal.WindowsIdentity]::GetCurrent()
        return (New-Object Security.Principal.WindowsPrincipal $id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    } catch { return $false }
}

function Get-Placeholder([string]$Value) {
    # Unfilled configuration values still start with two underscores.
    if ([string]::IsNullOrWhiteSpace($Value) -or $Value.StartsWith('__')) { return $null }
    return $Value.Trim()
}

function Invoke-Safely([scriptblock]$Block) {
    try { return & $Block } catch { Write-Verbose "skipped: $($_.Exception.Message)"; return $null }
}

function Get-Cim([string]$Class, [string]$Namespace = 'root/cimv2') {
    Invoke-Safely { Get-CimInstance -ClassName $Class -Namespace $Namespace -ErrorAction Stop }
}

function Get-DpapiScope {
    if (Test-Admin) { return [Security.Cryptography.DataProtectionScope]::LocalMachine }
    return [Security.Cryptography.DataProtectionScope]::CurrentUser
}

function Protect-Secret([string]$Plain) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($Plain)
    try {
        Add-Type -AssemblyName System.Security -ErrorAction SilentlyContinue
        return 'dpapi:' + [Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect($bytes, $null, (Get-DpapiScope)))
    } catch {
        if ($IsWindows -or $env:OS -eq 'Windows_NT') { throw }
        return 'plain:' + [Convert]::ToBase64String($bytes)   # only off Windows (testing with PowerShell 7)
    }
}

function Unprotect-Secret([string]$Protected) {
    if ($Protected.StartsWith('plain:')) { return [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($Protected.Substring(6))) }
    Add-Type -AssemblyName System.Security -ErrorAction SilentlyContinue
    $data = [Convert]::FromBase64String($Protected -replace '^dpapi:', '')
    return [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect($data, $null, (Get-DpapiScope)))
}

# Every user may create folders in %ProgramData%, also a "TopFeed" folder with a configuration, scripts or links in it
# before the agent is installed. So the agent reads, writes and runs something in $InstallDir only when SYSTEM and
# Administrators alone control the folder and that item (Test-PathSafe). Checked once per run and item.
$script:TrustedItems = @{}
function Test-InstallItemTrusted([string]$Path) {
    if (-not ($IsWindows -or $env:OS -eq 'Windows_NT')) { return $true }   # only off Windows (testing with PowerShell 7)
    foreach ($p in @($InstallDir, $Path)) {
        if ($script:TrustedItems.ContainsKey($p) -or -not (Test-Path -LiteralPath $p)) { continue }
        if (-not (Invoke-Safely { Test-PathSafe $p })) { return $false }
        $script:TrustedItems[$p] = $true
    }
    return $true
}

function Get-InstalledConfig {
    if (-not (Test-Path $ConfigPath)) { return $null }
    if (-not (Test-InstallItemTrusted $ConfigPath)) {
        if (-not $script:ConfigWarned) {
            $script:ConfigWarned = $true
            Write-AgentLog "$ConfigPath is ignored: it or $InstallDir does not belong to SYSTEM or Administrators, or other users can change it." 'WARN'
        }
        return $null
    }
    Invoke-Safely { Get-Content $ConfigPath -Raw | ConvertFrom-Json }
}

# Agent ID and secret: %ProgramData%\TopFeed (SYSTEM/Administrators only) when elevated, the user profile otherwise.
# The machine-scope DPAPI secret can be decrypted by every local user who can read the file, so an existing folder is
# used only when SYSTEM and Administrators alone control it.
function Get-StateDir {
    if (Test-Admin) {
        if (-not (Test-Path -LiteralPath $InstallDir)) {
            New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
            & icacls.exe $InstallDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Failed to restrict $InstallDir to SYSTEM and Administrators (icacls exit $LASTEXITCODE)." }
            # Nobody else can have put something into a folder this run created and closed.
            if (Get-ChildItem -LiteralPath $InstallDir -Force | Select-Object -First 1) { throw "$InstallDir was created by someone else at the same moment; nothing was written. Check and remove the folder." }
        }
        if (-not (Test-InstallItemTrusted $InstallDir)) {
            throw "$InstallDir does not belong to SYSTEM or Administrators, or other users can change it, so the agent does not keep its secret there. Check what is in the folder; -Install closes a folder that an administrator created, or remove it."
        }
        return $InstallDir
    }
    $base = if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { Join-Path ([IO.Path]::GetTempPath()) $env:USER }
    $dir = Join-Path $base 'TopFeed'
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    return $dir
}

# Path of a file in the state folder. Elevated, an existing file must belong to SYSTEM or Administrators alone as well.
function Get-StateFile([string]$Name) {
    $path = Join-Path (Get-StateDir) $Name
    if ((Test-Admin) -and -not (Test-InstallItemTrusted $path)) {
        throw "$path does not belong to SYSTEM or Administrators, or other users can change it. Check and remove it."
    }
    return $path
}

function Get-AgentId {
    $path = Get-StateFile 'agent-id'
    if (Test-Path $path) {
        $id = (Get-Content $path -Raw).Trim()
        if ($id -match '^[0-9a-fA-F-]{36}$') { return $id }
    }
    $id = [guid]::NewGuid().ToString()
    Set-Content -Path $path -Value $id -Encoding ASCII
    return $id
}

function Read-AgentSecret {
    $path = Get-StateFile 'agent-secret'
    if (-not (Test-Path $path)) { return $null }
    return Invoke-Safely { Unprotect-Secret ((Get-Content $path -Raw).Trim()) }
}

function Save-AgentSecret([string]$Secret) {
    Set-Content -Path (Get-StateFile 'agent-secret') -Value (Protect-Secret $Secret) -Encoding ASCII
}

function Clear-AgentSecret {
    $path = Join-Path (Get-StateDir) 'agent-secret'
    if (Test-Path $path) { Remove-Item $path -Force }
}

function Get-RandomSecret {
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    return [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function ConvertTo-Hex([byte[]]$Bytes) {
    if (-not $Bytes) { return $null }
    return (($Bytes | ForEach-Object { $_.ToString('x2') }) -join '')
}

# ---------------------------------------------------------------------------------------------------------------------
# Collection
# ---------------------------------------------------------------------------------------------------------------------

function Get-ChassisName([int[]]$Types) {
    foreach ($t in $Types) {
        switch ($t) {
            { $_ -in 8, 9, 10, 14, 31, 32 } { return 'notebook' }
            30 { return 'tablet' }
            { $_ -in 17, 23, 28 } { return 'server' }
            { $_ -in 3, 4, 5, 6, 7, 13, 15, 16, 24, 35, 36 } { return 'desktop' }
        }
    }
    return $null
}

function Get-OsInfo {
    $os = Get-Cim Win32_OperatingSystem
    if (-not $os) { return $null }
    $ubr = Invoke-Safely { (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name UBR).UBR }
    $build = if ($ubr) { "$($os.BuildNumber).$ubr" } else { [string]$os.BuildNumber }
    return [ordered]@{ family = 'windows'; name = [string]$os.Caption; version = [string]$os.Version; build = $build }
}

function Get-HardwareInfo {
    $cpu = Get-Cim Win32_Processor | Select-Object -First 1
    $cs = Get-Cim Win32_ComputerSystem
    $disks = @()
    $physical = Invoke-Safely { Get-PhysicalDisk -ErrorAction Stop }
    if ($physical) {
        foreach ($d in $physical) {
            if ([string]$d.BusType -in 'USB', 'SD', 'MMC', 'File Backed Virtual') { continue }
            $type = switch ([string]$d.MediaType) { 'SSD' { if ([string]$d.BusType -eq 'NVMe') { 'nvme' } else { 'ssd' } } 'HDD' { 'hdd' } default { $null } }
            $disks += [ordered]@{ model = ([string]$d.FriendlyName).Trim(); size_gb = [int64][math]::Round($d.Size / 1GB); type = $type }
        }
    } else {
        foreach ($d in @(Get-Cim Win32_DiskDrive)) {
            if ($d.InterfaceType -eq 'USB') { continue }
            $disks += [ordered]@{ model = ([string]$d.Model).Trim(); size_gb = [int64][math]::Round($d.Size / 1GB); type = $null }
        }
    }
    return [ordered]@{
        cpu    = if ($cpu) { ([string]$cpu.Name).Trim() } else { $null }
        ram_mb = if ($cs) { [int64][math]::Round($cs.TotalPhysicalMemory / 1MB) } else { $null }
        disks  = @($disks | Select-Object -First 16)
    }
}

function Get-SecurityInfo {
    $bitlocker = Invoke-Safely {
        $v = Get-BitLockerVolume -MountPoint $env:SystemDrive -ErrorAction Stop
        [ordered]@{
            os_volume  = if ($v.ProtectionStatus -eq 'On') { 'on' } else { 'off' }
            method     = [string]$v.EncryptionMethod
            protectors = @($v.KeyProtector | ForEach-Object { ([string]$_.KeyProtectorType).ToLowerInvariant() })
        }
    }
    $secureBoot = Invoke-Safely { if (Confirm-SecureBootUEFI -ErrorAction Stop) { 'enabled' } else { 'disabled' } }
    if (-not $secureBoot) { $secureBoot = 'unsupported' }
    $tpm = Invoke-Safely {
        $t = Get-Tpm -ErrorAction Stop
        $version = Invoke-Safely { ((Get-CimInstance -Namespace root/cimv2/Security/MicrosoftTpm -ClassName Win32_Tpm -ErrorAction Stop).SpecVersion -split ',')[0].Trim() }
        [ordered]@{ present = [bool]$t.TpmPresent; version = $version; enabled = [bool]$t.TpmEnabled; activated = [bool]$t.TpmActivated }
    }
    return [ordered]@{ bitlocker = $bitlocker; secure_boot = $secureBoot; tpm = $tpm; bios_password = $null }
}

function Get-IdentityInfo([object]$Cs) {
    $entra = Invoke-Safely {
        $line = (& dsregcmd.exe /status) | Where-Object { $_ -match '^\s*DeviceId\s*:' } | Select-Object -First 1
        if ($line) { ($line -split ':', 2)[1].Trim() } else { $null }
    }
    $intune = Invoke-Safely {
        Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Enrollments' -ErrorAction Stop |
            ForEach-Object { Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue } |
            Where-Object { $_.ProviderID -eq 'MS DM Server' -and $_.EntDMID } |
            Select-Object -First 1 -ExpandProperty EntDMID
    }
    $falcon = Invoke-Safely {
        $p = 'HKLM:\SYSTEM\CrowdStrike\{9b03c1d9-3138-44ed-9fae-d9f4c034b88d}\{16e0423f-7058-48c9-a204-725362b67639}\Default'
        ConvertTo-Hex ((Get-ItemProperty $p -Name AG -ErrorAction Stop).AG)
    }
    # Unverified: Splashtop stores its device UUID here on current Streamer versions.
    $splashtop = Invoke-Safely {
        foreach ($p in 'HKLM:\SOFTWARE\WOW6432Node\Splashtop Inc.\Splashtop Remote Server', 'HKLM:\SOFTWARE\Splashtop Inc.\Splashtop Remote Server') {
            $props = Get-ItemProperty $p -ErrorAction SilentlyContinue
            if ($props -and $props.SUUID) { return [string]$props.SUUID }
        }
        $null
    }
    $adGuid = $null
    if ($Cs -and $Cs.PartOfDomain) {
        $adGuid = Invoke-Safely {
            $searcher = [adsisearcher]"(&(objectCategory=computer)(sAMAccountName=$($env:COMPUTERNAME)`$))"
            $searcher.ClientTimeout = [TimeSpan]::FromSeconds(10)
            $searcher.ServerTimeLimit = [TimeSpan]::FromSeconds(10)
            [void]$searcher.PropertiesToLoad.Add('objectguid')
            $r = $searcher.FindOne()
            if ($r) { ([guid][byte[]]$r.Properties['objectguid'][0]).ToString() } else { $null }
        }
    }
    $user = if ($Cs -and $Cs.UserName) { [string]$Cs.UserName } else {
        Invoke-Safely { (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\LogonUI' -Name LastLoggedOnUser).LastLoggedOnUser }
    }
    return [ordered]@{
        entra_device_id  = $entra
        ad_object_guid   = $adGuid
        intune_device_id = $intune
        falcon_aid       = $falcon
        splashtop_id     = $splashtop
        domain           = if ($Cs -and $Cs.PartOfDomain) { [string]$Cs.Domain } else { $null }
        last_user_upn    = $user
    }
}

function Get-NetworkInfo {
    $result = @()
    $adapters = Invoke-Safely { Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object { $_.MacAddress } }
    if ($adapters) {
        foreach ($a in $adapters) {
            $desc = [string]$a.InterfaceDescription
            $pnp = [string]$a.PnPDeviceID
            $bus = if ($pnp -like 'PCI\*') { 'pci' } elseif ($pnp -like 'USB\*') { 'usb' } elseif ($desc -match 'Thunderbolt') { 'thunderbolt' } elseif ($a.Virtual -or $pnp -like 'ROOT\*' -or $pnp -like 'SWD\*') { 'virtual' } else { $null }
            $type = if ($desc -match 'Bluetooth') { 'bluetooth' }
                    elseif ($desc -match 'VPN|WAN Miniport|TAP-|Wintun|WireGuard|Fortinet|Cisco AnyConnect|GlobalProtect|Zscaler') { 'vpn' }
                    elseif ($desc -match 'Hyper-V|VMware|VirtualBox|Virtual|Loopback|Docker|WSL') { 'virtual' }
                    elseif ($a.NdisPhysicalMedium -eq 9 -or $desc -match 'Wi-?Fi|Wireless|802\.11|WLAN') { 'wifi' }
                    elseif ($a.NdisPhysicalMedium -eq 8 -or $desc -match 'Mobile Broadband|LTE|5G|WWAN') { 'cellular' }
                    elseif ($bus -eq 'usb' -and $desc -match 'Dock|USB.*(Ethernet|LAN)|Realtek USB') { 'usb_dock' }
                    else { 'ethernet' }
            $ips = @(Invoke-Safely { Get-NetIPAddress -InterfaceIndex $a.ifIndex -ErrorAction Stop | Where-Object { $_.IPAddress -notlike 'fe80*' -and $_.IPAddress -ne '127.0.0.1' } | ForEach-Object { $_.IPAddress } })
            $result += [ordered]@{
                mac         = ([string]$a.MacAddress).Replace('-', ':').ToUpperInvariant()
                type        = $type
                bus         = $bus
                physical    = [bool]($a.HardwareInterface -and -not $a.Virtual)
                description = $desc
                ips         = @($ips | Where-Object { $_ } | Select-Object -First 16)
            }
        }
    } else {
        foreach ($a in @(Get-Cim Win32_NetworkAdapter | Where-Object { $_.MACAddress })) {
            $result += [ordered]@{
                mac = ([string]$a.MACAddress).ToUpperInvariant(); type = $null; bus = $null
                physical = [bool]$a.PhysicalAdapter; description = [string]$a.Name; ips = @()
            }
        }
    }
    return @($result | Select-Object -First 32)
}

function Get-UninstallEntry([string]$Root, [string]$Scope, [string]$Arch) {
    $items = @()
    $key = Invoke-Safely { Get-ChildItem $Root -ErrorAction Stop }
    foreach ($k in @($key)) {
        if (-not $k) { continue }
        $p = Invoke-Safely { Get-ItemProperty $k.PSPath -ErrorAction Stop }
        if (-not $p -or -not $p.DisplayName) { continue }
        if ($p.SystemComponent -eq 1 -or $p.ParentKeyName -or $p.ReleaseType -match 'Update|Hotfix') { continue }
        $upgrade = $null
        if ($k.PSChildName -match '^\{[0-9A-Fa-f-]{36}\}$' -and $p.WindowsInstaller -eq 1) { $upgrade = $k.PSChildName }
        $items += [ordered]@{
            name = ([string]$p.DisplayName).Trim()
            version = if ($p.DisplayVersion) { ([string]$p.DisplayVersion).Trim() } else { $null }
            publisher = if ($p.Publisher) { ([string]$p.Publisher).Trim() } else { $null }
            scope = $Scope
            upgrade_code = $upgrade
            package_family_name = $null
            architecture = $Arch
        }
    }
    return $items
}

function Get-SoftwareInfo {
    $complete = $true
    $allProfiles = $true
    $software = @()
    $software += Get-UninstallEntry 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' 'machine' 'x64'
    $software += Get-UninstallEntry 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall' 'machine' 'x86'

    # Per-user installs: loaded hives (logged-on users). Profiles that are not loaded are not read (no hive loading).
    $profiles = @(Invoke-Safely { Get-CimInstance Win32_UserProfile -ErrorAction Stop | Where-Object { -not $_.Special -and ($_.SID -like 'S-1-5-21-*' -or $_.SID -like 'S-1-12-1-*') } })
    if (-not (Test-Path 'Registry::HKEY_USERS')) { $allProfiles = $false }
    foreach ($prof in $profiles) {
        $hive = "Registry::HKEY_USERS\$($prof.SID)"
        if (Test-Path $hive) {
            $software += Get-UninstallEntry "$hive\Software\Microsoft\Windows\CurrentVersion\Uninstall" 'user' $null
        } else {
            $allProfiles = $false
        }
    }

    # Store apps installed for any user (not frameworks, not system apps).
    if (Test-Admin) {
        $appx = Invoke-Safely { Get-AppxPackage -AllUsers -ErrorAction Stop | Where-Object { -not $_.IsFramework -and $_.SignatureKind -eq 'Store' -and -not $_.NonRemovable } }
        foreach ($a in @($appx)) {
            if (-not $a) { continue }
            $software += [ordered]@{
                name = [string]$a.Name; version = [string]$a.Version; publisher = $null; scope = 'machine'
                upgrade_code = $null; package_family_name = [string]$a.PackageFamilyName; architecture = ([string]$a.Architecture).ToLowerInvariant()
            }
        }
    } else {
        $allProfiles = $false
    }

    # One entry per name + version + scope.
    $seen = @{}
    $unique = @()
    foreach ($s in $software) {
        $k = '{0}|{1}|{2}' -f $s.name, $s.version, $s.scope
        if ($seen.ContainsKey($k)) { continue }
        $seen[$k] = $true
        $unique += $s
    }
    if ($unique.Count -gt 5000) { $unique = $unique[0..4999]; $complete = $false }
    return @{ items = $unique; complete = $complete; all_profiles = $allProfiles }
}

# Own values from the scripts in custom.d. They run as SYSTEM, so every folder and script file must belong to SYSTEM
# or Administrators and be writable only by them; reparse points/junctions are rejected. -OwnerOnly leaves out the
# access list (for a folder the installation is about to close).
function Test-PathSafe([string]$Path, [switch]$OwnerOnly) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $false }
    $trusted = @('S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    # Include FileSystemRights write/delete/ACL bits plus raw GenericWrite (0x40000000) and GenericAll (0x10000000).
    $writeMask = [int64]0x500D0156
    $acl = Get-Acl -LiteralPath $Path
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($trusted -notcontains $owner) { return $false }
    if ($OwnerOnly) { return $true }
    foreach ($rule in $acl.Access) {
        if ($rule.AccessControlType -ne 'Allow') { continue }
        # A signed 32-bit value: GENERIC_READ (0x80000000) makes it negative, which [uint32] refuses. As Int64 the
        # sign only fills the bits above 31, and the mask has none of those.
        $rights = [int64][int]$rule.FileSystemRights
        if (($rights -band $writeMask) -eq 0) { continue }
        $sid = try { $rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } catch { $null }
        if ($trusted -notcontains $sid) { return $false }
    }
    return $true
}

# First item of the installation folder (the folder, then everything in it) that SYSTEM and Administrators do not
# control alone, or $null. What another user created there stays theirs to change, whatever is done to it later, so
# the installation does not take it over. Without $Strict a folder only needs a trusted owner (the installation closes
# its access list afterwards); files are always checked in full. Folders behind a link are not entered.
function Find-UnsafeInstallItem([bool]$Strict) {
    $pending = New-Object System.Collections.Queue
    $pending.Enqueue((Get-Item -LiteralPath $InstallDir -Force))
    while ($pending.Count -gt 0) {
        $item = $pending.Dequeue()
        $ownerOnly = [bool]($item.PSIsContainer -and -not $Strict)
        $safe = $false
        try { $safe = Test-PathSafe $item.FullName -OwnerOnly:$ownerOnly } catch { Write-Verbose "check failed: $($_.Exception.Message)" }
        if (-not $safe) { return $item.FullName }
        if ($item.PSIsContainer) {
            foreach ($child in @(Get-ChildItem -LiteralPath $item.FullName -Force -ErrorAction Stop)) { $pending.Enqueue($child) }
        }
    }
    return $null
}

function Test-CustomDirSafe([string[]]$Paths) {
    foreach ($path in @($InstallDir) + $Paths) {
        if (-not (Test-PathSafe $path)) { return $false }
    }
    return $true
}

# Runs the scripts of one folder and adds the name=value lines they print to $Values (a later folder wins).
function Invoke-ValueScripts([string]$Dir, [string]$Label, [System.Collections.Specialized.OrderedDictionary]$Values) {
    $ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $scripts = Get-ChildItem -Path $Dir -File | Where-Object { $_.Extension -in '.ps1', '.cmd', '.bat' } | Sort-Object Name
    foreach ($file in $scripts) {
        if (-not (Invoke-Safely { Test-PathSafe $file.FullName })) {
            Write-AgentLog "$Label $($file.Name) is not owned/writable exclusively by SYSTEM or Administrators; skipped." 'WARN'
            continue
        }
        $psi = New-Object Diagnostics.ProcessStartInfo
        if ($file.Extension -eq '.ps1') {
            $psi.FileName = $ps
            $psi.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$($file.FullName)`""
        } else {
            $psi.FileName = Join-Path $env:SystemRoot 'System32\cmd.exe'
            $psi.Arguments = "/d /c `"`"$($file.FullName)`"`""
        }
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        try {
            $proc = [Diagnostics.Process]::Start($psi)
            $out = $proc.StandardOutput.ReadToEndAsync()
            $err = $proc.StandardError.ReadToEndAsync()
            if (-not $proc.WaitForExit($CustomScriptTimeoutSeconds * 1000)) {
                try { & taskkill.exe /T /F /PID $proc.Id 2>$null | Out-Null } catch { }
                try { $proc.Kill() } catch { }
                Write-AgentLog "$Label $($file.Name) took longer than $CustomScriptTimeoutSeconds seconds and was stopped." 'WARN'
                continue
            }
            $outText = if ($out.Wait(5000)) { $out.Result } else { '' }
            $errText = if ($err.Wait(5000)) { $err.Result } else { '' }
            if ($proc.ExitCode -ne 0) { Write-AgentLog "$Label $($file.Name) ended with exit code $($proc.ExitCode): $($errText.Trim())" 'WARN' }
            foreach ($line in ($outText -split "`r?`n")) {
                if ($line -match '^\s*#' -or $line -notmatch '^\s*([A-Za-z0-9_]{1,40})\s*=(.*)$') { continue }
                $name = $Matches[1].ToLowerInvariant()
                $value = $Matches[2].Trim()
                if ($value.Length -gt 1000) { $value = $value.Substring(0, 1000) }
                if (-not $Values.Contains($name) -and $Values.Count -ge 50) { continue }
                $Values[$name] = $value
            }
        } catch {
            Write-AgentLog "$Label $($file.Name) could not be run: $($_.Exception.Message)" 'WARN'
        }
    }
}

# Own values: the extensions from TopFeed (managed.d, only with -AllowExtensions), then the device's own scripts in
# custom.d, which win for the same name.
function Get-CustomValues {
    $dirs = @()
    if ($AllowExtensions -and (Test-Path $ManagedDir)) { $dirs += , @($ManagedDir, 'Extension') }
    if (Test-Path $CustomDir) { $dirs += , @($CustomDir, 'Own script') }
    if ($dirs.Count -eq 0) { return $null }
    if (-not (Test-Admin)) { Write-AgentLog "The scripts in custom.d and managed.d run only when the agent runs as SYSTEM or administrator." 'WARN'; return $null }
    if (-not (Invoke-Safely { Test-CustomDirSafe @($dirs | ForEach-Object { $_[0] }) })) {
        Write-AgentLog "$InstallDir or a script folder in it does not belong to SYSTEM or Administrators, or other users can change it; no scripts were run. Check what is in the folder; -Install closes folders that an administrator created." 'WARN'
        return $null
    }
    $values = [ordered]@{}
    foreach ($d in $dirs) { Invoke-ValueScripts $d[0] $d[1] $values }
    if ($values.Count -eq 0) { return $null }
    return $values
}

function Get-Inventory([bool]$WithSoftware) {
    $cs = Get-Cim Win32_ComputerSystem
    $csp = Get-Cim Win32_ComputerSystemProduct
    $bios = Get-Cim Win32_BIOS
    $enclosure = Get-Cim Win32_SystemEnclosure | Select-Object -First 1

    $manufacturer = if ($cs) { ([string]$cs.Manufacturer).Trim() } else { $null }
    $model = if ($cs) { ([string]$cs.Model).Trim() } else { $null }
    # Lenovo reports the machine type in Model and the readable name in Win32_ComputerSystemProduct.Version.
    if ($manufacturer -match 'LENOVO' -and $csp -and $csp.Version) { $model = ([string]$csp.Version).Trim() }

    $isVirtual = [bool]($model -match 'Virtual|VMware|KVM|QEMU|HVM domU' -or $manufacturer -match 'VMware|QEMU|Xen|innotek|Parallels' -or ($manufacturer -match 'Microsoft' -and $model -match 'Virtual'))
    $chassis = if ($enclosure) { Get-ChassisName @($enclosure.ChassisTypes) } else { $null }
    if ($isVirtual) { $chassis = 'virtual' }

    $vdi = $null
    if (Test-Path 'HKLM:\SOFTWARE\Citrix\VirtualDesktopAgent') { $vdi = 'citrix' }
    elseif (Test-Path 'HKLM:\SOFTWARE\VMware, Inc.\VMware VDM\Agent') { $vdi = 'horizon' }
    elseif (Invoke-Safely { Get-Service -Name RdAgent -ErrorAction Stop }) { $vdi = 'avd' }
    # Whether a VDI desktop is persistent cannot be read reliably from the machine: the admin says so (-NonPersistentVdi).
    if ($NonPersistentVdi) { $vdi = 'nonpersistent' }

    $hostname = if ($env:COMPUTERNAME) { $env:COMPUTERNAME } else { [Environment]::MachineName }
    if ($cs -and $cs.PartOfDomain -and $cs.Domain) { $hostname = "$($env:COMPUTERNAME).$($cs.Domain)".ToLowerInvariant() }

    $payload = [ordered]@{
        schema_version = $SchemaVersion
        agent_id       = Get-AgentId
        agent_version  = $AgentVersion
        collected_at   = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        hostname       = $hostname
        serial_number  = if ($bios) { ([string]$bios.SerialNumber).Trim() } else { $null }
        smbios_uuid    = if ($csp) { [string]$csp.UUID } else { $null }
        manufacturer   = $manufacturer
        model          = $model
        chassis_type   = $chassis
        is_virtual     = $isVirtual
        vdi            = $vdi
        os             = Get-OsInfo
        hardware       = Get-HardwareInfo
        security       = Get-SecurityInfo
        identity       = Get-IdentityInfo $cs
        network_adapters = @(Get-NetworkInfo)
        software_inventory_complete = $false
        all_user_profiles_enumerated = $false
        software       = $null
        custom_values  = Get-CustomValues
    }
    if ($WithSoftware) {
        $sw = Get-SoftwareInfo
        $payload.software = @($sw.items)
        $payload.software_inventory_complete = [bool]$sw.complete
        $payload.all_user_profiles_enumerated = [bool]$sw.all_profiles
    }
    return $payload
}

# ---------------------------------------------------------------------------------------------------------------------
# Sending
# ---------------------------------------------------------------------------------------------------------------------

function Disable-CertificateCheck {
    # PowerShell 7: the web cmdlets have their own switch. Windows PowerShell 5.1: a process-wide callback. Compiled
    # code, because a script block callback only works when the handshake runs on the PowerShell thread (true for the
    # one-liner's single synchronous download, not guaranteed for everything the agent does).
    if ($PSVersionTable.PSVersion.Major -ge 6) {
        $global:PSDefaultParameterValues['Invoke-WebRequest:SkipCertificateCheck'] = $true
        $global:PSDefaultParameterValues['Invoke-RestMethod:SkipCertificateCheck'] = $true
        return
    }
    if (-not ('TopFeedTrustAll' -as [type])) {
        Add-Type -TypeDefinition @'
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
public static class TopFeedTrustAll {
    public static bool Accept(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors) { return true; }
    public static RemoteCertificateValidationCallback Callback { get { return new RemoteCertificateValidationCallback(Accept); } }
}
'@
    }
    [Net.ServicePointManager]::ServerCertificateValidationCallback = [TopFeedTrustAll]::Callback
}

function Test-CertificateError([Exception]$Exception) {
    # Retrying does not help when the certificate is not trusted: Windows PowerShell reports a WebException with
    # TrustFailure, PowerShell 7 an AuthenticationException somewhere in the chain.
    for ($e = $Exception; $e; $e = $e.InnerException) {
        if ($e -is [System.Security.Authentication.AuthenticationException]) { return $true }
        if ($e -is [System.Net.WebException] -and $e.Status -eq [System.Net.WebExceptionStatus]::TrustFailure) { return $true }
    }
    return $false
}

# No redirects for an HTTPS address: Windows PowerShell 5.1 would follow one to plain HTTP and send the request there,
# with the agent's secret in its headers. TopFeed's agent endpoints do not redirect.
function Get-RedirectLimit([string]$Url) { if ($Url -match '^https://') { return 0 }; return 5 }

# One POST without retries. Returns @{ Code = <int, 0 on network error>; Text; Raw (bytes); Signature; Error; CertError }.
function Invoke-AgentPost([string]$Uri, [byte[]]$Body, [hashtable]$Headers, [int]$TimeoutSec = 60) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $code = 0; $text = $null; $raw = $null; $sig = $null; $err = $null; $cert = $false
    try {
        $r = Invoke-WebRequest -Uri $Uri -Method Post -Body $Body -ContentType 'application/json; charset=utf-8' -Headers $Headers -UseBasicParsing -TimeoutSec $TimeoutSec -MaximumRedirection (Get-RedirectLimit $Uri)
        $code = [int]$r.StatusCode
        $raw = $r.RawContentStream.ToArray()
        $text = [Text.Encoding]::UTF8.GetString($raw)
        $sig = Get-ResponseHeader $r 'X-TopFeed-Signature'
    } catch {
        if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
        $text = $_.ErrorDetails.Message
        if (-not $text -and $_.Exception.Response -and $_.Exception.Response -is [Net.HttpWebResponse]) {
            try {
                $stream = $_.Exception.Response.GetResponseStream()
                if ($stream) {
                    $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8)
                    $text = $reader.ReadToEnd()
                    $reader.Dispose()
                }
            } catch { }
        }
        $err = $_.Exception.Message
        if (-not $code) { $cert = Test-CertificateError $_.Exception }
    }
    return @{ Code = $code; Text = $text; Raw = $raw; Signature = $sig; Error = $err; CertError = $cert }
}

function Invoke-AgentRequest([string]$Uri, [string]$Json, [hashtable]$Headers) {
    # Returns @{ Code = <int, 0 on network error>; Status = <server status string>; Message = ... } with retries for
    # network errors, 429 and 5xx.
    $body = [Text.Encoding]::UTF8.GetBytes($Json)
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $p = Invoke-AgentPost $Uri $body $Headers 60
        $code = $p.Code; $text = $p.Text; $err = $p.Error
        if ($p.CertError) {
            $hint = "This device does not trust the certificate of $(([uri]$Uri).GetLeftPart([UriPartial]::Authority)) (for example a self-signed one). Install a certificate from a trusted CA on the server, add its CA to this device, or run the agent with -Insecure."
            return @{ Code = 0; Status = $null; Message = $hint; Bytes = $body.Length }
        }
        if ($code -ge 200 -and $code -lt 500 -and $code -ne 429) {
            $parsed = Invoke-Safely { $text | ConvertFrom-Json }
            $status = if ($parsed -and $parsed.status) { [string]$parsed.status } else { $null }
            $message = if ($parsed -and $parsed.message) { [string]$parsed.message } elseif ($parsed -and $parsed.detail) { [string]$parsed.detail } else { $text }
            return @{ Code = $code; Status = $status; Message = $message; Bytes = $body.Length }
        }
        $wait = [math]::Min(300, [math]::Pow(2, $attempt) * 15) + (Get-Random -Maximum 30)
        $reason = if ($code) { "HTTP $code" } else { $err }
        Write-AgentLog "Request to $Uri failed ($reason); attempt $attempt of 4" 'WARN'
        if ($attempt -lt 4) { Start-Sleep -Seconds $wait }
    }
    return @{ Code = 0; Status = $null; Message = 'server not reachable'; Bytes = $body.Length }
}

function Invoke-Enrollment([string]$BaseUrl, [string]$Key, [object]$Payload, [string]$Secret) {
    $request = [ordered]@{
        agent_id = $Payload.agent_id; secret = $Secret; hostname = $Payload.hostname; serial_number = $Payload.serial_number
        smbios_uuid = $Payload.smbios_uuid; manufacturer = $Payload.manufacturer; model = $Payload.model
        os_name = if ($Payload.os) { $Payload.os.name } else { $null }; agent_version = $AgentVersion
    }
    $headers = @{}
    if ($Key) { $headers['X-Enrollment-Key'] = $Key }
    return Invoke-AgentRequest "$($BaseUrl.TrimEnd('/'))/api/v1/agent/enroll" ($request | ConvertTo-Json -Compress) $headers
}

# Enrols if needed and sends the inventory. Returns $true when the server accepted it (also while waiting for approval).
function Send-Inventory([string]$BaseUrl, [string]$Key, [object]$Payload) {
    $json = $Payload | ConvertTo-Json -Depth 8 -Compress
    for ($round = 1; $round -le 2; $round++) {
        $secret = Read-AgentSecret
        if (-not $secret) {
            $secret = Get-RandomSecret
            $e = Invoke-Enrollment $BaseUrl $Key $Payload $secret
            if ($e.Code -ne 200) { Write-AgentLog "Registration failed (HTTP $($e.Code)): $($e.Message)" 'ERROR'; return $false }
            Save-AgentSecret $secret
            Clear-EnrollmentKey
            if ($e.Status -eq 'approved') { Write-AgentLog 'Registered and approved.' }
            else { Write-AgentLog 'Registered. An administrator has to approve this device in TopFeed (Agent approvals).' }
        }
        $headers = @{ 'X-Agent-Id' = $Payload.agent_id; 'X-Agent-Secret' = $secret }
        $r = Invoke-AgentRequest "$($BaseUrl.TrimEnd('/'))/api/v1/ingest/device" $json $headers
        switch ($r.Code) {
            202 {
                if ($r.Status -eq 'pending_approval') { Write-AgentLog "Inventory delivered ($([math]::Round($r.Bytes / 1KB)) KB). Waiting for approval by an administrator." }
                else { Write-AgentLog "Sent inventory ($([math]::Round($r.Bytes / 1KB)) KB): accepted." }
                return $true
            }
            401 {
                # Unknown or revoked credential: register again (a revoked device needs a new approval).
                Write-AgentLog "Credential not accepted ($($r.Status)); registering again." 'WARN'
                Clear-AgentSecret
                $Key = $null
                continue
            }
            403 { Write-AgentLog 'This device was rejected by an administrator. No inventory is accepted.' 'ERROR'; return $false }
            0 { Write-AgentLog 'Server not reachable; the next scheduled run tries again.' 'ERROR'; return $false }
            default { Write-AgentLog "Server rejected the inventory (HTTP $($r.Code)): $($r.Message)" 'ERROR'; return $false }
        }
    }
    return $false
}

# The enrollment key is only needed until the first successful registration.
function Clear-EnrollmentKey {
    if (-not (Test-Path $ConfigPath)) { return }
    $cfg = Invoke-Safely { Get-Content $ConfigPath -Raw | ConvertFrom-Json }
    if ($cfg -and $cfg.PSObject.Properties['enrollment_key']) {
        $cfg.PSObject.Properties.Remove('enrollment_key')
        $cfg | ConvertTo-Json | Set-Content -Path $ConfigPath -Encoding UTF8
    }
}

# ---------------------------------------------------------------------------------------------------------------------
# TopFeed's signature
# ---------------------------------------------------------------------------------------------------------------------

$ScriptContext = 'topfeed-agent-script-v1'
$CheckInContext = 'topfeed-agent-checkin-v1'

function Test-SigningKeyFormat([string]$Key) { return ($Key -and $Key -match '^[A-Za-z0-9+/]{100,2000}={0,2}$') }

# The key this installation trusts (saved by -Install, replaced only through an answer signed with the old key).
function Get-SigningKey {
    $cfg = Get-InstalledConfig
    if ($cfg -and $cfg.PSObject.Properties['signing_key'] -and (Test-SigningKeyFormat ([string]$cfg.signing_key))) { return [string]$cfg.signing_key }
    return $null
}

function Save-SigningKey([string]$Key) {
    if (-not (Test-SigningKeyFormat $Key) -or -not (Test-Path $ConfigPath)) { return }
    $cfg = Invoke-Safely { Get-Content $ConfigPath -Raw | ConvertFrom-Json }
    if (-not $cfg) { return }
    $cfg | Add-Member -NotePropertyName signing_key -NotePropertyValue $Key -Force
    $cfg | ConvertTo-Json | Set-Content -Path $ConfigPath -Encoding UTF8
}

# Same ID as TopFeed shows: the first 16 hex characters of the SHA-256 of the key.
function Get-KeyId([string]$Key) {
    if (-not (Test-SigningKeyFormat $Key)) { return '' }
    $sha = [Security.Cryptography.SHA256]::Create()
    return (ConvertTo-Hex $sha.ComputeHash([Convert]::FromBase64String($Key))).Substring(0, 16)
}

# Reads modulus and exponent from an RSA SubjectPublicKeyInfo. Windows PowerShell 5.1 (.NET Framework) cannot import
# that format itself.
function ConvertFrom-RsaPublicKey([byte[]]$Der) {
    $read = {
        param([int]$Pos, [int]$Tag)
        if ($Der[$Pos] -ne $Tag) { throw 'unexpected key format' }
        $Pos++
        $len = [int]$Der[$Pos]; $Pos++
        if ($len -band 0x80) {
            $n = $len -band 0x7f; $len = 0
            for ($i = 0; $i -lt $n; $i++) { $len = ($len * 256) + $Der[$Pos]; $Pos++ }
        }
        return @($Pos, $len)
    }
    $outer = & $read 0 0x30
    $alg = & $read $outer[0] 0x30
    $bits = & $read ($alg[0] + $alg[1]) 0x03
    $seq = & $read ($bits[0] + 1) 0x30
    $n = & $read $seq[0] 0x02
    $e = & $read ($n[0] + $n[1]) 0x02
    $modulus = [byte[]]$Der[$n[0]..($n[0] + $n[1] - 1)]
    if ($modulus[0] -eq 0) { $modulus = [byte[]]$modulus[1..($modulus.Length - 1)] }
    $p = New-Object Security.Cryptography.RSAParameters
    $p.Modulus = $modulus
    $p.Exponent = [byte[]]$Der[$e[0]..($e[0] + $e[1] - 1)]
    return $p
}

# True when $Signature (base64) is TopFeed's signature over the context line and $Data with $Key.
function Test-TopFeedSignature([string]$Key, [string]$Context, [byte[]]$Data, [string]$Signature) {
    if (-not (Test-SigningKeyFormat $Key) -or -not $Signature -or $Signature -notmatch '^[A-Za-z0-9+/]+={0,2}$' -or $null -eq $Data) { return $false }
    try {
        $prefix = [Text.Encoding]::ASCII.GetBytes("$Context`n")
        $message = New-Object byte[] ($prefix.Length + $Data.Length)
        [Array]::Copy($prefix, 0, $message, 0, $prefix.Length)
        [Array]::Copy($Data, 0, $message, $prefix.Length, $Data.Length)
        $sig = [Convert]::FromBase64String($Signature)
        $rsa = New-Object Security.Cryptography.RSACryptoServiceProvider
        $rsa.ImportParameters((ConvertFrom-RsaPublicKey ([Convert]::FromBase64String($Key))))
        return [bool]$rsa.VerifyData($message, 'SHA256', $sig)
    } catch {
        Write-Verbose "signature check failed: $($_.Exception.Message)"
        return $false
    }
}

# True only when the connection uses HTTPS with certificate verification enabled.
function Test-HttpsVerified([string]$Url, [bool]$SkipCertificateCheck) {
    return (-not $SkipCertificateCheck) -and ($Url -match '^https://')
}

# How this installation can replace itself, reported at check-in: with TopFeed's signature, only over a verified
# HTTPS connection, or not at all.
function Get-UpdateMode([bool]$SkipCertificateCheck, [string]$Url = '') {
    if (Get-SigningKey) { return 'signed' }
    if (Test-HttpsVerified $Url $SkipCertificateCheck) { return 'tls' }
    return 'none'
}

function Get-ResponseHeader([object]$Response, [string]$Name) {
    foreach ($k in @($Response.Headers.Keys)) { if ($k -eq $Name) { return [string](@($Response.Headers[$k]) | Select-Object -First 1) } }
    return $null
}

# ---------------------------------------------------------------------------------------------------------------------
# Check-in and update
# ---------------------------------------------------------------------------------------------------------------------

# Small local state of the installed agent: when the next check-in is due and when the last report went out
# (Unix seconds). Only used by scheduled runs.
function Get-AgentState {
    $s = $null
    if (Test-Path $StatePath) { $s = Invoke-Safely { Get-Content $StatePath -Raw | ConvertFrom-Json } }
    if (-not $s) { $s = [pscustomobject]@{} }
    return $s
}

function Save-AgentState([hashtable]$Changes) {
    $s = [ordered]@{}
    foreach ($p in (Get-AgentState).PSObject.Properties) { $s[$p.Name] = $p.Value }
    foreach ($k in $Changes.Keys) { $s[$k] = $Changes[$k] }
    Invoke-Safely { $s | ConvertTo-Json | Set-Content -Path $StatePath -Encoding UTF8 } | Out-Null
}

function Get-Now { [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() }

# The agent's own address first, then the other addresses TopFeed named at the last check-in (e.g. a reverse proxy).
function Get-ServerList([string]$BaseUrl) {
    $list = @($BaseUrl.TrimEnd('/'))
    $cfg = Get-InstalledConfig
    if ($cfg -and $cfg.PSObject.Properties['fallback_servers']) {
        foreach ($s in @($cfg.fallback_servers)) { if ($s -and $s -match '^https?://' -and $list -notcontains $s.TrimEnd('/')) { $list += $s.TrimEnd('/') } }
    }
    return $list
}

function Save-FallbackServers([string[]]$Servers) {
    if (-not (Test-Path $ConfigPath)) { return }
    $cfg = Invoke-Safely { Get-Content $ConfigPath -Raw | ConvertFrom-Json }
    if (-not $cfg) { return }
    $clean = @($Servers | Where-Object { $_ -match '^https?://[A-Za-z0-9.\-:\[\]/_]+$' } | Select-Object -First 5)
    $old = if ($cfg.PSObject.Properties['fallback_servers']) { @($cfg.fallback_servers) -join ' ' } else { '' }
    if ($old -eq ($clean -join ' ')) { return }
    $cfg | Add-Member -NotePropertyName fallback_servers -NotePropertyValue $clean -Force
    $cfg | ConvertTo-Json | Set-Content -Path $ConfigPath -Encoding UTF8
}

# Asks TopFeed whether a report or an update is due. Tries the addresses one after the other, one attempt each.
# With a saved TopFeed key an answer counts only when it is signed with that key and repeats this check-in's random
# value and the agent ID; otherwise the next address is tried. Returns @{ Code; Answer; Server }.
function Invoke-CheckIn([string[]]$Servers, [string]$AgentId, [string]$Secret, [bool]$SkipCertificateCheck) {
    $headers = @{ 'X-Agent-Id' = $AgentId; 'X-Agent-Secret' = $Secret }
    $key = Get-SigningKey
    foreach ($s in $Servers) {
        $nonce = ConvertTo-Hex ([guid]::NewGuid().ToByteArray())
        $json = [ordered]@{
            agent_version = $AgentVersion; server = $s; nonce = $nonce; key_id = (Get-KeyId $key); update_mode = (Get-UpdateMode $SkipCertificateCheck $s)
            platform = 'windows'; allow_update = [bool]$AllowUpdate; allow_extensions = [bool]$AllowExtensions
        } | ConvertTo-Json -Compress
        $r = Invoke-AgentPost "$s/api/v1/agent/checkin" ([Text.Encoding]::UTF8.GetBytes($json)) $headers 30
        if ($r.Code -eq 200) {
            $answer = Invoke-Safely { $r.Text | ConvertFrom-Json }
            $offered = if ($answer -and $answer.PSObject.Properties['signing_key']) { [string]$answer.signing_key } else { $null }
            # Without a saved key, only a verified HTTPS connection may hand one over (never plain HTTP or -Insecure).
            $trust = if ($key) { $key } elseif ((Test-HttpsVerified $s $SkipCertificateCheck) -and (Test-SigningKeyFormat $offered)) { $offered } else { $null }
            $valid = $false
            if ($trust) {
                $signed = $answer -and (Test-TopFeedSignature $trust $CheckInContext $r.Raw $r.Signature)
                $valid = $signed -and [string]$answer.nonce -eq $nonce -and [string]$answer.agent_id -eq $AgentId
                if (-not $valid -and $key) {
                    if ($signed) { Write-AgentLog "The answer from $s is signed by TopFeed but belongs to another check-in (played again?); it was ignored." 'WARN' }
                    else { Write-AgentLog "The answer from $s is not signed with the TopFeed key this agent trusts ($(Get-KeyId $key)); it was ignored. If TopFeed got a new key without a handover, run the install command again." 'WARN' }
                    continue
                }
                if ($valid -and (Test-SigningKeyFormat $offered) -and $offered -ne $key) {
                    Save-SigningKey $offered
                    if ($key) { Write-AgentLog "TopFeed has a new signing key; the agent now trusts $(Get-KeyId $offered)." }
                    else { Write-AgentLog "Saved TopFeed's signing key $(Get-KeyId $offered)." }
                }
            }
            return @{ Code = 200; Answer = $answer; Server = $s; Verified = [bool]$valid }
        }
        if ($r.Code) { return @{ Code = $r.Code; Answer = $null; Server = $s } }
        if ($r.CertError) { Write-AgentLog "Check-in at $s failed: this device does not trust the server certificate." 'WARN' }
    }
    return @{ Code = 0; Answer = $null; Server = $null }
}

function Test-OwnScheduleDue([object]$State, [int]$Hours) {
    if (-not $State.PSObject.Properties['last_report_at'] -or -not $State.last_report_at) { return $true }
    return ((Get-Now) - [long]$State.last_report_at) -ge ($Hours * 3600 - 300)
}

# Scheduled run: check in, then report only when TopFeed (or, without an answer, the agent's own interval) says so.
# Returns $null when nothing was due, otherwise the result of Send-Inventory.
function Invoke-ScheduledRun([string]$BaseUrl, [string]$Key, [int]$Hours, [bool]$SkipCertificateCheck) {
    $state = Get-AgentState
    $now = Get-Now
    # TopFeed may ask for fewer check-ins than the task runs; the task itself always runs every 10 minutes.
    if ($state.PSObject.Properties['next_check_at'] -and $state.next_check_at -and $now -lt [long]$state.next_check_at) { return $null }
    $target = $BaseUrl
    $secret = Read-AgentSecret
    if ($secret) {
        $c = Invoke-CheckIn (Get-ServerList $BaseUrl) (Get-AgentId) $secret $SkipCertificateCheck
        switch ($c.Code) {
            200 {
                $a = $c.Answer
                if (-not $a) { if (-not (Test-OwnScheduleDue $state $Hours)) { return $null }; break }
                $target = $c.Server
                if ($target -ne $BaseUrl.TrimEnd('/')) { Write-AgentLog "Reached TopFeed at $target ($BaseUrl did not answer)." }
                $minutes = if ($a.check_minutes) { [math]::Max($CheckInMinutes, [int]$a.check_minutes) } else { $CheckInMinutes }
                # Two minutes early: the task starts with a random delay, so a 10-minute rhythm must not skip runs.
                Save-AgentState @{ next_check_at = $now + $minutes * 60 - 120 }
                # Other addresses are kept (and later get the agent's secret) only from an answer TopFeed signed or that
                # came over a verified HTTPS connection, never from one anybody on the way could have written.
                if ($null -ne $a.servers -and ($c.Verified -or (Test-HttpsVerified $target $SkipCertificateCheck))) { Save-FallbackServers @($a.servers) }
                if ($c.Verified -and $a.PSObject.Properties['extensions'] -and $null -ne $a.extensions) { Sync-Extensions $target (Get-AgentId) $secret ([string]$a.extensions) }
                if ($a.update) {
                    if (-not $AllowUpdate) {
                        Write-AgentLog "TopFeed offers agent $($a.latest_version), but this device does not allow updates from TopFeed (-AllowUpdate). Run -Update on the device."
                    } elseif ((Get-UpdateMode $SkipCertificateCheck $target) -eq 'none') {
                        Write-AgentLog "TopFeed offers agent $($a.latest_version), but the certificate check is off and the agent has no TopFeed key, so it does not replace itself. Run the install command again." 'WARN'
                    } elseif (Update-Agent $target $true) { return $true }
                }
                if (-not $a.report) { return $null }
                Write-AgentLog "Report due: $($a.reason)."
            }
            401 { Write-AgentLog 'TopFeed does not know this agent (any more); registering again.' 'WARN' }
            403 { Write-AgentLog 'This device was rejected by an administrator. No inventory is accepted.' 'ERROR'; return $false }
            0 {
                if (-not (Test-OwnScheduleDue $state $Hours)) { return $null }
                Write-AgentLog "TopFeed not reachable for the check-in; reporting on the agent's own schedule (every $Hours h)."
            }
            default {
                # A server before TopFeed 0.5 has no check-in (404): the agent keeps its own schedule.
                if (-not (Test-OwnScheduleDue $state $Hours)) { return $null }
            }
        }
    }
    $payload = Get-Inventory (-not $NoSoftware)
    return (Send-Inventory $target $Key $payload)
}

# Brings managed.d in line with the list in a signed check-in answer ("name:sha256;..."): downloads new and changed
# extensions, checks each against its SHA-256 from the signed list, and removes the ones no longer listed.
function Sync-Extensions([string]$BaseUrl, [string]$AgentId, [string]$Secret, [string]$Manifest) {
    if (-not $AllowExtensions) { return }
    $wanted = [ordered]@{}
    foreach ($entry in ($Manifest -split ';')) {
        if ($entry -match '^([a-z0-9][a-z0-9_-]{0,39}):([0-9a-f]{64})$' -and $wanted.Count -lt 50) { $wanted[$Matches[1]] = $Matches[2] }
    }
    if (-not (Test-Path $ManagedDir)) { New-Item -ItemType Directory -Path $ManagedDir -Force | Out-Null }
    $sha = [Security.Cryptography.SHA256]::Create()
    foreach ($name in $wanted.Keys) {
        $path = Join-Path $ManagedDir "$name.ps1"
        if ((Test-Path $path) -and (ConvertTo-Hex $sha.ComputeHash([IO.File]::ReadAllBytes($path))) -eq $wanted[$name]) { continue }
        try {
            $r = Invoke-WebRequest -Uri "$($BaseUrl.TrimEnd('/'))/api/v1/agent/extensions/$name" -Headers @{ 'X-Agent-Id' = $AgentId; 'X-Agent-Secret' = $Secret } -UseBasicParsing -TimeoutSec 60 -MaximumRedirection (Get-RedirectLimit $BaseUrl)
            $bytes = $r.RawContentStream.ToArray()
        } catch { Write-AgentLog "Extension $name could not be downloaded: $($_.Exception.Message)" 'WARN'; continue }
        if ((ConvertTo-Hex $sha.ComputeHash($bytes)) -ne $wanted[$name]) { Write-AgentLog "Extension $name does not match the signed list from TopFeed; it was not installed." 'WARN'; continue }
        $existed = Test-Path $path
        [IO.File]::WriteAllBytes($path, $bytes)
        Write-AgentLog "Extension $name $(if ($existed) { 'updated' } else { 'installed' })."
    }
    foreach ($file in @(Get-ChildItem -Path $ManagedDir -File -ErrorAction SilentlyContinue)) {
        if ($file.Extension -ne '.ps1' -or -not $wanted.Contains($file.BaseName)) {
            Remove-Item $file.FullName -Force
            Write-AgentLog "Extension $($file.BaseName) removed."
        }
    }
}

# Downloads the agent script from TopFeed. With a TopFeed key the download must carry TopFeed's signature with that
# key; it must be a valid agent script (version line, syntax). Returns @{ Bytes; Version }, or @{ Error = <why not> }.
function Get-AgentScript([string]$BaseUrl, [string]$Key) {
    $url = "$($BaseUrl.TrimEnd('/'))/agent/windows"
    if ($Key) { $url += "?key=$(Get-KeyId $Key)" }
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    try {
        $r = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 60 -MaximumRedirection (Get-RedirectLimit $url)
        $bytes = $r.RawContentStream.ToArray()
        $signature = Get-ResponseHeader $r 'X-TopFeed-Signature'
    } catch { return @{ Error = "Downloading the agent from $BaseUrl failed: $($_.Exception.Message)" } }
    if ($Key -and -not (Test-TopFeedSignature $Key $ScriptContext $bytes $signature)) {
        return @{ Error = "The downloaded agent is not signed with the TopFeed key this agent trusts ($(Get-KeyId $Key)); nothing was changed." }
    }
    $text = [Text.Encoding]::UTF8.GetString($bytes)
    $m = [regex]::Match($text, "(?m)^\`$AgentVersion = '([0-9.]+)'")
    $errors = $null
    [void][Management.Automation.Language.Parser]::ParseInput($text, [ref]$null, [ref]$errors)
    if (-not $m.Success -or @($errors).Count -gt 0) {
        return @{ Error = 'The downloaded file is not a valid TopFeed agent script; nothing was changed.' }
    }
    return @{ Bytes = $bytes; Version = $m.Groups[1].Value }
}

# Replaces the installed script with the one TopFeed hands out and installs it again with the same settings; the new
# script then sends a report. With a saved TopFeed key the download must carry TopFeed's signature with that key, and
# it must not be older than the running script (an automatic update needs a newer one). Returns $true when the new
# script is in place.
function Update-Agent([string]$BaseUrl, [bool]$Automatic = $false) {
    if (-not (Test-Admin)) { throw 'Updating needs an elevated PowerShell (Run as administrator).' }
    $installed = Get-InstalledConfig
    if (-not $installed) { throw "The agent is not installed on this device ($ConfigPath is missing). Install it with -Install." }
    $target = Join-Path $InstallDir 'topfeed-agent.ps1'
    $new = Join-Path $InstallDir 'topfeed-agent.new.ps1'
    $download = Get-AgentScript $BaseUrl (Get-SigningKey)
    if ($download.Error) { Write-AgentLog $download.Error 'ERROR'; return $false }
    $bytes = $download.Bytes
    $version = $download.Version
    if ([version]$version -lt [version]$AgentVersion -or ($Automatic -and [version]$version -le [version]$AgentVersion)) {
        Write-AgentLog "TopFeed hands out agent $version, not newer than this one ($AgentVersion); nothing was changed." 'WARN'
        return $false
    }
    [IO.File]::WriteAllBytes($new, $bytes)
    Write-AgentLog "Updating the agent from $AgentVersion to $version."
    $hours = if ($installed.interval_hours) { [int]$installed.interval_hours } else { 4 }
    $argList = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $new, '-Install', '-Server', [string]$installed.server, '-IntervalHours', [string]$hours)
    if ($installed.PSObject.Properties['insecure'] -and $installed.insecure) { $argList += '-Insecure' }
    if ($installed.PSObject.Properties['no_software'] -and $installed.no_software) { $argList += '-NoSoftware' }
    if ($installed.PSObject.Properties['non_persistent_vdi'] -and $installed.non_persistent_vdi) { $argList += '-NonPersistentVdi' }
    if ($AllowUpdate) { $argList += '-AllowUpdate' } else { $argList += '-AllowUpdate:$false' }
    if ($AllowExtensions) { $argList += '-AllowExtensions' } else { $argList += '-AllowExtensions:$false' }
    $ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    & $ps @argList
    Remove-Item $new -Force -ErrorAction SilentlyContinue
    $now = Invoke-Safely { Get-Content $target -Raw }
    if ($now -and [regex]::IsMatch($now, "(?m)^\`$AgentVersion = '$([regex]::Escape($version))'")) { Write-AgentLog "Agent $version is installed."; return $true }
    Write-AgentLog 'The update did not complete; the previous script stays installed. See the lines above.' 'ERROR'
    return $false
}

# ---------------------------------------------------------------------------------------------------------------------
# Install / uninstall
# ---------------------------------------------------------------------------------------------------------------------

function Install-Agent([string]$BaseUrl, [string]$Key, [int]$Hours, [bool]$SkipCertificateCheck) {
    if (-not (Test-Admin)) { throw 'Installing needs an elevated PowerShell (Run as administrator).' }
    if (-not (Test-Path -LiteralPath $InstallDir)) { New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null }
    if ((Get-Item -LiteralPath $InstallDir -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Refusing to install into reparse point / junction: $InstallDir"
    }
    # Every user may create folders in %ProgramData%. A folder, script, configuration or link another user put there
    # beforehand is not taken over: checked before owner or permissions are touched, because afterwards it would look
    # like the agent's own. An earlier installation passes (it belongs to SYSTEM or Administrators alone).
    $foreignText = 'does not belong to SYSTEM or Administrators, can be changed by other users or is a link, so it is not from an installation of the agent and nothing was installed. Check it and remove it (if it is yours: set its owner to Administrators and reset its permissions), then install again.'
    $foreign = Find-UnsafeInstallItem $false
    if ($foreign) { throw "$foreign $foreignText" }
    # Owner Administrators, and a new access list with only SYSTEM and Administrators (full control, inherited below).
    # The whole list is replaced, so entries of a folder an administrator created beforehand do not survive; everything
    # inside then only inherits it. Only the folder gets the new owner: what is inside already has a trusted one, and
    # a file someone slips in before the folder is closed must keep its owner to be found below.
    & icacls.exe $InstallDir /setowner '*S-1-5-32-544' /C /L | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed to set ownership on $InstallDir (icacls exit $LASTEXITCODE)." }
    $admins = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetOwner($admins)
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @((New-Object System.Security.Principal.SecurityIdentifier('S-1-5-18')), $admins)) {
        $acl.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
    }
    Set-Acl -LiteralPath $InstallDir -AclObject $acl -ErrorAction Stop
    if (Get-ChildItem -LiteralPath $InstallDir -Force -ErrorAction SilentlyContinue | Select-Object -First 1) {
        & icacls.exe (Join-Path $InstallDir '*') /reset /T /C /L | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Failed to reset permissions below $InstallDir (icacls exit $LASTEXITCODE)." }
    }
    # Now nobody else can write here. Everything, folders included, must be SYSTEM's and Administrators' alone.
    $foreign = Find-UnsafeInstallItem $true
    if ($foreign) { throw "$foreign $foreignText" }

    $target = Join-Path $InstallDir 'topfeed-agent.ps1'
    if ($PSCommandPath -and (Test-Path $PSCommandPath)) {
        if ((Resolve-Path $PSCommandPath).Path -ne $target) { Copy-Item $PSCommandPath $target -Force }
    } else {
        # Started via irm | iex: fetch the script from the server. With a TopFeed key (the one in this script, else the
        # saved one) the download must be signed with it.
        $scriptKey = Get-Placeholder $ConfiguredSigningKey
        if (-not (Test-SigningKeyFormat $scriptKey)) { $scriptKey = Get-SigningKey }
        $download = Get-AgentScript $BaseUrl $scriptKey
        if ($download.Error) { throw $download.Error }
        [IO.File]::WriteAllBytes($target, $download.Bytes)
    }

    $previous = Get-InstalledConfig
    $cfg = [ordered]@{
        server         = $BaseUrl.TrimEnd('/')
        interval_hours = $Hours
        installed_at   = (Get-Date).ToUniversalTime().ToString('o')
    }
    # Learned from TopFeed at check-ins; kept so an update does not forget them.
    if ($previous -and $previous.PSObject.Properties['fallback_servers']) { $cfg.fallback_servers = @($previous.fallback_servers) }
    # TopFeed's signing key: the one in this script (an update only runs a script signed with the saved key), else the
    # saved one.
    $signingKey = Get-Placeholder $ConfiguredSigningKey
    if (-not (Test-SigningKeyFormat $signingKey) -and $previous -and $previous.PSObject.Properties['signing_key']) { $signingKey = [string]$previous.signing_key }
    if (Test-SigningKeyFormat $signingKey) { $cfg.signing_key = $signingKey }
    if ($SkipCertificateCheck) { $cfg.insecure = $true }
    if ($NoSoftware) { $cfg.no_software = $true }
    if ($NonPersistentVdi) { $cfg.non_persistent_vdi = $true }
    # Written in any case, so a later update can tell "off" from "installed before the switch existed".
    $cfg.allow_update = [bool]$AllowUpdate
    $cfg.allow_extensions = [bool]$AllowExtensions
    # Kept only until the first registration succeeds (removed by Clear-EnrollmentKey).
    if ($Key -and -not (Read-AgentSecret)) { $cfg.enrollment_key = Protect-Secret $Key }
    $cfg | ConvertTo-Json | Set-Content -Path $ConfigPath -Encoding UTF8
    [void](Get-AgentId)

    $ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    # Every 10 minutes a check-in; TopFeed decides when the full report is due.
    $action = New-ScheduledTaskAction -Execute $ps -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$target`" -Scheduled"
    $repeat = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes($CheckInMinutes) -RepetitionInterval (New-TimeSpan -Minutes $CheckInMinutes) -RandomDelay (New-TimeSpan -Minutes 2)
    $boot = New-ScheduledTaskTrigger -AtStartup
    $boot.Delay = 'PT5M'
    $principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-18' -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 30) -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger @($repeat, $boot) -Principal $principal -Settings $settings -Description 'Sends device inventory to TopFeed.' -Force | Out-Null
    Write-AgentLog "Installed agent $AgentVersion to $InstallDir; scheduled task '$TaskName' checks in with TopFeed every $CheckInMinutes minutes as SYSTEM (own report interval if TopFeed cannot be asked: $Hours h)."
    if ($cfg.Contains('signing_key')) { Write-AgentLog "The agent trusts TopFeed's signing key $(Get-KeyId $cfg.signing_key)." }
    else { Write-AgentLog 'No TopFeed signing key in this script; the agent gets it at its first check-in over a verified HTTPS connection.' }
    Write-AgentLog "Updates started by TopFeed: $(if ($AllowUpdate) { 'allowed' } else { 'not allowed (-AllowUpdate)' }). Extensions from TopFeed: $(if ($AllowExtensions) { 'allowed' } else { 'not allowed (-AllowExtensions)' })."
    if (-not $AllowExtensions -and (Test-Path $ManagedDir)) { Remove-Item $ManagedDir -Recurse -Force }
}

function Uninstall-Agent {
    if (-not (Test-Admin)) { throw 'Uninstalling needs an elevated PowerShell (Run as administrator).' }
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) { Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false }
    if (Test-Path $InstallDir) { Remove-Item $InstallDir -Recurse -Force }
    Write-Host 'TopFeed agent removed.'
}

# ---------------------------------------------------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------------------------------------------------

# Parameters win over environment variables, then the installed config, then the configuration block above.
$installed = Get-InstalledConfig
if (-not $Server) { $Server = $env:TOPFEED_SERVER }
if (-not $Server -and $installed) { $Server = $installed.server }
if (-not $Server) { $Server = Get-Placeholder $ConfiguredServer }
if (-not $EnrollmentKey) { $EnrollmentKey = $env:TOPFEED_ENROLLMENT_KEY }
if (-not $EnrollmentKey) { $EnrollmentKey = $env:TOPFEED_API_KEY }
if (-not $EnrollmentKey -and $installed -and $installed.enrollment_key) { $EnrollmentKey = Invoke-Safely { Unprotect-Secret $installed.enrollment_key } }
if (-not $EnrollmentKey) { $EnrollmentKey = Get-Placeholder $ConfiguredEnrollmentKey }
if ($IntervalHours -eq 0 -and $env:TOPFEED_INTERVAL_HOURS) { $IntervalHours = [int]$env:TOPFEED_INTERVAL_HOURS }
if ($IntervalHours -eq 0 -and $installed -and $installed.interval_hours) { $IntervalHours = [int]$installed.interval_hours }
if ($IntervalHours -eq 0) { $IntervalHours = 4 }
if ($IntervalHours -lt 1 -or $IntervalHours -gt 24) { throw 'IntervalHours must be between 1 and 24.' }
if ($env:TOPFEED_DRY_RUN -eq '1') { $DryRun = [switch]$true }
if ($env:TOPFEED_NO_SOFTWARE -eq '1') { $NoSoftware = [switch]$true }
if ($env:TOPFEED_NON_PERSISTENT_VDI -eq '1') { $NonPersistentVdi = [switch]$true }
# Remembered by -Install: scheduled runs start the script without parameters.
if (-not $Install -and $installed) {
    if ($installed.PSObject.Properties['no_software'] -and $installed.no_software) { $NoSoftware = [switch]$true }
    if ($installed.PSObject.Properties['non_persistent_vdi'] -and $installed.non_persistent_vdi) { $NonPersistentVdi = [switch]$true }
}

# Started via "irm | iex" without parameters: install when elevated, otherwise report once.
$action = 'run'
if ($Uninstall) { $action = 'uninstall' } elseif ($Update) { $action = 'update' } elseif ($Install) { $action = 'install' }
elseif ($Scheduled) { $action = 'scheduled' }
elseif ($env:TOPFEED_ACTION) { $action = $env:TOPFEED_ACTION.ToLowerInvariant() }
elseif (-not $PSCommandPath -and -not $installed -and -not $DryRun -and (Test-Admin)) { $action = 'install' }

# An explicit -Insecure or -Insecure:$false wins, then TOPFEED_INSECURE (1 or 0), then the value written into the script,
# then the installed setting (scheduled runs only; a new install without -Insecure switches it off again).
if (-not $PSBoundParameters.ContainsKey('Insecure')) {
    if ($env:TOPFEED_INSECURE -eq '1') { $Insecure = [switch]$true }
    elseif ($env:TOPFEED_INSECURE -ne '0') {
        if ((Get-Placeholder $ConfiguredInsecure) -eq '1') { $Insecure = [switch]$true }
        elseif ($action -ne 'install' -and $installed -and $installed.PSObject.Properties['insecure'] -and $installed.insecure) { $Insecure = [switch]$true }
    }
}
# -AllowUpdate / -AllowExtensions: an explicit switch (also :$false) wins, then TOPFEED_ALLOW_* (1 or 0), then the value
# written into the script, then the installed setting (not for -Install: a new installation decides again). One
# exception: an update started by an agent before 1.5 (which does not pass the switch) keeps updates allowed, because
# that agent allowed them.
function Resolve-Allow([string]$Name, [string]$EnvValue, [string]$Configured, [string]$ConfigKey) {
    if ($script:BoundSwitches.ContainsKey($Name)) { return [bool]$script:BoundSwitches[$Name] }
    if ($EnvValue -eq '1') { return $true }
    if ($EnvValue -eq '0') { return $false }
    if ((Get-Placeholder $Configured) -eq '1') { return $true }
    if ($installed -and $installed.PSObject.Properties[$ConfigKey]) { return ($action -ne 'install' -and [bool]$installed.$ConfigKey) }
    if ($ConfigKey -eq 'allow_update' -and $installed -and $action -eq 'install' -and $PSCommandPath -and (Split-Path $PSCommandPath -Leaf) -eq 'topfeed-agent.new.ps1') { return $true }
    return $false
}
$script:BoundSwitches = @{}
foreach ($n in 'AllowUpdate', 'AllowExtensions') { if ($PSBoundParameters.ContainsKey($n)) { $script:BoundSwitches[$n] = [bool]$PSBoundParameters[$n] } }
$AllowUpdate = [switch](Resolve-Allow 'AllowUpdate' $env:TOPFEED_ALLOW_UPDATE $ConfiguredAllowUpdate 'allow_update')
$AllowExtensions = [switch](Resolve-Allow 'AllowExtensions' $env:TOPFEED_ALLOW_EXTENSIONS $ConfiguredAllowExtensions 'allow_extensions')

if ($Insecure -and $action -ne 'uninstall') {
    Disable-CertificateCheck
    Write-AgentLog 'The server certificate is not verified (-Insecure). Install a trusted certificate on the server and remove this option.' 'WARN'
}

try {
    switch ($action) {
        'uninstall' { Uninstall-Agent; return }
        'update' {
            if (-not $Server) { throw 'The server is required: -Server https://... (or TOPFEED_SERVER).' }
            if (-not (Update-Agent $Server) -and $PSCommandPath) { exit 1 }
            return
        }
        'scheduled' {
            if (-not $Server) { throw 'The server is required: -Server https://... (or TOPFEED_SERVER).' }
            $result = Invoke-ScheduledRun $Server $EnrollmentKey $IntervalHours ([bool]$Insecure)
            if ($result -eq $true) { Save-AgentState @{ last_report_at = (Get-Now) } }
            if ($result -eq $false) { exit 1 }
            return
        }
        'install' {
            if (-not $Server) { throw 'The server is required: -Server https://... (or TOPFEED_SERVER).' }
            Install-Agent $Server $EnrollmentKey $IntervalHours ([bool]$Insecure)
        }
    }

    $payload = Get-Inventory (-not $NoSoftware)
    if ($DryRun) {
        $payload | ConvertTo-Json -Depth 8
        Write-Host "Dry run: nothing was sent. Software entries: $(@($payload.software).Count), adapters: $(@($payload.network_adapters).Count)."
        return
    }
    if (-not $Server) { throw 'The server is required: -Server https://... (or TOPFEED_SERVER).' }
    if ($Server -notmatch '^https://' -and $Server -notmatch '^http://(localhost|127\.0\.0\.1)(:|/|$)') {
        Write-AgentLog 'The server URL does not use HTTPS; the agent secret is sent unencrypted.' 'WARN'
    }
    if (Send-Inventory $Server $EnrollmentKey $payload) { if (Test-Path $ConfigPath) { Save-AgentState @{ last_report_at = (Get-Now) } } }
    elseif ($PSCommandPath) { exit 1 }
} catch {
    Write-AgentLog $_.Exception.Message 'ERROR'
    if ($PSCommandPath) { exit 1 }
}
