<#
Archi: install, update and remove. No administrator rights are needed.
  powershell -NoProfile -ExecutionPolicy Bypass -File install.ps1             install or update (settings stay)
  ... install.ps1 -Connect claude-code,claude-desktop,codex,grok,cursor       and connect agents
  ... install.ps1 -Connect claude-code -ReadOnly                              and let them only read: nothing in a model can be changed
  ... install.ps1 -AgentOnly                                                  a computer with an agent and without Revit
  ... install.ps1 -Remove [-KeepSettings]                                     remove
#>
[CmdletBinding()]
param(
    [string]$Root = (Join-Path $env:LOCALAPPDATA 'Programs\Archi'),
    [string]$AddinDir = (Join-Path $env:APPDATA 'Autodesk\Revit\Addins\2025'),
    # Name of the add-in file; another one, with another folder, installs a copy for trying out.
    [string]$Name = 'Archi',
    [string]$Source = '',
    [string[]]$Connect = @(),
    # Where the settings of agents that are JSON files live; by default the person's own.
    [string]$AgentAppData = $env:APPDATA,
    [string]$AgentHome = $env:USERPROFILE,
    [switch]$AgentOnly,
    # The agents that are connected now get only the tools that change nothing.
    [switch]$ReadOnly,
    [switch]$Remove,
    [switch]$KeepSettings,
    [switch]$Quiet,
    [switch]$Force
)
Set-StrictMode -Version 2
$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 does not know the folder of the script yet when it fills in the parameters.
if (-not $Source) { $Source = $PSScriptRoot }
try { [Console]::OutputEncoding = New-Object Text.UTF8Encoding($false) } catch {}

$AddInId = '6f0b7c52-3d0e-4a7e-9a41-0c6f1f2a8d25'
$HostClass = 'Archi.Revit.Host'
$KeyNames = 'serve-key', 'serve-read-key', 'remote-key'
$AllAgents = 'claude-code', 'claude-desktop', 'codex', 'grok', 'cursor'
$Connect = @($Connect | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$Root = [IO.Path]::GetFullPath($Root)
$AddinDir = [IO.Path]::GetFullPath($AddinDir)
$Exe = Join-Path $Root 'archi.exe'
$Manifest = Join-Path $AddinDir "$Name.addin"
$DefaultAddins = Join-Path $env:APPDATA 'Autodesk\Revit\Addins\2025'
$MachineAddins = Join-Path $env:ProgramData 'Autodesk\Revit\Addins\2025'
$Utf8 = New-Object Text.UTF8Encoding($false)

function Say($text) { Write-Host $text }
function Warn($text) { Write-Host "  ! $text" -ForegroundColor Yellow }
function Stop-Setup($text) { Write-Host "Not done: $text" -ForegroundColor Red; exit 1 }

function Read-Json($path) {
    if (-not (Test-Path -LiteralPath $path)) { return New-Object PSObject }
    $text = [IO.File]::ReadAllText($path)
    if (-not $text.Trim()) { return New-Object PSObject }
    return $text | ConvertFrom-Json
}
function Save-Json($path, $value) {
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    [IO.File]::WriteAllText($path, ($value | ConvertTo-Json -Depth 20), $Utf8)
}
function Set-Field($object, $field, $value) { $object | Add-Member -NotePropertyName $field -NotePropertyValue $value -Force }
function Has-Field($object, $field) { return $null -ne $object.PSObject.Properties[$field] }

# A file in use (the add-in in a running Revit, the program under an agent) cannot be overwritten but can be renamed:
# the running one goes on with the old file, the next start takes the new one.
function Copy-New($from, $to) {
    if ((Test-Path -LiteralPath $to) -and (Get-FileHash -LiteralPath $from).Hash -eq (Get-FileHash -LiteralPath $to).Hash) { return $false }
    New-Item -ItemType Directory -Force (Split-Path $to) | Out-Null
    if (Test-Path -LiteralPath $to) {
        try { Remove-Item -LiteralPath $to -Force }
        catch {
            try { Rename-Item -LiteralPath $to -NewName ((Split-Path $to -Leaf) + '.old-' + [guid]::NewGuid().ToString('N').Substring(0, 8)) }
            catch { Stop-Setup "the file $to is in use. Close Revit and the agents and run this again." }
        }
    }
    Copy-Item -LiteralPath $from -Destination $to
    return $true
}
function Copy-Tree($from, $to) {
    $changed = 0
    $full = (Resolve-Path -LiteralPath $from).Path
    foreach ($file in Get-ChildItem -LiteralPath $full -Recurse -File) {
        if (Copy-New $file.FullName (Join-Path $to $file.FullName.Substring($full.Length + 1))) { $changed++ }
    }
    return $changed
}

function Get-OtherManifests {
    $folders = @($AddinDir)
    if ($AddinDir -eq $DefaultAddins) { $folders += $MachineAddins }
    foreach ($folder in $folders) {
        if (-not (Test-Path -LiteralPath $folder)) { continue }
        Get-ChildItem -LiteralPath $folder -Filter *.addin -File | Where-Object { $_.FullName -ne $Manifest -and (Select-String -LiteralPath $_.FullName -SimpleMatch $HostClass -Quiet) } | ForEach-Object FullName
    }
}

function Test-System {
    $version = [Environment]::OSVersion.Version
    if ($version.Major -lt 10) { Stop-Setup 'Windows 10 or 11 is needed.' }
    if (-not [Environment]::Is64BitOperatingSystem) { Stop-Setup '64-bit Windows is needed.' }
    Say "Windows $($version.Major).$($version.Build): fine"
    if ($AgentOnly) { return }
    $revit = Join-Path $env:ProgramFiles 'Autodesk\Revit 2025\Revit.exe'
    $key = 'HKLM:\SOFTWARE\Autodesk\Revit\2025'
    if (-not (Test-Path -LiteralPath $revit) -and -not (Test-Path $key)) {
        if (-not $Force) { Stop-Setup 'Revit 2025 was not found. Install it first. For a computer that has only the agent use -AgentOnly. If Revit is there and was not found, use -Force.' }
        Warn 'Revit 2025 was not found, installing because of -Force'
    } else { Say 'Revit 2025: found' }
    # .NET 8, and .NET 10 from the update 2025.5 on: Revit says itself which one it runs on.
    $major = '8'
    $says = Join-Path (Split-Path $revit) 'RevitAPI.runtimeconfig.json'
    if ((Test-Path -LiteralPath $says) -and [IO.File]::ReadAllText($says) -match '"tfm"\s*:\s*"net(\d+)\.') { $major = $Matches[1] }
    $net = @(Get-ChildItem (Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App') -Directory -ErrorAction SilentlyContinue | Where-Object Name -like "$major.*")
    if ($net.Count) { Say ".NET $($net[-1].Name): found" }
    else { Warn ".NET $major Desktop Runtime was not found on its own. Revit brings it along; if the add-in does not load, repair the installation of Revit." }
}

function Install-Program {
    $need = @('archi.exe')
    if (-not $AgentOnly) { $need += 'revit\Archi.Revit.dll', 'revit\Archi.Revit.Engine.dll', 'revit\roslyn\Microsoft.CodeAnalysis.dll', 'revit\roslyn\Microsoft.CodeAnalysis.CSharp.dll' }
    $missing = @($need | Where-Object { -not (Test-Path -LiteralPath (Join-Path $Source $_)) })
    if ($missing.Count) { Stop-Setup "the folder $Source has no $($missing -join ', '). Unpack the whole archive, or build and pack it as the README says." }
    if (-not $AgentOnly) {
        $others = @(Get-OtherManifests)
        if ($others.Count) { Stop-Setup "Archi is already connected to Revit by another file: $($others -join ', '). Remove it (from ProgramData an administrator does that) and run this again." }
    }
    New-Item -ItemType Directory -Force $Root | Out-Null
    # Left over from updates under a running Revit; still held ones stay until the next time.
    Get-ChildItem -LiteralPath $Root -Recurse -File -Filter *.old-* | Remove-Item -Force -ErrorAction SilentlyContinue
    $open = @(Get-Process Revit -ErrorAction SilentlyContinue).Count -gt 0
    $changed = [int](Copy-New (Join-Path $Source 'archi.exe') $Exe)
    foreach ($optional in 'install.ps1', 'LICENSE') {
        if (Test-Path -LiteralPath (Join-Path $Source $optional)) { $changed += [int](Copy-New (Join-Path $Source $optional) (Join-Path $Root $optional)) }
    }
    foreach ($folder in 'licenses', 'docs') {
        if (Test-Path -LiteralPath (Join-Path $Source $folder)) { $changed += Copy-Tree (Join-Path $Source $folder) (Join-Path $Root $folder) }
    }
    if ($AgentOnly) { Say "The program is in $Root"; return }
    $before = Test-Path -LiteralPath (Join-Path $Root 'revit\Archi.Revit.dll')
    $trust = $false
    $inRevit = $changed
    $hostDll = Join-Path $Root 'revit\Archi.Revit.dll'
    if (Copy-New (Join-Path $Source 'revit\Archi.Revit.dll') $hostDll) { $trust = $true; $changed++ }
    $changed += [int](Copy-New (Join-Path $Source 'revit\Archi.Revit.Engine.dll') (Join-Path $Root 'revit\Archi.Revit.Engine.dll'))
    $changed += Copy-Tree (Join-Path $Source 'revit\roslyn') (Join-Path $Root 'revit\roslyn')
    $inRevit = $changed - $inRevit
    $xml = @"
<?xml version="1.0" encoding="utf-8"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>Archi</Name>
    <Assembly>$([Security.SecurityElement]::Escape($hostDll))</Assembly>
    <AddInId>$AddInId</AddInId>
    <FullClassName>$HostClass</FullClassName>
    <VendorId>ARCHI</VendorId>
    <VendorDescription>Archi</VendorDescription>
  </AddIn>
</RevitAddIns>
"@
    New-Item -ItemType Directory -Force $AddinDir | Out-Null
    [IO.File]::WriteAllText($Manifest, $xml, $Utf8)
    Say "The program and the add-in are in $Root (files updated: $changed), Revit finds them by $Manifest"
    if ($open -and $before -and $inRevit) { Warn 'Revit is open and still works with the old add-in. Restart Revit when it suits you.' }
    if ($trust) { Say 'At the next start Revit asks whether to trust the unsigned add-in Archi. Choose Always Load.' }
}

# An empty file shows where the settings go; one that is there stays as it is.
function Install-Settings {
    $path = Join-Path $Root 'settings.json'
    if (-not (Test-Path -LiteralPath $path)) { Save-Json $path (New-Object PSObject) }
}

function Get-JsonAgent($agent) {
    if ($agent -eq 'claude-desktop') { return Join-Path $AgentAppData 'Claude\claude_desktop_config.json' }
    return Join-Path $AgentHome '.cursor\mcp.json'
}

function Connect-Agent($agent) {
    if ($AllAgents -notcontains $agent) { Warn "the agent '$agent' is not known. Known: $($AllAgents -join ', ')"; return }
    if ($agent -in 'claude-desktop', 'cursor') {
        $path = Get-JsonAgent $agent
        $config = Read-Json $path
        if (-not (Has-Field $config 'mcpServers')) { Set-Field $config 'mcpServers' (New-Object PSObject) }
        $server = [ordered]@{ command = $Exe }
        if ($ReadOnly) { $server.args = @('--read-only') }
        Set-Field $config.mcpServers 'archi' $server
        if ((Test-Path -LiteralPath $path) -and -not (Test-Path -LiteralPath "$path.before-archi")) { Copy-Item -LiteralPath $path "$path.before-archi" }
        Save-Json $path $config
        Say "Connected $agent`: $path. Restart it."
        return
    }
    $cli = @{ 'claude-code' = 'claude'; 'codex' = 'codex'; 'grok' = 'grok' }[$agent]
    if (-not (Get-Command $cli -ErrorAction SilentlyContinue)) { Warn "there is no program $cli on this computer; settings to copy are in $(Join-Path $Root 'agents')"; return }
    $scope = @(if ($agent -eq 'claude-code') { '--scope', 'user' })
    # A repeat replaces the old entry; there may be none, and then the program says so on its own.
    $ErrorActionPreference = 'Continue'
    & $cli mcp remove @scope archi 2>&1 | Out-Null
    $words = @(if ($ReadOnly) { '--read-only' })
    & $cli mcp add @scope archi '--' $Exe @words
    if ($LASTEXITCODE -ne 0) { Warn "$cli did not accept the setting" } else { Say "Connected $agent (to check: $cli mcp list)" }
}

function Write-AgentExamples {
    $folder = Join-Path $Root 'agents'
    New-Item -ItemType Directory -Force $folder | Out-Null
    $server = [ordered]@{ mcpServers = [ordered]@{ archi = [ordered]@{ command = $Exe } } }
    foreach ($file in 'mcp.json', 'claude_desktop_config.json', 'cursor-mcp.json') { Save-Json (Join-Path $folder $file) $server }
    # A literal string of TOML keeps the backslashes of Windows.
    [IO.File]::WriteAllText((Join-Path $folder 'codex-grok-config.toml'), "[mcp_servers.archi]`ncommand = '$Exe'`n", $Utf8)
}

function Test-Installed {
    Say 'Check:'
    $hello = '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"setup","version":"1"}}}',
        '{"jsonrpc":"2.0","method":"notifications/initialized"}', '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
    $ErrorActionPreference = 'Continue'
    $answers = @($hello | & $Exe 2>$null)
    $tools = 0
    foreach ($line in $answers) {
        try { $reply = $line | ConvertFrom-Json } catch { continue }
        if ((Has-Field $reply 'id') -and $reply.id -eq 2) { $tools = @($reply.result.tools).Count }
    }
    if (-not $tools) {
        $why = (@($null | & $Exe doctor 2>&1) | Where-Object { $_ -is [Management.Automation.ErrorRecord] } | ForEach-Object { "$_" }) -join ' '
        if (-not $why) { $why = 'An antivirus may be holding it back; for details run archi doctor.' }
        Warn "the program $Exe does not answer. $why"
        return $false
    }
    Say "  ok   the program answers, tools: $tools"
    $null | & $Exe doctor
    if ($LASTEXITCODE -ne 0) { Warn 'the lines above say what is wrong and what to do; to repeat: archi doctor' }
    return $true
}

# Pictures and long replies.
function Remove-Leftovers {
    foreach ($path in (Join-Path $env:TEMP 'archi'), (Join-Path $env:LOCALAPPDATA 'Archi')) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

function Uninstall {
    foreach ($agent in 'claude-desktop', 'cursor') {
        $path = Get-JsonAgent $agent
        if (-not (Test-Path -LiteralPath $path)) { continue }
        try { $config = Read-Json $path } catch { Warn "$path cannot be read, take archi out of it yourself"; continue }
        if ((Has-Field $config 'mcpServers') -and (Has-Field $config.mcpServers 'archi') -and "$($config.mcpServers.archi.command)".StartsWith($Root, 'OrdinalIgnoreCase')) {
            $config.mcpServers.PSObject.Properties.Remove('archi')
            # A file that held nothing but Archi goes with it.
            $empty = @($config.PSObject.Properties).Count -eq 1 -and -not @($config.mcpServers.PSObject.Properties).Count
            if ($empty -and -not (Test-Path -LiteralPath "$path.before-archi")) { Remove-Item -LiteralPath $path -Force } else { Save-Json $path $config }
            Say "Disconnected $agent"
        }
        if (Test-Path -LiteralPath "$path.before-archi") { Remove-Item -LiteralPath "$path.before-archi" -Force }
    }
    # Agents with a command of their own: only when their settings name this very program.
    $files = @{ 'claude' = '.claude.json'; 'codex' = '.codex\config.toml'; 'grok' = '.grok\config.toml' }
    foreach ($cli in $files.Keys) {
        $path = Join-Path $AgentHome $files[$cli]
        if (-not (Test-Path -LiteralPath $path) -or -not (Get-Command $cli -ErrorAction SilentlyContinue)) { continue }
        $text = [IO.File]::ReadAllText($path)
        if (-not ($text.Contains($Exe) -or $text.Contains($Exe.Replace('\', '\\')))) { continue }
        $scope = if ($cli -eq 'claude') { @('--scope', 'user') } else { @() }
        $ErrorActionPreference = 'Continue'
        & $cli mcp remove @scope archi
        $ErrorActionPreference = 'Stop'
    }

    if (Test-Path -LiteralPath $Manifest) {
        if (Select-String -LiteralPath $Manifest -SimpleMatch $Root -Quiet) { Remove-Item -LiteralPath $Manifest -Force; Say "Removed the connection to Revit: $Manifest" }
        else { Warn "$Manifest belongs to another installation, it stays" }
    }
    # The keys and Revit's memory of trust belong to the person's only Archi: a copy installed elsewhere leaves them alone.
    $main = $AddinDir -eq $DefaultAddins -and -not @(Get-OtherManifests).Count
    if ($main -and -not $KeepSettings) {
        $ErrorActionPreference = 'Continue'
        foreach ($keyName in $KeyNames) { cmdkey /delete:"Archi/$keyName" 2>&1 | Out-Null }
        $ErrorActionPreference = 'Stop'
        $trust = 'HKCU:\Software\Autodesk\Revit\Autodesk Revit 2025\CodeSigning'
        if (Test-Path $trust) { Remove-ItemProperty -Path $trust -Name $AddInId -ErrorAction SilentlyContinue }
        Remove-Leftovers
    }
    if (Test-Path -LiteralPath $Root) {
        # Never a folder that is not an installation of Archi.
        if (-not (Test-Path -LiteralPath $Exe)) { Warn "there is no archi.exe in $Root, the folder stays"; return }
        $keep = @()
        if ($KeepSettings) { $keep = @('settings.json') }
        Get-ChildItem -LiteralPath $Root -Force | Where-Object { $keep -notcontains $_.Name } | ForEach-Object {
            try { Remove-Item -LiteralPath $_.FullName -Recurse -Force } catch { Warn "in use, not removed: $($_.TargetObject). Close Revit and the agents and run this again." }
        }
        if (-not @(Get-ChildItem -LiteralPath $Root -Force).Count) { Remove-Item -LiteralPath $Root -Force }
    }
    Say 'Removed. Your Revit models and drawings were not touched.'
}

if ($Remove) { Uninstall; exit 0 }
Test-System
Install-Program
Install-Settings
Write-AgentExamples
foreach ($agent in $Connect) { Connect-Agent $agent }
if (-not (Test-Installed)) { Say 'The files are in place but Archi does not work: the reason is in the line above. Correct it and run this again.'; exit 1 }
Say 'Done.'
exit 0
