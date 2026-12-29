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
         TOPFEED_ALLOW_UPDATE=1, TOPFEED_ALLOW_EXTENSIONS=1, TOPFEED_COLLECT_ACCESS=1, TOPFEED_ACTION=install|run|uninstall.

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
.PARAMETER Install       Install to %ProgramData%\TopFeed and register a scheduled task running as SYSTEM. The folder is
                         always a new one that only SYSTEM and Administrators can open; what an earlier installation
                         left (settings, agent ID and secret, custom.d, log) is copied into it.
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
.PARAMETER CollectAccess Collect accounts and access: local accounts, members of Administrators, Remote Desktop Users and
                         Remote Management Users, user profiles, the SSH keys that may log on (fingerprints, never the
                         keys), RDP, SSH, WinRM and the firewall. Only sent while TopFeed takes them as well. Off by
                         default. Remembered by -Install.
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
    [switch]$CollectAccess,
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
# Set to '1' to allow updates started by TopFeed (same as -AllowUpdate) and extensions from TopFeed (-AllowExtensions),
# and to collect accounts and access (-CollectAccess).
$ConfiguredAllowUpdate = '__TOPFEED_ALLOW_UPDATE__'
$ConfiguredAllowExtensions = '__TOPFEED_ALLOW_EXTENSIONS__'
$ConfiguredCollectAccess = '__TOPFEED_COLLECT_ACCESS__'
# ---------------------------------------------------------------------------------------------------------------------

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 can serialize arrays as {"value":[...],"Count":n}; this removes the cause.
if ($PSVersionTable.PSVersion.Major -lt 6) { Remove-TypeData System.Array -ErrorAction SilentlyContinue }
$AgentVersion = '1.10.0'
$SchemaVersion = '1.0'
$InstallDir = Join-Path $(if ($env:ProgramData) { $env:ProgramData } else { [IO.Path]::GetTempPath() }) 'TopFeed'
$ConfigPath = Join-Path $InstallDir 'config.json'
$StatePath = Join-Path $InstallDir 'state.json'
$LogPath = Join-Path $InstallDir 'agent.log'
# Warnings and errors of the installed agent, kept until a report takes them to TopFeed (agent 1.8 and later).
$NotesPath = Join-Path $InstallDir 'notes.json'
$MaxNotes = 20
$CustomDir = Join-Path $InstallDir 'custom.d'
# Extensions from TopFeed (only with -AllowExtensions); managed by the agent, do not put own scripts here.
$ManagedDir = Join-Path $InstallDir 'managed.d'
$CustomScriptTimeoutSeconds = 60
$TaskName = 'TopFeed Agent'
$CheckInMinutes = 10

# ---------------------------------------------------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------------------------------------------------

# -Transient: a problem that solves itself (the server did not answer, a request is tried again). It goes to the log, but
# not to TopFeed: TopFeed sees from the check-ins and reports when a device does not reach it.
function Write-AgentLog {
    param([string]$Message, [string]$Level = 'INFO', [switch]$Transient)
    $line = '{0} [{1}] {2}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'), $Level, $Message
    if ($Level -eq 'ERROR') { Write-Warning $Message } else { Write-Host $line }
    try {
        if ((Test-Path $InstallDir) -and (Test-InstallItemTrusted $LogPath)) {
            if ((Test-Path $LogPath) -and (Get-Item $LogPath).Length -gt 1MB) { Move-Item $LogPath "$LogPath.1" -Force }
            Add-Content -Path $LogPath -Value $line -Encoding UTF8
        }
    } catch { }
    if ($Level -in 'WARN', 'ERROR' -and -not $Transient) { Add-AgentNote $Level $Message }
}

# The notes kept for TopFeed: level, message, first and last time, how often. Only for the installed agent, whose
# folder only SYSTEM and Administrators control; a run by hand without elevation keeps none.
function Get-AgentNotes {
    if (-not (Test-Path -LiteralPath $NotesPath) -or -not (Test-InstallItemTrusted $NotesPath)) { return @() }
    $notes = Invoke-Safely { Get-Content -LiteralPath $NotesPath -Raw | ConvertFrom-Json }
    # PowerShell 7 reads the times as dates; they are kept and compared as UTC text.
    return @($notes | Where-Object { $_ -and $_.message -and $_.level } | ForEach-Object {
        # A dictionary, not a [pscustomobject]: Repair-PlainValues turns any other object into its text ("@{level=...}").
        [ordered]@{ level = [string]$_.level; message = [string]$_.message; first_at = (ConvertTo-NoteTime $_.first_at); last_at = (ConvertTo-NoteTime $_.last_at); count = [int]$_.count }
    })
}

function ConvertTo-NoteTime($Value) {
    if ($Value -is [DateTime]) { return $Value.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ') }
    return [string]$Value
}

function Get-NoteKey([string]$Level, [string]$Message) { return $Level.ToLowerInvariant() + '|' + ($Message -replace '\d+', '#') }

# The same message again (numbers aside: sizes, attempts, times) counts up instead of adding a note; at most $MaxNotes
# are kept, the most recent ones.
function Add-AgentNote([string]$Level, [string]$Message) {
    try {
        if (-not (Test-Admin) -or -not (Test-Path -LiteralPath $InstallDir) -or -not (Test-InstallItemTrusted $NotesPath)) { return }
        $text = ($Message -replace '\s+', ' ').Trim()
        if ($text.Length -gt 500) { $text = $text.Substring(0, 497) + '...' }
        $level = $Level.ToLowerInvariant()
        $key = Get-NoteKey $level $text
        $now = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        $notes = [System.Collections.ArrayList]@()
        $found = $false
        foreach ($n in (Get-AgentNotes)) {
            if (-not $found -and (Get-NoteKey ([string]$n.level) ([string]$n.message)) -eq $key) {
                $n = [ordered]@{ level = $level; message = $text; first_at = [string]$n.first_at; last_at = $now; count = [int]$n.count + 1 }
                $found = $true
            }
            [void]$notes.Add($n)
        }
        if (-not $found) { [void]$notes.Add([ordered]@{ level = $level; message = $text; first_at = $now; last_at = $now; count = 1 }) }
        $keep = @($notes | Sort-Object { [string]$_.last_at } -Descending | Select-Object -First $MaxNotes)
        Set-Content -LiteralPath $NotesPath -Value (ConvertTo-Json -InputObject $keep -Depth 3 -Compress) -Encoding UTF8
    } catch { }
}

# After TopFeed accepted a report: the notes it took along are dropped, newer ones stay for the next report.
function Clear-AgentNotes([string]$Until) {
    try {
        if (-not $Until -or -not (Test-Path -LiteralPath $NotesPath) -or -not (Test-InstallItemTrusted $NotesPath)) { return }
        $left = @(Get-AgentNotes | Where-Object { [string]$_.last_at -gt $Until })
        if ($left.Count -eq 0) { Remove-Item -LiteralPath $NotesPath -Force }
        else { Set-Content -LiteralPath $NotesPath -Value (ConvertTo-Json -InputObject $left -Depth 3 -Compress) -Encoding UTF8 }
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
    # One argument: inside a method call a comma separates arguments, so "-replace 'x', ''" would pass two.
    $data = [Convert]::FromBase64String($(if ($Protected.StartsWith('dpapi:')) { $Protected.Substring(6) } else { $Protected }))
    return [Text.Encoding]::UTF8.GetString([Security.Cryptography.ProtectedData]::Unprotect($data, $null, (Get-DpapiScope)))
}

# Every user may create folders in %ProgramData%, also a "TopFeed" folder with a configuration, scripts or links in it
# before the agent is installed, and may keep such a folder open while an administrator takes it over. So the agent
# uses $InstallDir only when it is sealed (owner SYSTEM or Administrators, an access list of its own with nothing but
# full control for these two), and -Install never keeps an existing folder: it creates a new one with exactly that
# descriptor and puts it in place of the old one (Install-AgentFolder).
$SystemSid = 'S-1-5-18'
$AdminsSid = 'S-1-5-32-544'
$TrustedSids = @($SystemSid, $AdminsSid, 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')   # + TrustedInstaller
# Owner Administrators; protected access list: SYSTEM and Administrators full control, inherited by everything inside.
$SealedSddl = 'O:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)'
# FileSystemRights write/delete/permission bits plus raw GenericWrite (0x40000000) and GenericAll (0x10000000).
$WriteMask = [int64]0x500D0156

# Owner and access list as they are stored, entry by entry. (Get-Acl's .Access leaves out conditional entries, so a
# check built on it can miss a right.) Returns @{ Owner; HasDacl; Protected; Aces = @{ Type; Mask; Sid } }; Type is the
# raw entry type: 0 allow, 1 deny, anything else is conditional, object-specific or unknown.
function ConvertTo-PlainDescriptor([object]$Security) {
    $raw = New-Object System.Security.AccessControl.RawSecurityDescriptor($Security.GetSecurityDescriptorBinaryForm(), 0)
    $aces = @()
    $dacl = $raw.DiscretionaryAcl
    if ($null -ne $dacl) {
        foreach ($ace in $dacl) {
            $mask = $null; $sid = $null
            if ($ace -is [System.Security.AccessControl.KnownAce]) {
                $mask = [int64]$ace.AccessMask -band [int64]4294967295
                $sid = $ace.SecurityIdentifier.Value
            }
            $aces += [pscustomobject]@{ Type = [int]$ace.AceType; Mask = $mask; Sid = $sid }
        }
    }
    $flags = $raw.ControlFlags
    return [pscustomobject]@{
        Owner     = if ($raw.Owner) { $raw.Owner.Value } else { $null }
        HasDacl   = [bool](($null -ne $dacl) -and ($flags -band [System.Security.AccessControl.ControlFlags]::DiscretionaryAclPresent))
        Protected = [bool]($flags -band [System.Security.AccessControl.ControlFlags]::DiscretionaryAclProtected)
        Aces      = $aces
    }
}

function Get-PathDescriptor([string]$Path) {
    return ConvertTo-PlainDescriptor (Get-Acl -LiteralPath $Path -ErrorAction Stop)
}

# Sealed: what the installation sets on its folder. Owner SYSTEM or Administrators, an access list that does not
# inherit from above, and in it only plain allow entries for SYSTEM and Administrators.
function Test-DescriptorSealed([object]$Descriptor) {
    if (-not $Descriptor -or -not $Descriptor.HasDacl -or -not $Descriptor.Protected) { return $false }
    if (@($SystemSid, $AdminsSid) -notcontains $Descriptor.Owner) { return $false }
    if (@($Descriptor.Aces).Count -eq 0) { return $false }
    foreach ($ace in @($Descriptor.Aces)) {
        if ($ace.Type -ne 0 -or @($SystemSid, $AdminsSid) -notcontains $ace.Sid) { return $false }
    }
    return $true
}

# Trusted: owner SYSTEM, Administrators or TrustedInstaller, and no entry lets anyone else write, delete or change
# permissions. Deny entries only take rights away; every other kind of entry (conditional, unknown) is refused.
function Test-DescriptorTrusted([object]$Descriptor) {
    if (-not $Descriptor -or -not $Descriptor.HasDacl) { return $false }
    if ($TrustedSids -notcontains $Descriptor.Owner) { return $false }
    foreach ($ace in @($Descriptor.Aces)) {
        if ($ace.Type -eq 1) { continue }
        if ($ace.Type -ne 0 -or $null -eq $ace.Mask) { return $false }
        if (($ace.Mask -band $WriteMask) -ne 0 -and $TrustedSids -notcontains $ace.Sid) { return $false }
    }
    return $true
}

# A file or folder SYSTEM and Administrators control alone, and no link. The scripts in custom.d run as SYSTEM, so
# each of them and its folder must pass.
function Test-PathSafe([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { return $false }
    return (Test-DescriptorTrusted (Get-PathDescriptor $Path))
}

# True when $Path is a real folder (no link) with the sealed descriptor.
function Test-FolderSealed([string]$Path) {
    try {
        $attributes = [IO.File]::GetAttributes($Path)
        if (-not ($attributes -band [IO.FileAttributes]::Directory) -or ($attributes -band [IO.FileAttributes]::ReparsePoint)) { return $false }
        return (Test-DescriptorSealed (Get-PathDescriptor $Path))
    } catch { return $false }
}

# The agent reads, writes and runs something in $InstallDir only when the folder is sealed and the item itself is
# trusted. Checked once per run and item.
$script:TrustedItems = @{}
function Test-InstallItemTrusted([string]$Path) {
    if (-not ($IsWindows -or $env:OS -eq 'Windows_NT')) { return $true }   # only off Windows (testing with PowerShell 7)
    foreach ($p in @($InstallDir, $Path)) {
        if ($script:TrustedItems.ContainsKey($p) -or -not (Test-Path -LiteralPath $p)) { continue }
        $ok = if ($p -eq $InstallDir) { Test-FolderSealed $p } else { Invoke-Safely { Test-PathSafe $p } }
        if (-not $ok) { return $false }
        $script:TrustedItems[$p] = $true
    }
    return $true
}

# One entry in the Application event log (and on the error stream), once per run: for what an administrator must
# see even when the agent cannot write its own log, e.g. a scheduled run that finds its folder open to other users.
function Write-AgentEvent([string]$Message) {
    if ($script:EventWritten) { return }
    $script:EventWritten = $true
    try { [Console]::Error.WriteLine("TopFeed agent: $Message") } catch { }
    try {
        if (-not $env:SystemRoot) { return }
        $text = ($Message -replace '["\r\n]', ' ')
        if ($text.Length -gt 1500) { $text = $text.Substring(0, 1500) }
        & (Join-Path $env:SystemRoot 'System32\eventcreate.exe') /L APPLICATION /T ERROR /SO 'TopFeed Agent' /ID 100 /D $text 2>&1 | Out-Null
    } catch { }
}

# The folder entry itself (also a link whose target is gone, or a file), or $null: read from the parent's listing.
function Get-EntryInfo([string]$Path) {
    try {
        $parent = New-Object IO.DirectoryInfo (Split-Path -Parent $Path)
        return @($parent.GetFileSystemInfos((Split-Path -Leaf $Path))) | Select-Object -First 1
    } catch { return $null }
}

# Deletes a file or a folder with everything in it and never goes through a link: a junction, symbolic link or other
# reparse point is removed itself, what it points to stays. (Remove-Item -Recurse of Windows PowerShell 5.1 can
# descend into junctions.) Each folder is looked at again right before it is listed.
function Remove-TreeSafely([string]$Path) {
    $attributes = [IO.File]::GetAttributes($Path)
    $isDir = [bool]($attributes -band [IO.FileAttributes]::Directory)
    if ($isDir -and -not ($attributes -band [IO.FileAttributes]::ReparsePoint)) {
        foreach ($child in @((New-Object IO.DirectoryInfo $Path).GetFileSystemInfos())) {
            $childDir = [bool]($child.Attributes -band [IO.FileAttributes]::Directory)
            if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                if ($childDir) { [IO.Directory]::Delete($child.FullName, $false) } else { [IO.File]::Delete($child.FullName) }
            } elseif ($childDir) {
                Remove-TreeSafely $child.FullName
            } else {
                if ($child.Attributes -band [IO.FileAttributes]::ReadOnly) { [IO.File]::SetAttributes($child.FullName, [IO.FileAttributes]::Normal) }
                [IO.File]::Delete($child.FullName)
            }
        }
    }
    if ($isDir) { [IO.Directory]::Delete($Path, $false) }
    else {
        if ($attributes -band [IO.FileAttributes]::ReadOnly) { [IO.File]::SetAttributes($Path, [IO.FileAttributes]::Normal) }
        [IO.File]::Delete($Path)
    }
}

# Creates $Path as a new folder that carries the sealed descriptor from the moment it exists (no window in which
# the access list of %ProgramData% applies). The call does not fail when something with that name is already there, so
# callers pass a random name nobody could have prepared, and the result is checked: a real, empty folder, sealed.
function New-SealedDirectory([string]$Path) {
    $security = New-Object System.Security.AccessControl.DirectorySecurity
    $security.SetSecurityDescriptorSddlForm($SealedSddl)
    if (Get-EntryInfo $Path) { throw "$Path exists already." }
    # .NET Framework (Windows PowerShell 5.1) has Directory.CreateDirectory(path, security); .NET (PowerShell 7) has
    # FileSystemAclExtensions.CreateDirectory(security, path).
    if ([System.IO.Directory].GetMethod('CreateDirectory', [type[]]@([string], [System.Security.AccessControl.DirectorySecurity]))) {
        [void][System.IO.Directory]::CreateDirectory($Path, $security)
    } else {
        [void][System.IO.FileSystemAclExtensions]::CreateDirectory($security, $Path)
    }
    if (-not (Test-FolderSealed $Path) -or @((New-Object IO.DirectoryInfo $Path).GetFileSystemInfos()).Count -gt 0) {
        throw "Could not create $Path as a new, empty folder for SYSTEM and Administrators alone; nothing was changed."
    }
}

# One installation (or first creation of the folder) at a time. Returns the lock, or $null when it cannot be had:
# another user can hold a lock of this name, and that must not block installations for good.
function Enter-InstallLock([int]$Seconds = 60) {
    try {
        $mutex = New-Object System.Threading.Mutex($false, 'Global\TopFeedAgentInstall')
        try { if ($mutex.WaitOne([TimeSpan]::FromSeconds($Seconds))) { return $mutex } }
        catch [System.Threading.AbandonedMutexException] { return $mutex }
        $mutex.Dispose()
        Write-Verbose 'install lock not free; continuing without it'
    } catch { Write-Verbose "install lock: $($_.Exception.Message)" }
    return $null
}

function Exit-InstallLock([object]$Lock) {
    if (-not $Lock) { return }
    try { $Lock.ReleaseMutex() } catch { }
    try { $Lock.Dispose() } catch { }
}

# The process must not stand in the folder that is about to be renamed or removed (Windows refuses that).
function Exit-InstallFolder {
    try {
        if ($env:SystemRoot -and [Environment]::CurrentDirectory.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase)) {
            [Environment]::CurrentDirectory = $env:SystemRoot
        }
    } catch { }
}

function Get-InstalledConfig {
    if (-not (Test-Path $ConfigPath)) { return $null }
    if (-not (Test-InstallItemTrusted $ConfigPath)) {
        if (-not $script:ConfigWarned) {
            $script:ConfigWarned = $true
            Write-AgentLog "$ConfigPath is ignored: it or $InstallDir does not belong to SYSTEM or Administrators, or other users can change it. -Install replaces the folder with a new one." 'WARN'
        }
        return $null
    }
    Invoke-Safely { Get-Content $ConfigPath -Raw | ConvertFrom-Json }
}

# Agent ID and secret: %ProgramData%\TopFeed (SYSTEM/Administrators only) when elevated, the user profile otherwise.
# The machine-scope DPAPI secret can be decrypted by every local user who can read the file, so a folder that is
# missing is created sealed (under a random name, then renamed), and an existing one is used only when it is sealed.
function Get-StateDir {
    if (Test-Admin) {
        if (-not (Get-EntryInfo $InstallDir)) {
            $lock = Enter-InstallLock
            try {
                if (-not (Get-EntryInfo $InstallDir)) {
                    $fresh = "$InstallDir.new-$([guid]::NewGuid().ToString('N'))"
                    New-SealedDirectory $fresh
                    try { [IO.Directory]::Move($fresh, $InstallDir) }
                    catch {
                        try { Remove-TreeSafely $fresh } catch { }
                        throw "$InstallDir was created by someone else at the same moment; nothing was written. Check the folder; -Install replaces it with a new one."
                    }
                }
            } finally { Exit-InstallLock $lock }
        }
        if (-not (Test-InstallItemTrusted $InstallDir)) {
            throw "$InstallDir is not a folder that SYSTEM and Administrators alone control (owner, access list or a link), so the agent does not keep its secret there. Check what is in the folder; -Install replaces it with a new one and takes over only what belongs to SYSTEM or Administrators."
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
        throw "$path does not belong to SYSTEM or Administrators, or other users can change it. Check it; -Install replaces the folder and leaves such a file out."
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
    $script:AgentIdCreated = $true
    return $id
}

# The account the agent runs as, for the reason it gives TopFeed when it registers.
function Get-RunAccount {
    try { return [Security.Principal.WindowsIdentity]::GetCurrent().Name } catch { return [string]$env:USER }
}

function Read-AgentSecret {
    $path = Get-StateFile 'agent-secret'
    if (-not (Test-Path $path)) { $script:SecretProblem = "no saved credential in $path"; return $null }
    try { return Unprotect-Secret ((Get-Content $path -Raw).Trim()) }
    catch {
        $script:SecretProblem = "the saved credential in $path cannot be read ($($_.Exception.Message))"
        # Windows encrypts the credential for this machine: a folder copied from another one (or a cloned VM) cannot read it.
        Write-AgentLog "The saved credential in $path cannot be read on this device ($($_.Exception.Message)). The agent registers again; copied folders and cloned VMs cause this." 'WARN'
        return $null
    }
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

# The volumes with a drive letter (or mounted in a folder) of each disk, by disk number: size, used space, BitLocker.
# The EFI, recovery and other partitions without a path are left out. A volume of a storage pool lies on several
# drives and is on none of them here. Whether BitLocker protects a volume is readable for administrators only.
function Get-VolumesByDisk {
    $byDisk = @{}
    $protected = @{}
    foreach ($b in @(Invoke-Safely { Get-BitLockerVolume -ErrorAction Stop })) {
        if (-not $b) { continue }
        # A locked volume reports its protection as unknown, but it is encrypted.
        $protected[([string]$b.MountPoint).TrimEnd('\')] = [bool]([string]$b.ProtectionStatus -eq 'On' -or [string]$b.LockStatus -eq 'Locked')
    }
    $pools = @(Invoke-Safely { Get-Disk -ErrorAction Stop | Where-Object { [string]$_.BusType -eq 'Spaces' } | ForEach-Object { [string]$_.Number } })
    foreach ($p in @(Invoke-Safely { Get-Partition -ErrorAction Stop })) {
        if (-not $p -or $pools -contains [string]$p.DiskNumber) { continue }
        $name = @($p.AccessPaths | Where-Object { $_ -match '^[A-Za-z]:\\' } | Sort-Object Length)[0]
        if (-not $name) { continue }
        $name = ([string]$name).TrimEnd('\')
        $v = Invoke-Safely { $p | Get-Volume -ErrorAction Stop | Select-Object -First 1 }
        $size = $null; $used = $null
        if ($v -and $v.Size -gt 0) {
            $size = [int64][math]::Floor($v.Size / 1MB)
            $used = [int64][math]::Floor(($v.Size - $v.SizeRemaining) / 1MB)
        }
        $encrypted = $null
        if ($protected.ContainsKey($name)) { $encrypted = $protected[$name] }
        $disk = [string]$p.DiskNumber
        if (-not $byDisk.ContainsKey($disk)) { $byDisk[$disk] = @() }
        $byDisk[$disk] += [ordered]@{ name = $name; size_mb = $size; used_mb = $used; encrypted = $encrypted }
    }
    return $byDisk
}

function Get-HardwareInfo {
    $cpu = Get-Cim Win32_Processor | Select-Object -First 1
    $cs = Get-Cim Win32_ComputerSystem
    $disks = @()
    $byDisk = Get-VolumesByDisk
    $physical = Invoke-Safely { Get-PhysicalDisk -ErrorAction Stop | Sort-Object { $n = 0; if ([int]::TryParse([string]$_.DeviceId, [ref]$n)) { $n } else { 9999 } } }
    if ($physical) {
        foreach ($d in $physical) {
            # Assigned, not used as a value: an "if" that returns a list of one hands over the entry instead.
            $volumes = $null
            if ($byDisk.ContainsKey([string]$d.DeviceId)) { $volumes = @($byDisk[[string]$d.DeviceId] | Select-Object -First 32) }
            # MMC is a card, or the soldered storage of a small notebook: then Windows is on it.
            $system = $volumes -and @($volumes | ForEach-Object { $_.name }) -contains $env:SystemDrive
            if ([string]$d.BusType -in 'USB', 'SD', 'File Backed Virtual' -or ([string]$d.BusType -eq 'MMC' -and -not $system)) { continue }
            $type = switch ([string]$d.MediaType) { 'SSD' { if ([string]$d.BusType -eq 'NVMe') { 'nvme' } else { 'ssd' } } 'HDD' { 'hdd' } default { $null } }
            $disks += [ordered]@{ name = "Disk $($d.DeviceId)"; model = ([string]$d.FriendlyName).Trim(); size_gb = [int64][math]::Round($d.Size / 1GB); type = $type; volumes = $volumes }
        }
    } else {
        foreach ($d in @(Get-Cim Win32_DiskDrive | Sort-Object Index)) {
            if ($d.InterfaceType -eq 'USB') { continue }
            $volumes = $null
            if ($byDisk.ContainsKey([string]$d.Index)) { $volumes = @($byDisk[[string]$d.Index] | Select-Object -First 32) }
            $disks += [ordered]@{ name = "Disk $($d.Index)"; model = ([string]$d.Model).Trim(); size_gb = [int64][math]::Round($d.Size / 1GB); type = $null; volumes = $volumes }
        }
    }
    return [ordered]@{
        cpu    = if ($cpu) { ([string]$cpu.Name).Trim() } else { $null }
        ram_mb = if ($cs) { [int64][math]::Round($cs.TotalPhysicalMemory / 1MB) } else { $null }
        disks  = @($disks | Select-Object -First 16)
    }
}

# "set", "not_set", or "unknown" when the maker's interface gives something else than yes or no.
function ConvertTo-PasswordState([object]$Value) {
    switch (([string]$Value).ToLowerInvariant()) {
        { $_ -in '1', 'true' } { return 'set' }
        { $_ -in '0', 'false' } { return 'not_set' }
    }
    return 'unknown'
}

# Whether the BIOS is protected by a password (admin) and whether the computer asks for one before it starts (poweron).
# HP, Dell and Lenovo tell it through WMI. Only whether one is set: the password itself cannot be read there, and
# nothing is changed. Nothing at all when the computer does not say, which is not the same as "not set".
function Get-BiosPassword([string]$Manufacturer) {
    $admin = 'unknown'; $powerOn = 'unknown'; $method = $null
    if ($Manufacturer -match '^(HP|Hewlett)') {
        $method = 'hp_wmi'
        foreach ($p in @(Get-Cim 'HP_BIOSPassword' 'root/HP/InstrumentedBIOS' | Where-Object { $_ })) {
            if ($p.Name -eq 'Setup Password') { $admin = ConvertTo-PasswordState $p.IsSet }
            elseif ($p.Name -eq 'Power-On Password') { $powerOn = ConvertTo-PasswordState $p.IsSet }
        }
    }
    elseif ($Manufacturer -match '^Dell') {
        $method = 'dell_wmi'
        foreach ($p in @(Get-Cim 'PasswordObject' 'root/dcim/sysman/wmisecurity' | Where-Object { $_ })) {
            if ($p.NameId -eq 'Admin') { $admin = ConvertTo-PasswordState $p.IsPasswordSet }
            elseif ($p.NameId -eq 'System') { $powerOn = ConvertTo-PasswordState $p.IsPasswordSet }
        }
        if ($admin -eq 'unknown' -and $powerOn -eq 'unknown') {
            # Older models do not have it in the BIOS, but where Dell Command | Monitor is installed, that tells it.
            $method = 'dell_dcm'
            foreach ($p in @(Get-Cim 'DCIM_BIOSPassword' 'root/dcim/sysman' | Where-Object { $_ })) {
                if ($p.AttributeName -eq 'AdminPwd') { $admin = ConvertTo-PasswordState $p.IsSet }
                elseif ($p.AttributeName -eq 'SystemPwd') { $powerOn = ConvertTo-PasswordState $p.IsSet }
            }
        }
    }
    elseif ($Manufacturer -match '^LENOVO') {
        $method = 'lenovo_wmi'
        $p = Get-Cim 'Lenovo_BiosPasswordSettings' 'root/wmi' | Select-Object -First 1
        $state = 0
        if ($p -and [int]::TryParse([string]$p.PasswordState, [ref]$state)) {
            # One bit each: 1 power-on, 2 supervisor, 4 and 8 hard disk, 64 system management, 128 a certificate in place of a password.
            $admin = if ($state -band (2 -bor 64)) { 'set' } elseif ($state -band 128) { 'certificate' } else { 'not_set' }
            $powerOn = if ($state -band 1) { 'set' } else { 'not_set' }
        }
    }
    if ($admin -eq 'unknown' -and $powerOn -eq 'unknown') { return $null }
    return [ordered]@{ admin = $admin; poweron = $powerOn; method = $method }
}

function Get-SecurityInfo([string]$Manufacturer) {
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
    return [ordered]@{ bitlocker = $bitlocker; secure_boot = $secureBoot; tpm = $tpm; bios_password = (Get-BiosPassword $Manufacturer) }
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
    # Windows PowerShell 5.1 hangs the registry key's PSPath, PSChildName ... on a value taken out with -ExpandProperty,
    # and ConvertTo-Json then writes it as an object. TopFeed wants the text alone.
    if ($null -ne $intune) { $intune = [string]$intune }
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
        Invoke-Safely { [string](Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\LogonUI' -Name LastLoggedOnUser).LastLoggedOnUser }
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

# What kind of adapter a description stands for. LTE and 5G only as words of their own: "Realtek" contains "lte", and
# "2.5G" or "5GbE" is the speed of a network card. $PhysicalMedium is NdisPhysicalMedium: 8 mobile broadband, 9 Wi-Fi.
function Get-AdapterType([string]$Description, [object]$PhysicalMedium, [string]$Bus) {
    if ($Description -match 'Bluetooth') { return 'bluetooth' }
    if ($Description -match 'VPN|WAN Miniport|TAP-|Wintun|WireGuard|Fortinet|Cisco AnyConnect|GlobalProtect|Zscaler') { return 'vpn' }
    if ($Description -match 'Hyper-V|VMware|VirtualBox|Virtual|Loopback|Docker|WSL') { return 'virtual' }
    if ($PhysicalMedium -eq 9 -or $Description -match 'Wi-?Fi|Wireless|802\.11|WLAN') { return 'wifi' }
    if ($PhysicalMedium -eq 8 -or $Description -match 'Mobile Broadband|\bLTE|(?<![\d.])5G(?!b)|WWAN') { return 'cellular' }
    if ($Bus -eq 'usb' -and $Description -match 'Dock|USB.*(Ethernet|LAN)|Realtek USB') { return 'usb_dock' }
    return 'ethernet'
}

function Get-NetworkInfo {
    $result = @()
    $adapters = Invoke-Safely { Get-NetAdapter -IncludeHidden -ErrorAction Stop | Where-Object { $_.MacAddress } }
    if ($adapters) {
        # Read once for all adapters, then picked per interface.
        $ipInterfaces = @(Invoke-Safely { Get-NetIPInterface -AddressFamily IPv4 -ErrorAction Stop })
        $routes = @(Invoke-Safely { Get-NetRoute -DestinationPrefix '0.0.0.0/0', '::/0' -ErrorAction Stop })
        $dnsServers = @(Invoke-Safely { Get-DnsClientServerAddress -ErrorAction Stop })
        foreach ($a in $adapters) {
            $desc = [string]$a.InterfaceDescription
            $pnp = [string]$a.PnPDeviceID
            $bus = if ($pnp -like 'PCI\*') { 'pci' } elseif ($pnp -like 'USB\*') { 'usb' } elseif ($desc -match 'Thunderbolt') { 'thunderbolt' } elseif ($a.Virtual -or $pnp -like 'ROOT\*' -or $pnp -like 'SWD\*') { 'virtual' } else { $null }
            $ips = @(Invoke-Safely { Get-NetIPAddress -InterfaceIndex $a.ifIndex -ErrorAction Stop | Where-Object { $_.IPAddress -notlike 'fe80*' -and $_.IPAddress -ne '127.0.0.1' } | ForEach-Object { $_.IPAddress } })
            $ipInterface = $ipInterfaces | Where-Object { $_ -and $_.InterfaceIndex -eq $a.ifIndex } | Select-Object -First 1
            $gateways = @($routes | Where-Object { $_ -and $_.InterfaceIndex -eq $a.ifIndex } | ForEach-Object { [string]$_.NextHop } | Where-Object { $_ -and $_ -ne '0.0.0.0' -and $_ -ne '::' })
            $dns = @($dnsServers | Where-Object { $_ -and $_.InterfaceIndex -eq $a.ifIndex } | ForEach-Object { $_.ServerAddresses } | Where-Object { $_ -and $_ -notlike 'fec0:*' })
            $result += [ordered]@{
                mac         = ([string]$a.MacAddress).Replace('-', ':').ToUpperInvariant()
                type        = Get-AdapterType $desc $a.NdisPhysicalMedium $bus
                bus         = $bus
                physical    = [bool]($a.HardwareInterface -and -not $a.Virtual)
                description = $desc
                ips         = @($ips | Where-Object { $_ } | Select-Object -First 16)
                gateways    = @($gateways | Select-Object -Unique -First 8)
                dns_servers = @($dns | Select-Object -Unique -First 8)
                dhcp        = if ($ipInterface) { [string]$ipInterface.Dhcp -eq 'Enabled' } else { $null }
            }
        }
    } else {
        $configs = @(Get-Cim Win32_NetworkAdapterConfiguration)
        foreach ($a in @(Get-Cim Win32_NetworkAdapter | Where-Object { $_.MACAddress })) {
            $c = $configs | Where-Object { $_ -and $_.Index -eq $a.Index } | Select-Object -First 1
            $result += [ordered]@{
                mac = ([string]$a.MACAddress).ToUpperInvariant(); type = $null; bus = $null
                physical = [bool]$a.PhysicalAdapter; description = [string]$a.Name
                ips = @(@($c.IPAddress) | Where-Object { $_ -and $_ -notlike 'fe80*' } | Select-Object -First 16)
                gateways = @(@($c.DefaultIPGateway) | Where-Object { $_ } | Select-Object -Unique -First 8)
                dns_servers = @(@($c.DNSServerSearchOrder) | Where-Object { $_ } | Select-Object -Unique -First 8)
                dhcp = if ($c -and $c.IPEnabled) { [bool]$c.DHCPEnabled } else { $null }
            }
        }
    }
    return @($result | Select-Object -First 32)
}

# Windows Installer keeps GUIDs "packed" in the registry: each of the first three groups reversed, then every byte of the
# rest with its two hex digits swapped. The same steps unpack them again.
function Convert-PackedGuid([string]$Guid) {
    $hex = $Guid -replace '[{}-]', ''
    if ($hex -notmatch '^[0-9A-Fa-f]{32}$') { return $null }
    $flip = { param([string]$t) -join $t.ToCharArray()[($t.Length - 1)..0] }
    $rest = -join (0..7 | ForEach-Object { $pair = $hex.Substring(16 + 2 * $_, 2); "$($pair[1])$($pair[0])" })
    return ((& $flip $hex.Substring(0, 8)) + (& $flip $hex.Substring(8, 4)) + (& $flip $hex.Substring(12, 4)) + $rest).ToUpperInvariant()
}

# The upgrade code of each installed MSI product, by its packed product code. The uninstall key is named after the
# product code, which changes with every major version; the upgrade code stays the same for the product.
function Get-MsiUpgradeCodes([string]$Root) {
    $map = @{}
    foreach ($k in @(Invoke-Safely { Get-ChildItem $Root -ErrorAction Stop })) {
        if (-not $k) { continue }
        $upgrade = Convert-PackedGuid $k.PSChildName
        if (-not $upgrade) { continue }
        $text = '{' + $upgrade.Substring(0, 8) + '-' + $upgrade.Substring(8, 4) + '-' + $upgrade.Substring(12, 4) + '-' + $upgrade.Substring(16, 4) + '-' + $upgrade.Substring(20) + '}'
        foreach ($product in @($k.GetValueNames())) { if ($product -match '^[0-9A-Fa-f]{32}$') { $map[$product] = $text } }
    }
    return $map
}

# "20261103" as "2026-11-03". The day of the installation or of the last update or repair. Some setup programs write it in
# the format of their language, where 03/11 can be two days: those are left out, as is a text that is no date.
function Get-InstallDay($Value) {
    $day = [datetime]::MinValue
    if ([datetime]::TryParseExact(([string]$Value).Trim(), 'yyyyMMdd', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$day)) {
        return $day.ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
    }
    return $null
}

function Get-UninstallEntry([string]$Root, [string]$Scope, [string]$Arch, [hashtable]$UpgradeCodes = @{}) {
    $items = @()
    $key = Invoke-Safely { Get-ChildItem $Root -ErrorAction Stop }
    foreach ($k in @($key)) {
        if (-not $k) { continue }
        $p = Invoke-Safely { Get-ItemProperty $k.PSPath -ErrorAction Stop }
        if (-not $p -or -not $p.DisplayName) { continue }
        if ($p.SystemComponent -eq 1 -or $p.ParentKeyName -or $p.ReleaseType -match 'Update|Hotfix') { continue }
        $upgrade = $null
        # The upgrade code, not the product code the key is named after; none when Windows Installer does not list one.
        if ($k.PSChildName -match '^\{[0-9A-Fa-f-]{36}\}$' -and $p.WindowsInstaller -eq 1) { $upgrade = $UpgradeCodes[(Convert-PackedGuid $k.PSChildName)] }
        $items += [ordered]@{
            name = ([string]$p.DisplayName).Trim()
            version = if ($p.DisplayVersion) { ([string]$p.DisplayVersion).Trim() } else { $null }
            publisher = if ($p.Publisher) { ([string]$p.Publisher).Trim() } else { $null }
            scope = $Scope
            upgrade_code = $upgrade
            package_family_name = $null
            architecture = $Arch
            installed_on = (Get-InstallDay $p.InstallDate)
        }
    }
    return $items
}

function Limit-Text([string]$Value, [int]$Max) {
    if ($null -eq $Value) { return $null }
    $v = $Value.Trim()
    if ($v.Length -eq 0) { return $null }
    if ($v.Length -gt $Max) { $v = $v.Substring(0, $Max) }
    return $v
}

function Resolve-PackageString($Package, [string]$Value) {
    # A manifest string can point into the package's resources ("ms-resource:AppName"); Windows resolves it.
    if (-not $Value) { return $null }
    if ($Value -notlike 'ms-resource:*') { return $Value }
    if ($script:IndirectStringUnavailable) { return $null }
    if (-not ('TopFeedIndirectString' -as [type])) {
        Invoke-Safely {
            Add-Type -ErrorAction Stop -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class TopFeedIndirectString {
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string source, StringBuilder output, int size, IntPtr reserved);
    public static string Load(string source) {
        var sb = new StringBuilder(1024);
        return SHLoadIndirectString(source, sb, sb.Capacity, IntPtr.Zero) == 0 ? sb.ToString() : null;
    }
}
'@
        } | Out-Null
        if (-not ('TopFeedIndirectString' -as [type])) { $script:IndirectStringUnavailable = $true; return $null }
    }
    $res = $Value.Substring('ms-resource:'.Length)
    $uri = if ($res.StartsWith('//')) { "ms-resource:$res" } elseif ($res.StartsWith('/')) { "ms-resource://$($Package.Name)$res" } else { "ms-resource://$($Package.Name)/resources/$res" }
    $source = '@{' + $Package.PackageFullName + '?' + $uri + '}'
    $text = Invoke-Safely { [TopFeedIndirectString]::Load($source) }
    if ($text -and $text -notlike 'ms-resource:*') { return $text }
    return $null
}

function Get-AppxDisplay($Package) {
    # The readable name and publisher from the package manifest ("HEVC Video Extensions", "Microsoft Corporation").
    # Without them the package name and the publisher's certificate subject are sent; TopFeed reads the name from it.
    $name = $null
    $publisher = $null
    $manifest = Invoke-Safely { [xml](Get-Content -LiteralPath (Join-Path $Package.InstallLocation 'AppxManifest.xml') -Raw -ErrorAction Stop) }
    if ($manifest -and $manifest.Package -and $manifest.Package.Properties) {
        $name = Resolve-PackageString $Package ([string]$manifest.Package.Properties.DisplayName)
        $publisher = Resolve-PackageString $Package ([string]$manifest.Package.Properties.PublisherDisplayName)
    }
    if (-not $name) { $name = [string]$Package.Name }
    if (-not $publisher -and $Package.Publisher) { $publisher = [string]$Package.Publisher }
    return @{ name = (Limit-Text $name 300); publisher = (Limit-Text $publisher 200) }
}

# What is installed, in parts that change independently of each other: "machine" (the computer), one part per logged-on
# user (their SID) and the Store packages.
function Get-InstalledSoftware {
    $allProfiles = $true
    $parts = [ordered]@{}
    $machineCodes = Get-MsiUpgradeCodes 'HKLM:\SOFTWARE\Classes\Installer\UpgradeCodes'
    $parts['machine'] = @(Get-UninstallEntry 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' 'machine' 'x64' $machineCodes) +
        @(Get-UninstallEntry 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall' 'machine' 'x86' $machineCodes)

    # Per-user installs: loaded hives (logged-on users). Profiles that are not loaded are not read (no hive loading).
    $profiles = @(Invoke-Safely { Get-CimInstance Win32_UserProfile -ErrorAction Stop | Where-Object { -not $_.Special -and ($_.SID -like 'S-1-5-21-*' -or $_.SID -like 'S-1-12-1-*') } })
    if (-not (Test-Path 'Registry::HKEY_USERS')) { $allProfiles = $false }
    foreach ($prof in $profiles) {
        $hive = "Registry::HKEY_USERS\$($prof.SID)"
        if (Test-Path $hive) {
            $userCodes = Get-MsiUpgradeCodes "$hive\Software\Microsoft\Installer\UpgradeCodes"
            foreach ($c in $machineCodes.GetEnumerator()) { if (-not $userCodes.ContainsKey($c.Key)) { $userCodes[$c.Key] = $c.Value } }
            $parts[[string]$prof.SID] = @(Get-UninstallEntry "$hive\Software\Microsoft\Windows\CurrentVersion\Uninstall" 'user' $null $userCodes)
        } else {
            $allProfiles = $false
        }
    }

    # Store apps installed for any user (not frameworks, not system apps).
    $store = @()
    if (Test-Admin) {
        $store = @(Invoke-Safely { Get-AppxPackage -AllUsers -ErrorAction Stop | Where-Object { -not $_.IsFramework -and $_.SignatureKind -eq 'Store' -and -not $_.NonRemovable } } | Where-Object { $_ })
    } else {
        $allProfiles = $false
    }
    return @{ parts = $parts; store = $store; users = @($profiles | Where-Object { $_ } | ForEach-Object { [string]$_.SID }); all_profiles = $allProfiles }
}

# One short fingerprint per part of what Get-InstalledSoftware found, over the names and versions in a fixed order. An
# empty list of the computer or of the Store packages is one that could not be read: it gets no fingerprint. A user
# without software of their own is normal.
function Get-SoftwareFingerprints([hashtable]$Installed) {
    $lines = [ordered]@{}
    foreach ($part in $Installed.parts.Keys) { $lines[$part] = @($Installed.parts[$part] | ForEach-Object { "$($_.name)|$($_.version)" }) }
    $lines['store'] = @($Installed.store | ForEach-Object { "$($_.PackageFamilyName)|$($_.Version)" })
    $sha = [Security.Cryptography.SHA256]::Create()
    $result = @{}
    foreach ($part in $lines.Keys) {
        [string[]]$sorted = @($lines[$part] | Select-Object -Unique)
        if ($sorted.Count -eq 0) {
            if ($part -ne 'machine' -and $part -ne 'store') { $result[$part] = 'none' }
            continue
        }
        [Array]::Sort($sorted, [StringComparer]::Ordinal)
        $result[$part] = (ConvertTo-Hex $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($sorted -join "`n"))).Substring(0, 32)
    }
    return $result
}

# True when software was installed, updated or removed since the last report TopFeed accepted. Only what can be read now
# is compared, so a user who logs on or off is no change; software of a user no report has covered yet is one.
function Test-SoftwareChanged([object]$State, [hashtable]$Installed) {
    if (-not $State.PSObject.Properties['software_seen'] -or -not $State.software_seen) { return $false }
    $now = Get-SoftwareFingerprints $Installed
    foreach ($part in $now.Keys) {
        $before = if ($State.software_seen.PSObject.Properties[$part]) { [string]$State.software_seen.$part } else { 'none' }
        if ($before -ne $now[$part]) { return $true }
    }
    return $false
}

# The fingerprints of the software in the report of this run, and the users with a profile (Get-SoftwareInfo).
$script:SoftwareReported = $null

# After an accepted report: its time, and the fingerprints of the software in it. Those of users who are logged off are
# kept while the user has a profile on the device.
function Save-ReportState {
    $changes = @{ last_report_at = (Get-Now) }
    if ($script:SoftwareReported) {
        $seen = @{}
        $state = Get-AgentState
        if ($state.PSObject.Properties['software_seen'] -and $state.software_seen) {
            foreach ($p in $state.software_seen.PSObject.Properties) { if (@('machine', 'store') + $script:SoftwareReported.users -contains $p.Name) { $seen[$p.Name] = [string]$p.Value } }
        }
        foreach ($part in $script:SoftwareReported.seen.Keys) { $seen[$part] = $script:SoftwareReported.seen[$part] }
        $changes.software_seen = $seen
    }
    Save-AgentState $changes
}

function Get-SoftwareInfo {
    $complete = $true
    $installed = Get-InstalledSoftware
    $script:SoftwareReported = @{ seen = (Get-SoftwareFingerprints $installed); users = $installed.users }
    $software = @()
    foreach ($part in $installed.parts.Keys) { $software += @($installed.parts[$part]) }
    foreach ($a in $installed.store) {
        $display = Get-AppxDisplay $a
        $software += [ordered]@{
            name = $display.name; version = [string]$a.Version; publisher = $display.publisher; scope = 'machine'
            upgrade_code = $null; package_family_name = [string]$a.PackageFamilyName; architecture = ([string]$a.Architecture).ToLowerInvariant()
            installed_on = $null
        }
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
    return @{ items = $unique; complete = $complete; all_profiles = $installed.all_profiles }
}

# Own values from the scripts in custom.d and managed.d. They run as SYSTEM, so the installation folder must be sealed
# and every script folder and script file trusted (Test-PathSafe).
function Test-CustomDirSafe([string[]]$Paths) {
    if (-not (Test-FolderSealed $InstallDir)) { return $false }
    foreach ($path in $Paths) {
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
        Write-AgentLog "$InstallDir or a script folder in it does not belong to SYSTEM or Administrators, or other users can change it; no scripts were run. Check what is in the folder; -Install replaces it with a new one." 'WARN'
        return $null
    }
    $values = [ordered]@{}
    foreach ($d in $dirs) { Invoke-ValueScripts $d[0] $d[1] $values }
    if ($values.Count -eq 0) { return $null }
    return $values
}

# ---------------------------------------------------------------------------------------------------------------------
# Accounts and access (agent 1.8 and later): only with -CollectAccess, and not when TopFeed's check-in answer says it
# does not take them. Of an SSH key only its type, size, fingerprint, comment and options go to TopFeed, never the key;
# no password or hash is read. Each part is read on its own: what fails is named in "unread", the rest is sent.
$MaxAccessItems = 500
$MaxKeysPerUser = 50
# Set from the check-in answer: $false when TopFeed does not take accounts and access.
$script:AccessWanted = $null

function ConvertTo-IsoTime($Value) {
    if ($null -eq $Value -or "$Value" -eq '') { return $null }
    try { $t = [DateTime]$Value } catch { return $null }
    if ($t.Year -lt 1980) { return $null }
    return $t.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
}

function Get-RegValue([string]$Path, [string]$Name) {
    Invoke-Safely { (Get-ItemProperty -LiteralPath $Path -Name $Name -ErrorAction Stop).$Name }
}

function Get-AdsiValue($Entry, [string]$Name) {
    Invoke-Safely { $v = $Entry.Properties[$Name]; if ($v -and $v.Count -gt 0) { $v[0] } }
}

function Get-SidName([string]$Sid) {
    Invoke-Safely { (New-Object System.Security.Principal.SecurityIdentifier $Sid).Translate([System.Security.Principal.NTAccount]).Value }
}

# Local accounts: Get-LocalUser, else ADSI (32-bit PowerShell on 64-bit Windows has no LocalAccounts module).
function Get-LocalAccountList {
    $users = $null
    try { $users = @(Get-LocalUser -ErrorAction Stop) } catch { }
    if ($null -ne $users) {
        foreach ($u in $users) {
            [ordered]@{
                name = [string]$u.Name; full_name = Limit-Text ([string]$u.FullName) 255; enabled = [bool]$u.Enabled; admin = $false
                last_logon = ConvertTo-IsoTime $u.LastLogon; password_last_set = ConvertTo-IsoTime $u.PasswordLastSet
                # Get-LocalUser has no expiry date for a password that never expires.
                password_never_expires = ($null -eq $u.PasswordExpires); id = [string]$u.SID
            }
        }
        return
    }
    $computer = [ADSI]"WinNT://$env:COMPUTERNAME,computer"
    foreach ($u in $computer.Children) {
        if ($u.SchemaClassName -ne 'User') { continue }
        $flags = [int](Get-AdsiValue $u 'UserFlags')
        $sidBytes = Get-AdsiValue $u 'objectSid'
        $sid = if ($sidBytes) { Invoke-Safely { (New-Object System.Security.Principal.SecurityIdentifier ([byte[]]$sidBytes), 0).Value } } else { $null }
        $age = Get-AdsiValue $u 'PasswordAge'
        [ordered]@{
            name = [string](Get-AdsiValue $u 'Name'); full_name = Limit-Text ([string](Get-AdsiValue $u 'FullName')) 255
            enabled = -not ($flags -band 0x2); admin = $false
            last_logon = ConvertTo-IsoTime (Get-AdsiValue $u 'LastLogin')
            password_last_set = if ($null -ne $age) { ConvertTo-IsoTime ((Get-Date).AddSeconds(-[double]$age)) } else { $null }
            password_never_expires = [bool]($flags -band 0x10000); id = $sid
        }
    }
}

# Members as Windows names them ("PC01\admin", "CONTOSO\Domain Admins"). Through ADSI also those Get-LocalGroupMember
# fails on (a SID that no longer resolves, some Entra ID members): their SID or path is the name.
function Get-AdsiGroupMembers([string]$Name) {
    $group = [ADSI]"WinNT://./$Name,group"
    foreach ($m in @($group.psbase.Invoke('Members'))) {
        $path = [string]$m.GetType().InvokeMember('ADsPath', 'GetProperty', $null, $m, $null)
        $parts = @(($path -replace '^WinNT://', '') -split '/' | Where-Object { $_ })
        if ($parts.Count -ge 2) { "$($parts[-2])\$($parts[-1])" } elseif ($parts.Count -eq 1) { $parts[0] }
    }
}

# Administrators, Remote Desktop Users and Remote Management Users (WinRM), found by their SIDs: the names depend on
# the language of Windows.
function Get-LocalGroupList([System.Collections.ArrayList]$Unread) {
    foreach ($g in @(@{ Sid = 'S-1-5-32-544'; Admin = $true }, @{ Sid = 'S-1-5-32-555'; Admin = $false }, @{ Sid = 'S-1-5-32-580'; Admin = $false })) {
        $full = Get-SidName $g.Sid
        if (-not $full) { continue }
        $name = ($full -split '\\')[-1]
        $members = $null
        try { $members = @(Get-LocalGroupMember -SID $g.Sid -ErrorAction Stop | ForEach-Object { [string]$_.Name }) } catch { }
        if ($null -eq $members) { try { $members = @(Get-AdsiGroupMembers $name) } catch { } }
        if ($null -eq $members) { [void]$Unread.Add("members of $name"); continue }
        [ordered]@{ name = $name; admin = $g.Admin; members = @($members | Select-Object -First ($MaxAccessItems + 1)) }
    }
}

# The time a profile was last loaded or unloaded (Windows 10 1903 and later keep it in the profile list); LastUseTime
# of Win32_UserProfile is changed by more than logons, so it only stands in.
function Get-ProfileTime([string]$Sid) {
    $key = "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\$Sid"
    $best = $null
    foreach ($kind in 'Load', 'Unload') {
        $high = Get-RegValue $key "LocalProfile$($kind)TimeHigh"
        $low = Get-RegValue $key "LocalProfile$($kind)TimeLow"
        if ($null -eq $high -or $null -eq $low) { continue }
        $h = [int64]$high; if ($h -lt 0) { $h += 4294967296 }
        $l = [int64]$low; if ($l -lt 0) { $l += 4294967296 }
        $t = Invoke-Safely { [DateTime]::FromFileTimeUtc($h * 4294967296 + $l) }
        if ($t -and (-not $best -or $t -gt $best)) { $best = $t }
    }
    return ConvertTo-IsoTime $best
}

# Profiles of local, domain and Entra ID users (S-1-5-21-..., S-1-12-1-...); service profiles are left out.
function Get-UserProfileList {
    foreach ($p in @(Get-Cim Win32_UserProfile)) {
        if (-not $p -or $p.Special) { continue }
        $sid = [string]$p.SID
        if ($sid -notmatch '^S-1-(5-21|12-1)-') { continue }
        $user = Get-SidName $sid
        if (-not $user) { $user = Split-Path -Leaf ([string]$p.LocalPath) }
        $last = Get-ProfileTime $sid
        if (-not $last) { $last = ConvertTo-IsoTime $p.LastUseTime }
        [ordered]@{ user = $user; path = [string]$p.LocalPath; last_used = $last; loaded = [bool]$p.Loaded }
    }
}

# The size of an SSH key in bits, read from the key itself (RSA: the modulus, DSA: p).
function Get-SshKeyBits([string]$Type, [byte[]]$Blob) {
    if ($Type -match 'ed25519') { return 256 }
    if ($Type -match 'nistp(256|384|521)') { return [int]$Matches[1] }
    if ($Type -eq 'ssh-rsa') { $index = 2 } elseif ($Type -eq 'ssh-dss') { $index = 1 } else { return $null }
    $pos = 0
    for ($i = 0; $i -le $index; $i++) {
        if ($pos + 4 -gt $Blob.Length) { return $null }
        $len = ([int64]$Blob[$pos] -shl 24) + ([int64]$Blob[$pos + 1] -shl 16) + ([int64]$Blob[$pos + 2] -shl 8) + [int64]$Blob[$pos + 3]
        $pos += 4
        if ($pos + $len -gt $Blob.Length) { return $null }
        if ($i -lt $index) { $pos += $len; continue }
        while ($len -gt 0 -and $Blob[$pos] -eq 0) { $pos++; $len-- }
        if ($len -eq 0) { return $null }
        $bits = $len * 8
        $top = [int]$Blob[$pos]
        while ($top -lt 0x80) { $bits--; $top = $top * 2 }
        return [int]$bits
    }
    return $null
}

# One line of an authorized_keys file: [options] type base64 [comment]. Null for comments, empty and other lines.
function ConvertFrom-AuthorizedKeyLine([string]$Line) {
    $l = $Line.Trim()
    if (-not $l -or $l.StartsWith('#')) { return $null }
    $m = [regex]::Match($l, '^(?:(?<opts>.*?)\s+)?(?<type>(?:sk-)?(?:ssh-(?:rsa|dss|ed25519)|ecdsa-sha2-nistp(?:256|384|521))(?:@openssh\.com)?)\s+(?<b64>AAAA[A-Za-z0-9+/]+={0,3})(?:\s+(?<comment>.*))?$')
    if (-not $m.Success) { return $null }
    try { [byte[]]$blob = [Convert]::FromBase64String($m.Groups['b64'].Value) } catch { return $null }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash($blob) } finally { $sha.Dispose() }
    $type = $m.Groups['type'].Value
    [ordered]@{
        user = $null; file = $null; type = $type; bits = Get-SshKeyBits $type $blob
        fingerprint = 'SHA256:' + [Convert]::ToBase64String($hash).TrimEnd('=')
        comment = Limit-Text $m.Groups['comment'].Value 255; options = Limit-Text $m.Groups['opts'].Value 500
    }
}

function Read-AuthorizedKeys([string]$User, [string]$Path) {
    $file = Invoke-Safely { Get-Item -LiteralPath $Path -Force -ErrorAction Stop }
    # A link is not followed, and a file this large is no key list.
    if (-not $file -or $file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $file.Length -gt 1MB) { return }
    $n = 0
    foreach ($line in @(Invoke-Safely { [IO.File]::ReadAllLines($Path) })) {
        $k = ConvertFrom-AuthorizedKeyLine ([string]$line)
        if (-not $k) { continue }
        if (++$n -gt $MaxKeysPerUser + 1) { break }
        $k.user = $User; $k.file = $Path
        $k
    }
}

# What sshd_config sets before its first Match block: the first value of each keyword counts, as sshd reads it.
function Read-SshdConfig([string]$Path) {
    $values = @{}
    foreach ($line in @(Invoke-Safely { [IO.File]::ReadAllLines($Path) })) {
        $l = ([string]$line).Trim()
        if (-not $l -or $l.StartsWith('#')) { continue }
        $parts = $l -split '[\s=]+', 2
        $keyword = $parts[0].ToLowerInvariant()
        if ($keyword -eq 'match') { break }
        if ($parts.Count -eq 2 -and -not $values.ContainsKey($keyword)) { $values[$keyword] = $parts[1].Trim().ToLowerInvariant() }
    }
    return $values
}

function Get-RemoteAccessInfo {
    $ts = 'HKLM:\SYSTEM\CurrentControlSet\Control\Terminal Server'
    $policy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services'
    # A group policy wins over the local setting.
    $deny = Get-RegValue $policy 'fDenyTSConnections'
    if ($null -eq $deny) { $deny = Get-RegValue $ts 'fDenyTSConnections' }
    $nla = Get-RegValue $policy 'UserAuthentication'
    if ($null -eq $nla) { $nla = Get-RegValue "$ts\WinStations\RDP-Tcp" 'UserAuthentication' }
    $rdpPort = Get-RegValue "$ts\WinStations\RDP-Tcp" 'PortNumber'

    $sshd = Invoke-Safely { Get-Service -Name sshd -ErrorAction Stop }
    $sshRunning = [bool]($sshd -and $sshd.Status -eq 'Running')
    $sshAuto = [bool]($sshd -and (Invoke-Safely { [string]$sshd.StartType }) -match '^Automatic')
    $sshPassword = $null; $sshPort = $null
    if ($sshd) {
        $cfg = Read-SshdConfig (Join-Path $env:ProgramData 'ssh\sshd_config')
        # Windows OpenSSH asks for passwords only through PasswordAuthentication (no PAM).
        $sshPassword = $cfg['passwordauthentication'] -ne 'no'
        $sshPort = if ($cfg['port'] -match '^\d+$') { [int]$cfg['port'] } else { 22 }
    }

    $winrmService = Invoke-Safely { Get-Service -Name WinRM -ErrorAction Stop }
    $listeners = Invoke-Safely { @(Get-ChildItem -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WSMAN\Listener' -ErrorAction Stop).Count }
    $winrm = [bool]($winrmService -and $winrmService.Status -eq 'Running' -and $listeners -gt 0)

    # The firewall as it applies now (group policy included); without the NetSecurity module from the registry.
    $off = New-Object System.Collections.ArrayList
    $known = 0
    $profiles = $null
    try { $profiles = @(Get-NetFirewallProfile -PolicyStore ActiveStore -ErrorAction Stop) } catch { }
    if ($profiles) {
        foreach ($p in $profiles) { $known++; if ([string]$p.Enabled -ne 'True') { [void]$off.Add([string]$p.Name) } }
    } else {
        foreach ($p in @(@('Domain', 'DomainProfile'), @('Private', 'StandardProfile'), @('Public', 'PublicProfile'))) {
            $on = Get-RegValue "HKLM:\SOFTWARE\Policies\Microsoft\WindowsFirewall\$($p[1])" 'EnableFirewall'
            if ($null -eq $on) { $on = Get-RegValue "HKLM:\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\$($p[1])" 'EnableFirewall' }
            if ($null -eq $on) { continue }
            $known++
            if ([int]$on -eq 0) { [void]$off.Add($p[0]) }
        }
    }

    [ordered]@{
        rdp = if ($null -ne $deny) { [int]$deny -eq 0 } else { $null }
        rdp_nla = if ($null -ne $nla) { [int]$nla -eq 1 } else { $null }
        rdp_port = if ($null -ne $rdpPort) { [int]$rdpPort } else { $null }
        ssh_server = $sshRunning -or $sshAuto
        ssh_running = $sshRunning
        ssh_password_login = $sshPassword
        ssh_root_login = $null
        ssh_port = $sshPort
        winrm = $winrm
        firewall_enabled = if ($known -gt 0) { $off.Count -eq 0 } else { $null }
        firewall_profiles_off = @($off)
        screen_sharing = $null
        remote_management = $null
    }
}

# Runs one part; what fails is named in $Unread and the part is left empty.
function Get-AccessPart([string]$Name, [System.Collections.ArrayList]$Unread, [scriptblock]$Block) {
    try { return , @(& $Block) } catch { [void]$Unread.Add("$($Name): $($_.Exception.Message)"); return , @() }
}

function Get-AccessInfo {
    $unread = New-Object System.Collections.ArrayList
    $accounts = Get-AccessPart 'local accounts' $unread { Get-LocalAccountList }
    $groups = Get-AccessPart 'groups' $unread { Get-LocalGroupList $unread }
    # Local accounts in Administrators are administrators (members of a domain group in it are not listed one by one).
    $admins = @{}
    foreach ($g in $groups) { if ($g.admin) { foreach ($m in $g.members) { $admins[([string]$m).ToLowerInvariant()] = $true } } }
    foreach ($a in $accounts) { if ($admins.ContainsKey("$env:COMPUTERNAME\$($a.name)".ToLowerInvariant())) { $a.admin = $true } }
    $profiles = Get-AccessPart 'user profiles' $unread { Get-UserProfileList }
    $keys = Get-AccessPart 'SSH keys' $unread {
        foreach ($p in $profiles) { if ($p.path) { Read-AuthorizedKeys ([string]$p.user) (Join-Path ([string]$p.path) '.ssh\authorized_keys') } }
        # Keys for members of Administrators: Windows OpenSSH uses this file instead of their own.
        Read-AuthorizedKeys 'administrators' (Join-Path $env:ProgramData 'ssh\administrators_authorized_keys')
    }
    $remote = $null
    try { $remote = Get-RemoteAccessInfo } catch { [void]$unread.Add("remote access: $($_.Exception.Message)") }
    # One more than TopFeed keeps, so it sees that a list was cut.
    $max = $MaxAccessItems + 1
    [ordered]@{
        complete = $true
        unread = @($unread | Select-Object -First 20)
        accounts = @($accounts | Select-Object -First $max)
        groups = @($groups | Select-Object -First $max)
        profiles = @($profiles | Select-Object -First $max)
        ssh_keys = @($keys | Select-Object -First $max)
        remote = $remote
    }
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
        security       = Get-SecurityInfo $manufacturer
        identity       = Get-IdentityInfo $cs
        network_adapters = @(Get-NetworkInfo)
        software_inventory_complete = $false
        all_user_profiles_enumerated = $false
        software       = $null
        custom_values  = Get-CustomValues
        access         = $null
        agent_notes    = $null
    }
    if ($CollectAccess -and $script:AccessWanted -ne $false) { $payload.access = Get-AccessInfo }
    if ($WithSoftware) {
        $sw = Get-SoftwareInfo
        $payload.software = @($sw.items)
        $payload.software_inventory_complete = [bool]$sw.complete
        $payload.all_user_profiles_enumerated = [bool]$sw.all_profiles
    }
    # Taken last, so the warnings of collecting this report come along as well.
    $script:NotesTakenAt = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    $payload.agent_notes = @(Get-AgentNotes)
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

# What to tell the administrator when the server answers with a redirect.
function Get-RedirectText([string]$Uri, [string]$Location) {
    $from = $Uri
    try { $from = ([uri]$Uri).GetLeftPart([UriPartial]::Authority) } catch { }
    $Location = ([string]$Location -replace '[\x00-\x1f]', '').Trim()
    if ($Location.Length -gt 300) { $Location = $Location.Substring(0, 300) }
    if (-not $Location) { return "The server at $from answered with a redirect instead of an answer. The agent does not follow redirects: use the address the server redirects to as -Server." }
    $to = $Location
    try { $to = (New-Object Uri(([uri]$Uri), $Location)).AbsoluteUri } catch { }
    $plain = if ($to -match '^http://') { ' That address is plain HTTP: the agent secret would be sent unencrypted.' } else { '' }
    # Same path as the request under another address: that address is the server to use.
    $path = [regex]::Match(($Uri -replace '\?.*$', ''), '(/api/v1/.*|/agent/[^/]*)$').Value
    $bare = $to -replace '\?.*$', ''
    if ($path -and $bare.EndsWith($path, [StringComparison]::OrdinalIgnoreCase) -and $bare.Length -gt $path.Length) {
        return "The server at $from answered with a redirect to $($bare.Substring(0, $bare.Length - $path.Length)). Use that address as -Server.$plain"
    }
    return "The server at $from answered with a redirect to $to instead of an answer (a sign-in page or a proxy in front of TopFeed?). The agent does not follow redirects: use the address TopFeed itself answers on as -Server.$plain"
}

# One web request. $Request is splatted to Invoke-WebRequest (Uri, Method, Body, Headers, ...). A redirect from an HTTPS
# address is never followed and is reported as such: Windows PowerShell 5.1 returns the 3xx response and writes a
# non-terminating error "MaximumRedirectExceeded" (a bare InvalidOperationException), PowerShell 7 throws with the
# response in the exception. Returns @{ Response; Code (0 without an HTTP answer); Redirect; Location; Failure }.
function Invoke-AgentWeb([hashtable]$Request) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $limit = Get-RedirectLimit ([string]$Request.Uri)
    $response = $null; $failure = $null; $quiet = $null
    try { $response = Invoke-WebRequest @Request -UseBasicParsing -MaximumRedirection $limit -ErrorAction SilentlyContinue -ErrorVariable quiet }
    catch { $failure = $_ }
    $quiet = @($quiet | Where-Object { $_ -is [Management.Automation.ErrorRecord] })
    if (-not $failure -and -not $response -and $quiet.Count -gt 0) { $failure = $quiet[0] }
    $failed = $null
    if ($failure -and $failure.Exception -and $failure.Exception.PSObject.Properties['Response']) { $failed = $failure.Exception.Response }
    $code = 0
    if ($response) { $code = [int]$response.StatusCode } elseif ($failed) { $code = [int]$failed.StatusCode }
    $redirect = $false; $location = $null
    if ($limit -eq 0) {
        $exceeded = @(@($failure) + $quiet | Where-Object { $_ -and [string]$_.FullyQualifiedErrorId -like 'MaximumRedirectExceeded*' }).Count -gt 0
        if ($code -ge 300 -and $code -lt 400) { $redirect = $true }
        elseif ($exceeded) { $redirect = $true; $code = 302 }
    }
    if ($redirect) {
        try {
            if ($response) { $location = Get-ResponseHeader $response 'Location' }
            elseif ($failed -and $failed.Headers) {
                if ($failed.Headers.PSObject.Properties['Location'] -and $failed.Headers.Location) { $location = [string]$failed.Headers.Location.OriginalString }
                else { $location = [string]$failed.Headers['Location'] }
            }
        } catch { }
        $response = $null
    }
    return @{ Response = $response; Code = $code; Redirect = $redirect; Location = $location; Failure = $failure }
}

# One POST without retries. Returns @{ Code = <int, 0 on network error>; Text; Raw (bytes); Signature; Error; CertError;
# Redirect ($true: the server answered with a redirect, Error says where to) }.
function Invoke-AgentPost([string]$Uri, [byte[]]$Body, [hashtable]$Headers, [int]$TimeoutSec = 60) {
    $text = $null; $raw = $null; $sig = $null; $err = $null; $cert = $false
    $w = Invoke-AgentWeb @{ Uri = $Uri; Method = 'Post'; Body = $Body; ContentType = 'application/json; charset=utf-8'; Headers = $Headers; TimeoutSec = $TimeoutSec }
    $code = $w.Code
    if ($w.Redirect) { $err = Get-RedirectText $Uri $w.Location }
    elseif ($w.Response) {
        $raw = $w.Response.RawContentStream.ToArray()
        $text = [Text.Encoding]::UTF8.GetString($raw)
        $sig = Get-ResponseHeader $w.Response 'X-TopFeed-Signature'
    } elseif ($w.Failure) {
        $failure = $w.Failure
        if ($failure.ErrorDetails) { $text = $failure.ErrorDetails.Message }
        $failed = if ($failure.Exception.PSObject.Properties['Response']) { $failure.Exception.Response } else { $null }
        if (-not $text -and $failed -and $failed -is [Net.HttpWebResponse]) {
            try {
                $stream = $failed.GetResponseStream()
                if ($stream) {
                    $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8)
                    $text = $reader.ReadToEnd()
                    $reader.Dispose()
                }
            } catch { }
        }
        $err = $failure.Exception.Message
        if (-not $code) { $cert = Test-CertificateError $failure.Exception }
    }
    return @{ Code = $code; Text = $text; Raw = $raw; Signature = $sig; Error = $err; CertError = $cert; Redirect = [bool]$w.Redirect }
}

function Invoke-AgentRequest([string]$Uri, [string]$Json, [hashtable]$Headers) {
    # Returns @{ Code = <int, 0 on network error>; Status = <server status string>; Message = ...; Redirect } with retries
    # for network errors, 429 and 5xx.
    $body = [Text.Encoding]::UTF8.GetBytes($Json)
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        $p = Invoke-AgentPost $Uri $body $Headers 60
        $code = $p.Code; $text = $p.Text; $err = $p.Error
        # A redirect is an answer, not an outage: trying again does not help.
        if ($p.Redirect) { return @{ Code = $code; Status = $null; Message = $err; Bytes = $body.Length; Redirect = $true } }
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
        Write-AgentLog "Request to $Uri failed ($reason); attempt $attempt of 4" 'WARN' -Transient
        if ($attempt -lt 4) { Start-Sleep -Seconds $wait }
    }
    return @{ Code = 0; Status = $null; Message = 'server not reachable'; Bytes = $body.Length }
}

function Invoke-Enrollment([string]$BaseUrl, [string]$Key, [object]$Payload, [string]$Secret, [string]$Reason) {
    $request = [ordered]@{
        agent_id = $Payload.agent_id; secret = $Secret; hostname = $Payload.hostname; serial_number = $Payload.serial_number
        smbios_uuid = $Payload.smbios_uuid; manufacturer = $Payload.manufacturer; model = $Payload.model
        os_name = if ($Payload.os) { $Payload.os.name } else { $null }; agent_version = $AgentVersion; reason = $Reason
    }
    Repair-PlainValues $request
    $headers = @{}
    if ($Key) { $headers['X-Enrollment-Key'] = $Key }
    return Invoke-AgentRequest "$($BaseUrl.TrimEnd('/'))/api/v1/agent/enroll" ($request | ConvertTo-Json -Compress) $headers
}

# Enrols if needed and sends the inventory. Returns $true when the server accepted it (also while waiting for approval).
# Windows PowerShell 5.1 writes a value that carries PowerShell's extra properties as an object: a text read from the
# registry or a file ({"value": "...", "PSPath": ...}), or an object where a text was meant. The text keeps those
# properties as long as it is the same string, even after [string]. So every text in the payload is replaced by a new
# string and every other object by its text, in place; lists and dictionaries stay as they are.
function Get-PlainScalar($Value) {
    if ($null -eq $Value) { return $null }
    if ($Value -is [bool] -or $Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [decimal] -or
        $Value -is [single] -or $Value -is [int16] -or $Value -is [uint16] -or $Value -is [uint32] -or $Value -is [uint64] -or $Value -is [byte]) { return $Value }
    return (-join ([string]$Value).ToCharArray())
}

function Repair-PlainValues($Node) {
    if ($Node -is [System.Collections.IDictionary]) {
        foreach ($k in @($Node.Keys)) {
            $v = $Node[$k]
            if ($v -is [System.Collections.IDictionary] -or $v -is [System.Collections.IList]) { Repair-PlainValues $v }
            else { $Node[$k] = Get-PlainScalar $v }
        }
    } elseif ($Node -is [System.Collections.IList]) {
        for ($i = 0; $i -lt $Node.Count; $i++) {
            $v = $Node[$i]
            if ($v -is [System.Collections.IDictionary] -or $v -is [System.Collections.IList]) { Repair-PlainValues $v }
            else { $Node[$i] = Get-PlainScalar $v }
        }
    }
}

function Send-Inventory([string]$BaseUrl, [string]$Key, [object]$Payload) {
    Repair-PlainValues $Payload
    $json = $Payload | ConvertTo-Json -Depth 8 -Compress
    for ($round = 1; $round -le 2; $round++) {
        $secret = Read-AgentSecret
        if (-not $secret) {
            # Said to TopFeed too: the admin sees on the Agent approvals page why the device asks again.
            $why = if ($script:CredentialRefused) { $script:CredentialRefused } elseif ($script:SecretProblem) { $script:SecretProblem } else { 'no saved credential' }
            if ($script:AgentIdCreated) { $why += '; the agent ID was created in this run (no earlier agent state on this device)' }
            Write-AgentLog "Registering with TopFeed as agent $($Payload.agent_id): $why."
            $secret = Get-RandomSecret
            $e = Invoke-Enrollment $BaseUrl $Key $Payload $secret "$why. Running as $(Get-RunAccount), agent $AgentVersion."
            if ($e.Redirect) { Write-AgentLog "Registration failed: $($e.Message)" 'ERROR'; return $false }
            if ($e.Code -ne 200) { Write-AgentLog "Registration failed (HTTP $($e.Code)): $($e.Message)" 'ERROR'; return $false }
            Save-AgentSecret $secret
            Clear-EnrollmentKey
            if ($e.Status -eq 'approved') { Write-AgentLog 'Registered and approved.' }
            else { Write-AgentLog 'Registered. An administrator has to approve this device in TopFeed (Agent approvals).' }
        }
        $headers = @{ 'X-Agent-Id' = $Payload.agent_id; 'X-Agent-Secret' = $secret }
        $r = Invoke-AgentRequest "$($BaseUrl.TrimEnd('/'))/api/v1/ingest/device" $json $headers
        if ($r.Redirect) { Write-AgentLog "The inventory was not sent: $($r.Message)" 'ERROR'; return $false }
        switch ($r.Code) {
            202 {
                if ($r.Status -eq 'pending_approval') { Write-AgentLog "Inventory delivered ($([math]::Round($r.Bytes / 1KB)) KB). Waiting for approval by an administrator." }
                else {
                    Write-AgentLog "Sent inventory ($([math]::Round($r.Bytes / 1KB)) KB): accepted."
                    # A held inventory is replaced by the next one, so the notes stay until one is accepted.
                    Clear-AgentNotes $script:NotesTakenAt
                }
                return $true
            }
            401 {
                # Unknown or revoked credential: register again (a revoked device needs a new approval).
                Write-AgentLog "Credential not accepted ($($r.Status)); registering again." 'WARN'
                $script:CredentialRefused = "TopFeed did not accept the saved credential ($($r.Status))"
                Clear-AgentSecret
                $Key = $null
                continue
            }
            403 { Write-AgentLog 'This device was rejected by an administrator. No inventory is accepted.' 'ERROR'; return $false }
            0 { Write-AgentLog 'Server not reachable; the next scheduled run tries again.' 'ERROR' -Transient; return $false }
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

# Small local state of the installed agent: when the next check-in is due, when the last report went out (Unix seconds)
# and the fingerprints of the software in it. Only used by scheduled runs.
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
            platform = 'windows'; allow_update = [bool]$AllowUpdate; allow_extensions = [bool]$AllowExtensions; collect_access = [bool]$CollectAccess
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
        if ($r.Redirect) { Write-AgentLog "Check-in at $s failed: $($r.Error)" 'WARN'; continue }
        if ($r.Code) { return @{ Code = $r.Code; Answer = $null; Server = $s } }
        if ($r.CertError) { Write-AgentLog "Check-in at $s failed: this device does not trust the server certificate." 'WARN' }
    }
    return @{ Code = 0; Answer = $null; Server = $null }
}

# True when the automatic update to $Version failed less than 24 hours ago (remembered in the state file).
function Test-UpdateRecentlyFailed([object]$State, [string]$Version, [long]$Now) {
    if (-not $State -or -not $State.PSObject.Properties['update_failed_version'] -or -not $State.PSObject.Properties['update_failed_at']) { return $false }
    if ([string]$State.update_failed_version -ne $Version -or -not $State.update_failed_at) { return $false }
    $age = $Now - [long]$State.update_failed_at
    return ($age -ge 0 -and $age -lt 86400)
}

function Test-OwnScheduleDue([object]$State, [int]$Hours) {
    if (-not $State.PSObject.Properties['last_report_at'] -or -not $State.last_report_at) { return $true }
    return ((Get-Now) - [long]$State.last_report_at) -ge ($Hours * 3600 - 300)
}

# Scheduled run: check in, then report when TopFeed (or, without an answer, the agent's own interval) says so, or when
# the installed software changed since the last report.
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
                # An older TopFeed does not say: the device's own setting counts.
                if ($a.PSObject.Properties['access'] -and $null -ne $a.access) { $script:AccessWanted = [bool]$a.access }
                if ($a.update) {
                    if (-not $AllowUpdate) {
                        Write-AgentLog "TopFeed offers agent $($a.latest_version), but this device does not allow updates from TopFeed (-AllowUpdate). Run -Update on the device."
                    } elseif ((Get-UpdateMode $SkipCertificateCheck $target) -eq 'none') {
                        Write-AgentLog "TopFeed offers agent $($a.latest_version), but the certificate check is off and the agent has no TopFeed key, so it does not replace itself. Run the install command again." 'WARN'
                    } elseif (-not (Test-UpdateRecentlyFailed $state ([string]$a.latest_version) $now)) {
                        if (Update-Agent $target $true) { return $true }
                        # Not again at every check-in (each try is a download): the next try for this version is in 24 hours.
                        Save-AgentState @{ update_failed_version = [string]$a.latest_version; update_failed_at = $now; update_failed_reason = [string]$script:UpdateError }
                        Write-AgentLog "The automatic update to agent $($a.latest_version) failed; the agent tries it again in 24 hours. -Update on the device tries at once." 'WARN'
                    }
                }
                if ($a.report) { Write-AgentLog "Report due: $($a.reason)." }
                # While the device waits for approval nothing is shown in TopFeed, so a change can wait as well.
                elseif (-not $NoSoftware -and $a.status -eq 'ok' -and (Invoke-Safely { Test-SoftwareChanged $state (Get-InstalledSoftware) })) {
                    Write-AgentLog 'Report due: software was installed, updated or removed since the last report.'
                }
                else { return $null }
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
        $url = "$($BaseUrl.TrimEnd('/'))/api/v1/agent/extensions/$name"
        $w = Invoke-AgentWeb @{ Uri = $url; Headers = @{ 'X-Agent-Id' = $AgentId; 'X-Agent-Secret' = $Secret }; TimeoutSec = 60 }
        if ($w.Redirect) { Write-AgentLog "Extension $name could not be downloaded: $(Get-RedirectText $url $w.Location)" 'WARN'; continue }
        if (-not $w.Response) { Write-AgentLog "Extension $name could not be downloaded: $(if ($w.Failure) { $w.Failure.Exception.Message } else { "HTTP $($w.Code)" })" 'WARN'; continue }
        $bytes = $w.Response.RawContentStream.ToArray()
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
    $w = Invoke-AgentWeb @{ Uri = $url; TimeoutSec = 60 }
    if ($w.Redirect) { return @{ Error = "Downloading the agent from $BaseUrl failed: $(Get-RedirectText $url $w.Location)" } }
    if (-not $w.Response) { return @{ Error = "Downloading the agent from $BaseUrl failed: $(if ($w.Failure) { $w.Failure.Exception.Message } else { "HTTP $($w.Code)" })" } }
    $bytes = $w.Response.RawContentStream.ToArray()
    $signature = Get-ResponseHeader $w.Response 'X-TopFeed-Signature'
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
    $script:UpdateError = $null
    $download = Get-AgentScript $BaseUrl (Get-SigningKey)
    if ($download.Error) { $script:UpdateError = $download.Error; Write-AgentLog $download.Error 'ERROR'; return $false }
    $bytes = $download.Bytes
    $version = $download.Version
    if ([version]$version -lt [version]$AgentVersion -or ($Automatic -and [version]$version -le [version]$AgentVersion)) {
        $script:UpdateError = "TopFeed hands out agent $version, not newer than this one ($AgentVersion); nothing was changed."
        Write-AgentLog $script:UpdateError 'WARN'
        return $false
    }
    if (-not (Test-FolderSealed $InstallDir)) {
        $script:UpdateError = "$InstallDir is not a folder that SYSTEM and Administrators alone control; the update was not started. Install the agent again with -Install."
        Write-AgentLog $script:UpdateError 'ERROR'
        return $false
    }
    [IO.File]::WriteAllBytes($new, $bytes)
    Write-AgentLog "Updating the agent from $AgentVersion to $version."
    $hours = if ($installed.interval_hours) { [int]$installed.interval_hours } else { 4 }
    $argList = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $new, '-Install', '-Server', [string]$installed.server, '-IntervalHours', [string]$hours)
    if ($installed.PSObject.Properties['insecure'] -and $installed.insecure) { $argList += '-Insecure' }
    if ($installed.PSObject.Properties['no_software'] -and $installed.no_software) { $argList += '-NoSoftware' }
    if ($installed.PSObject.Properties['non_persistent_vdi'] -and $installed.non_persistent_vdi) { $argList += '-NonPersistentVdi' }
    # The two switches go over as TOPFEED_ALLOW_* (1 or 0), not as "-AllowUpdate:$false": Windows PowerShell 5.1 passes
    # "$false" after -File as text, which a switch does not take, and the new script stopped before its first line.
    if ($AllowUpdate) { $argList += '-AllowUpdate' }
    if ($AllowExtensions) { $argList += '-AllowExtensions' }
    if ($CollectAccess) { $argList += '-CollectAccess' }
    $savedEnv = @{ TOPFEED_ALLOW_UPDATE = $env:TOPFEED_ALLOW_UPDATE; TOPFEED_ALLOW_EXTENSIONS = $env:TOPFEED_ALLOW_EXTENSIONS; TOPFEED_COLLECT_ACCESS = $env:TOPFEED_COLLECT_ACCESS }
    $env:TOPFEED_ALLOW_UPDATE = if ($AllowUpdate) { '1' } else { '0' }
    $env:TOPFEED_ALLOW_EXTENSIONS = if ($AllowExtensions) { '1' } else { '0' }
    $env:TOPFEED_COLLECT_ACCESS = if ($CollectAccess) { '1' } else { '0' }
    $ps = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    # The installation puts a new folder in place of this one. Windows refuses that while a process stands in the
    # folder, and PowerShell starts a program in its current location: so neither this process nor the new one does.
    Exit-InstallFolder
    Push-Location -LiteralPath $env:SystemRoot
    # What the installation says is shown (and kept for the reason TopFeed shows), not returned with this function's result.
    $said = New-Object System.Collections.ArrayList
    try {
        # In its own scope with Continue: under Stop, Windows PowerShell 5.1 would throw at the first line on stderr.
        & { $ErrorActionPreference = 'Continue'; & $ps @argList 2>&1 } | ForEach-Object {
            $text = if ($_ -is [Management.Automation.ErrorRecord]) { $_.Exception.Message } else { [string]$_ }
            if ($text.Trim()) { [void]$said.Add($text.Trim()); Write-Host "  $text" }
        }
    } finally {
        Pop-Location
        foreach ($n in $savedEnv.Keys) {
            if ($null -eq $savedEnv[$n]) { Remove-Item -Path "Env:$n" -ErrorAction SilentlyContinue } else { Set-Item -Path "Env:$n" -Value $savedEnv[$n] }
        }
    }
    $exit = $LASTEXITCODE
    # Everything was checked with the folder as it was; it is a new one now.
    $script:TrustedItems = @{}
    if (Test-Path -LiteralPath $new) { Remove-Item -LiteralPath $new -Force -ErrorAction SilentlyContinue }
    $now = Invoke-Safely { Get-Content $target -Raw }
    if ($now -and [regex]::IsMatch($now, "(?m)^\`$AgentVersion = '$([regex]::Escape($version))'")) { Write-AgentLog "Agent $version is installed."; return $true }
    $last = @($said | Select-Object -Last 3) -join ' '
    if ($last.Length -gt 600) { $last = $last.Substring(0, 600) + '...' }
    $script:UpdateError = "The installation of agent $version ended with exit code $exit$(if ($last) { ": $last" } else { '' }); the previous script stays installed."
    Write-AgentLog "The update did not complete; the previous script stays installed. $(if ($last) { "The installation said: $last" } else { 'The installation said nothing.' })" 'ERROR'
    return $false
}

# ---------------------------------------------------------------------------------------------------------------------
# Install / uninstall
# ---------------------------------------------------------------------------------------------------------------------

# Folders an installation leaves beside $InstallDir when it is interrupted: TopFeed.new-<id> (the new folder before it
# is put in place) and TopFeed.old-<id> (the previous folder after it was moved away).
function Get-InstallLeftovers {
    try {
        $parent = New-Object IO.DirectoryInfo (Split-Path -Parent $InstallDir)
        $pattern = '^' + [regex]::Escape((Split-Path -Leaf $InstallDir)) + '\.(new|old)-[0-9a-f]{32}$'
        return @($parent.GetFileSystemInfos() | Where-Object { $_.Name -match $pattern })
    } catch { return @() }
}

function Move-WithRetry([string]$From, [string]$To, [int]$Tries = 20, [bool]$ClearEmptyTarget = $false) {
    for ($try = 1; ; $try++) {
        try { [IO.Directory]::Move($From, $To); return }
        catch {
            if ($try -ge $Tries) { throw }
            # A run of the agent that started in between may have created the (empty) folder again.
            if ($ClearEmptyTarget) { try { [IO.Directory]::Delete($To, $false) } catch { } }
            Start-Sleep -Milliseconds 500
        }
    }
}

# True when the file has more than one name (hard link). LinkType says so in Windows PowerShell 5.1 and PowerShell 7
# (it reads the link count from the open file); fsutil is asked as well. Best effort: when neither can read the file,
# the answer is "no".
function Test-HardLinked([string]$Path) {
    try { if ([string](Get-Item -LiteralPath $Path -Force -ErrorAction Stop).LinkType -eq 'HardLink') { return $true } } catch { }
    try {
        if ($env:SystemRoot) {
            $names = @(& (Join-Path $env:SystemRoot 'System32\fsutil.exe') hardlink list $Path 2>$null)
            if ($LASTEXITCODE -eq 0 -and $names.Count -gt 1) { return $true }
        }
    } catch { }
    return $false
}

function Get-StreamDescriptor([IO.FileStream]$Stream) {
    if ($Stream.PSObject.Methods['GetAccessControl']) { return ConvertTo-PlainDescriptor $Stream.GetAccessControl() }   # .NET Framework
    return ConvertTo-PlainDescriptor ([System.IO.FileSystemAclExtensions]::GetAccessControl($Stream))
}

# Copies one file of the earlier folder into the new one, when it is trusted: no link, one name only, and owner and
# access list (read from the open file, so the file that is checked is the file that is copied) pass
# Test-DescriptorTrusted. Throws with the reason otherwise. The copy inherits the access list of the new folder.
function Copy-TrustedFile([string]$Source, [string]$Destination) {
    if ([IO.File]::GetAttributes($Source) -band [IO.FileAttributes]::ReparsePoint) { throw 'it is a link' }
    $in = $null
    for ($try = 1; -not $in; $try++) {
        # Others may read meanwhile, but not write, rename or delete.
        try { $in = [IO.File]::Open($Source, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read) }
        catch { if ($try -ge 5) { throw "it could not be opened ($($_.Exception.Message))" }; Start-Sleep -Milliseconds 300 }
    }
    try {
        if ([IO.File]::GetAttributes($Source) -band [IO.FileAttributes]::ReparsePoint) { throw 'it is a link' }
        if (-not (Test-DescriptorTrusted (Get-StreamDescriptor $in))) { throw 'it does not belong to SYSTEM or Administrators, or other users can change it' }
        if (Test-HardLinked $Source) { throw 'it is a hard link (the file has a second name elsewhere)' }
        if ($in.Length -gt 256MB) { throw 'it is larger than 256 MB' }
        $out = [IO.File]::Open($Destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $in.CopyTo($out) } finally { $out.Dispose() }
    } finally { $in.Dispose() }
    try { [IO.File]::SetLastWriteTimeUtc($Destination, [IO.File]::GetLastWriteTimeUtc($Source)) } catch { }
}

# Copies the content of the earlier folder $Source into the new folder $Target: files that pass Copy-TrustedFile, and
# folders that are no link and belong to SYSTEM, Administrators or TrustedInstaller. Everything else is left out and
# added to $Skipped ("name: reason"). $Exclude: names directly in $Source that are not wanted.
function Copy-TrustedItems([string]$Source, [string]$Target, [System.Collections.ArrayList]$Skipped, [string[]]$Exclude = @(), [string]$Relative = '', [int]$Depth = 0) {
    foreach ($info in @((New-Object IO.DirectoryInfo $Source).GetFileSystemInfos())) {
        if ($Exclude -contains $info.Name) { continue }
        $name = if ($Relative) { "$Relative\$($info.Name)" } else { $info.Name }
        try {
            if ($info.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'it is a link' }
            if ($info.Attributes -band [IO.FileAttributes]::Directory) {
                if ($Depth -ge 8) { throw 'it is nested too deeply' }
                if ($TrustedSids -notcontains (Get-PathDescriptor $info.FullName).Owner) { throw 'the folder does not belong to SYSTEM or Administrators' }
                $sub = Join-Path $Target $info.Name
                [void][IO.Directory]::CreateDirectory($sub)
                Copy-TrustedItems $info.FullName $sub $Skipped @() $name ($Depth + 1)
            } else {
                Copy-TrustedFile $info.FullName (Join-Path $Target $info.Name)
            }
        } catch { [void]$Skipped.Add("${name}: $($_.Exception.Message)") }
    }
}

# Removes the scheduled task of an earlier installation when it would run a script from a folder that is not sealed
# (SYSTEM would run whatever another user puts there), and says so. Called when an installation fails or refuses.
function Remove-UntrustedTask {
    try {
        if (-not (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue)) { return }
        $scriptFile = Join-Path $InstallDir 'topfeed-agent.ps1'
        if ((Test-FolderSealed $InstallDir) -and (-not (Test-Path -LiteralPath $scriptFile) -or (Invoke-Safely { Test-PathSafe $scriptFile }))) { return }
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
        $text = "The scheduled task '$TaskName' of an earlier installation ran $scriptFile as SYSTEM, but $InstallDir is not a folder that SYSTEM and Administrators alone control. THE TASK WAS REMOVED, so this device no longer reports. Check what is in the folder, remove it with -Uninstall and install the agent again."
        Write-AgentLog $text 'ERROR'
        Write-AgentEvent $text
    } catch {
        $text = "The scheduled task '$TaskName' may still run a script from $InstallDir, which is not a folder that SYSTEM and Administrators alone control, and it could not be removed ($($_.Exception.Message)). Remove the task and the folder with -Uninstall."
        Write-AgentLog $text 'ERROR'
        Write-AgentEvent $text
    }
}

# Puts a new, sealed folder in place of $InstallDir and returns nothing; throws when that is not possible (then the
# previous folder is still, or again, in its place). Steps:
#   1. create TopFeed.new-<random> with the final owner and access list (New-SealedDirectory);
#   2. copy into it what the previous folder holds and SYSTEM and Administrators control alone (settings, state,
#      agent ID and secret, custom.d, managed.d, logs: Copy-TrustedItems), and the agent script;
#   3. move the previous folder away to TopFeed.old-<random>, move the new one into place;
#   4. check that $InstallDir now is the folder from step 1 (sealed descriptor, the marker written in step 2);
#   5. delete the previous folder without going through links.
# The folder object the agent ends up using is always one this installation created: a folder another user prepared,
# or still holds open, is never kept, whatever its owner and access list look like.
function Install-AgentFolder([string]$BaseUrl) {
    Exit-InstallFolder
    $source = $null
    if (Get-EntryInfo $InstallDir) { $source = $InstallDir }
    $leftovers = @(Get-InstallLeftovers)
    if (-not $source) {
        # An installation that was interrupted between the two moves: its previous folder still has the agent's state.
        $kept = $leftovers | Where-Object { $_.Name -match '\.old-' -and ($_.Attributes -band [IO.FileAttributes]::Directory) -and -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        if ($kept) { $source = $kept.FullName; Write-AgentLog "Taking over the state from $source (left by an interrupted installation)." }
    }
    foreach ($leftover in $leftovers) {
        if ($leftover.FullName -eq $source) { continue }
        try { Remove-TreeSafely $leftover.FullName } catch { Write-AgentLog "$($leftover.FullName) (left by an earlier installation) could not be removed: $($_.Exception.Message)" 'WARN' }
    }

    $id = [guid]::NewGuid().ToString('N')
    $staging = "$InstallDir.new-$id"
    $old = "$InstallDir.old-$id"
    $marker = '.topfeed-install'
    $markerValue = Get-RandomSecret
    $skipped = New-Object System.Collections.ArrayList
    $sourceIsFolder = $false
    New-SealedDirectory $staging
    try {
        [IO.File]::WriteAllText((Join-Path $staging $marker), $markerValue)
        if ($source) {
            $info = Get-EntryInfo $source
            $sourceIsFolder = [bool](($info.Attributes -band [IO.FileAttributes]::Directory) -and -not ($info.Attributes -band [IO.FileAttributes]::ReparsePoint))
            if (-not $sourceIsFolder) {
                [void]$skipped.Add("${source}: it is a link or not a folder (the link itself was removed, what it points to was not touched)")
            } elseif ($TrustedSids -notcontains (Invoke-Safely { (Get-PathDescriptor $source).Owner })) {
                [void]$skipped.Add("${source} and everything in it: the folder does not belong to SYSTEM or Administrators")
            } else {
                # The script is written anew below; extensions are only kept when this installation allows them.
                $exclude = @('topfeed-agent.ps1', 'topfeed-agent.new.ps1', $marker)
                if (-not $AllowExtensions) { $exclude += (Split-Path -Leaf $ManagedDir) }
                Copy-TrustedItems $source $staging $skipped $exclude
            }
        }
        $scriptFile = Join-Path $staging 'topfeed-agent.ps1'
        if ($PSCommandPath -and (Test-Path -LiteralPath $PSCommandPath)) {
            Copy-Item -LiteralPath $PSCommandPath -Destination $scriptFile -Force
        } else {
            # Started via irm | iex: fetch the script from the server. With a TopFeed key (the one in this script, else the
            # saved one) the download must be signed with it.
            $scriptKey = Get-Placeholder $ConfiguredSigningKey
            if (-not (Test-SigningKeyFormat $scriptKey)) { $scriptKey = Get-SigningKey }
            $download = Get-AgentScript $BaseUrl $scriptKey
            if ($download.Error) { throw $download.Error }
            [IO.File]::WriteAllBytes($scriptFile, $download.Bytes)
        }

        # From here on the name $InstallDir changes hands. A file open in the previous folder, or a process standing in
        # it, makes the first move fail: then nothing has changed.
        $moved = $false
        if ($source -eq $InstallDir -and -not $sourceIsFolder) {
            # A link (or a file) with the folder's name: only the link itself is removed, nothing behind it.
            Remove-TreeSafely $InstallDir
            $old = $null
        } elseif ($source -eq $InstallDir) {
            try { Move-WithRetry $InstallDir $old }
            catch { throw "$InstallDir could not be replaced by the new folder, because it is in use (a running agent, an open file, or a console or program standing in the folder): $($_.Exception.Message) Nothing was changed. Close what uses the folder and install again." }
            $moved = $true
        } elseif ($source) { $old = $source }
        try { Move-WithRetry $staging $InstallDir 20 $true }
        catch {
            $why = $_.Exception.Message
            $back = $false
            if ($moved) { try { Move-WithRetry $old $InstallDir 20 $true; $back = $true } catch { } }
            if ($back) { throw "The new folder could not be put in place of $InstallDir ($why). The previous folder is back in its place; nothing was changed." }
            $keptText = if ($moved) { " The previous folder is kept as $old." } else { '' }
            throw "The new folder could not be put in place of $InstallDir ($why): something else took the name during the installation.$keptText Check what $InstallDir is now, remove it with -Uninstall and install again."
        }
    } catch {
        try { if (Get-EntryInfo $staging) { Remove-TreeSafely $staging } } catch { }
        throw
    }
    $script:TrustedItems = @{}

    # The name must now stand for the folder created above. Checked before anything is registered to run from it.
    $found = Invoke-Safely { [IO.File]::ReadAllText((Join-Path $InstallDir $marker)) }
    if (-not (Test-FolderSealed $InstallDir) -or $found -ne $markerValue) {
        throw "$InstallDir is not the folder this installation created (someone replaced it during the installation), so nothing is run from it. Check what is in the folder, remove it with -Uninstall and install again."
    }
    try { [IO.File]::Delete((Join-Path $InstallDir $marker)) } catch { }

    # The previous folder is deleted, unless something in it was not taken over: then it stays as it is for the
    # administrator to look at, until the next installation.
    if ($old -and $skipped.Count -eq 0 -and (Get-EntryInfo $old)) {
        try { Remove-TreeSafely $old }
        catch { Write-AgentLog "The previous folder $old could not be removed completely ($($_.Exception.Message)); the next installation removes it." 'WARN' }
    }
    if ($skipped.Count -gt 0) {
        $list = (@($skipped | Select-Object -First 20) -join '; ')
        if ($skipped.Count -gt 20) { $list += "; and $($skipped.Count - 20) more" }
        $where = if ($old -and (Get-EntryInfo $old)) { " They are still in $old, which the next installation or update removes: to keep one, check it and copy it into $InstallDir as administrator." } else { '' }
        Write-AgentLog "Not taken over into the new $InstallDir, because SYSTEM and Administrators do not control them alone: $list.$where" 'WARN'
    }
}

function Install-Agent([string]$BaseUrl, [string]$Key, [int]$Hours, [bool]$SkipCertificateCheck) {
    if (-not (Test-Admin)) { throw 'Installing needs an elevated PowerShell (Run as administrator).' }
    $lock = Enter-InstallLock
    try {
        Install-AgentFolder $BaseUrl
        $target = Join-Path $InstallDir 'topfeed-agent.ps1'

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
        $cfg.collect_access = [bool]$CollectAccess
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
        # Once more right before the task is registered: it runs the script in this folder as SYSTEM.
        if (-not (Test-FolderSealed $InstallDir) -or -not (Test-PathSafe $target)) { throw "$InstallDir or the script in it is no longer what this installation created; no scheduled task was registered." }
        Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger @($repeat, $boot) -Principal $principal -Settings $settings -Description 'Sends device inventory to TopFeed.' -Force | Out-Null
    } catch {
        # A task of an earlier installation must not keep running a script from a folder others can write to.
        Remove-UntrustedTask
        throw
    } finally { Exit-InstallLock $lock }
    Write-AgentLog "Installed agent $AgentVersion to $InstallDir; scheduled task '$TaskName' checks in with TopFeed every $CheckInMinutes minutes as SYSTEM (own report interval if TopFeed cannot be asked: $Hours h)."
    if ($cfg.Contains('signing_key')) { Write-AgentLog "The agent trusts TopFeed's signing key $(Get-KeyId $cfg.signing_key)." }
    else { Write-AgentLog 'No TopFeed signing key in this script; the agent gets it at its first check-in over a verified HTTPS connection.' }
    Write-AgentLog "Updates started by TopFeed: $(if ($AllowUpdate) { 'allowed' } else { 'not allowed (-AllowUpdate)' }). Extensions from TopFeed: $(if ($AllowExtensions) { 'allowed' } else { 'not allowed (-AllowExtensions)' }). Accounts and access: $(if ($CollectAccess) { 'collected while TopFeed takes them' } else { 'not collected (-CollectAccess)' })."
}

# Removes the scheduled task, the installation folder and what an interrupted installation left beside it. Links in
# the folder are removed, not followed.
function Uninstall-Agent {
    if (-not (Test-Admin)) { throw 'Uninstalling needs an elevated PowerShell (Run as administrator).' }
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) { Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false }
    Exit-InstallFolder
    $failed = @()
    foreach ($entry in @(Get-EntryInfo $InstallDir) + @(Get-InstallLeftovers)) {
        if (-not $entry) { continue }
        try { Remove-TreeSafely $entry.FullName } catch { $failed += "$($entry.FullName) ($($_.Exception.Message))" }
    }
    if ($failed.Count -gt 0) { throw "The scheduled task was removed, but not everything could be deleted: $($failed -join '; '). Close what uses the folder and run -Uninstall again." }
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

# Started via "irm | iex" without parameters: install when elevated, also over an installed agent (that is how the
# command updates it: ID, secret and state are kept), otherwise report once.
$action = 'run'
if ($Uninstall) { $action = 'uninstall' } elseif ($Update) { $action = 'update' } elseif ($Install) { $action = 'install' }
elseif ($Scheduled) { $action = 'scheduled' }
elseif ($env:TOPFEED_ACTION) { $action = $env:TOPFEED_ACTION.ToLowerInvariant() }
elseif (-not $PSCommandPath -and -not $DryRun -and (Test-Admin)) { $action = 'install' }

# An explicit -Insecure or -Insecure:$false wins, then TOPFEED_INSECURE (1 or 0), then the value written into the script,
# then the installed setting (scheduled runs only; a new install without -Insecure switches it off again).
if (-not $PSBoundParameters.ContainsKey('Insecure')) {
    if ($env:TOPFEED_INSECURE -eq '1') { $Insecure = [switch]$true }
    elseif ($env:TOPFEED_INSECURE -ne '0') {
        if ((Get-Placeholder $ConfiguredInsecure) -eq '1') { $Insecure = [switch]$true }
        elseif ($action -ne 'install' -and $installed -and $installed.PSObject.Properties['insecure'] -and $installed.insecure) { $Insecure = [switch]$true }
    }
}
# -AllowUpdate / -AllowExtensions / -CollectAccess: an explicit switch (also :$false) wins, then TOPFEED_ALLOW_* (1 or 0), then the value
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
foreach ($n in 'AllowUpdate', 'AllowExtensions', 'CollectAccess') { if ($PSBoundParameters.ContainsKey($n)) { $script:BoundSwitches[$n] = [bool]$PSBoundParameters[$n] } }
$AllowUpdate = [switch](Resolve-Allow 'AllowUpdate' $env:TOPFEED_ALLOW_UPDATE $ConfiguredAllowUpdate 'allow_update')
$AllowExtensions = [switch](Resolve-Allow 'AllowExtensions' $env:TOPFEED_ALLOW_EXTENSIONS $ConfiguredAllowExtensions 'allow_extensions')
$CollectAccess = [switch](Resolve-Allow 'CollectAccess' $env:TOPFEED_COLLECT_ACCESS $ConfiguredCollectAccess 'collect_access')

# A scheduled run whose folder other users can change must not go on, and must not end without a trace: the agent
# cannot write its log there, so the Application event log gets one entry.
if ($action -eq 'scheduled' -and (Test-Admin) -and -not (Test-InstallItemTrusted $InstallDir)) {
    Write-AgentEvent "$InstallDir is not a folder that SYSTEM and Administrators alone control (owner, access list or a link), so the scheduled run of the TopFeed agent did nothing. Check what is in the folder and install the agent again: -Install replaces the folder with a new one."
    if ($PSCommandPath) { exit 1 }
    return
}

if ($Insecure -and $action -ne 'uninstall') {
    Disable-CertificateCheck
    Write-AgentLog 'The server certificate is not verified (-Insecure). Install a trusted certificate on the server and remove this option.' 'WARN'
}

try {
    # The command run without elevation on a device where the agent is installed: a report from here would register a
    # second agent, with its ID and secret in this user's profile. Stops instead.
    if ($action -eq 'run' -and -not $PSCommandPath -and -not $DryRun -and -not (Test-Admin) -and $env:ProgramData -and [IO.Directory]::Exists($InstallDir)) {
        throw "The TopFeed agent is installed on this device. Run the command in PowerShell as administrator to install it again or update it; nothing was sent."
    }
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
            if ($result -eq $true) { Save-ReportState }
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
    if (Send-Inventory $Server $EnrollmentKey $payload) { if (Test-Path $ConfigPath) { Save-ReportState } }
    elseif ($PSCommandPath) { exit 1 }
} catch {
    Write-AgentLog $_.Exception.Message 'ERROR'
    if ($PSCommandPath) { exit 1 }
}
