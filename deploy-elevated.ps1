# Deploy the Release build to the local Lertaro plugin folder (needs admin; self-elevates).
#
# Design note: this script does NOT kill Lertaro.App.
#   install.ps1 already warns that force-killing the host can leave it in a state where
#   the search panel no longer opens. Windows allows renaming a DLL that is merely held
#   open for reading, so "rename the old file aside + copy the new one" is enough to swap
#   the build. The trade-off: you must exit Lertaro from the tray and start it again before
#   the new plugin is loaded.
#
# Usage (plain PowerShell is fine, it self-elevates):
#   powershell -ExecutionPolicy Bypass -File deploy-elevated.ps1
#
# NOTE: keep this file ASCII-only. PowerShell 5.1 on a GBK locale reads BOM-less scripts
# as ANSI, so non-ASCII comments get mojibake and can swallow the following statements.

[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$LertaroRoot = 'C:\Program Files\Lertaro'
)

$ErrorActionPreference = 'Stop'

$pluginName = 'Lertaro.Plugins.ClipboardHistory'

# $PSScriptRoot is always the script folder under -File; $MyInvocation.MyCommand.Path can
# come back empty in some nested invocations, and an empty root breaks every Join-Path below.
$repoRoot = $PSScriptRoot
if ([string]::IsNullOrEmpty($repoRoot))
{
    $repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
}

if ([string]::IsNullOrEmpty($repoRoot))
{
    Write-Host '[X] Cannot resolve script directory.' -ForegroundColor Red
    Read-Host 'Press Enter to exit'
    exit 1
}

$sourceDll = Join-Path $repoRoot ("src\{0}\bin\{1}\net10.0-windows\{0}.dll" -f $pluginName, $Configuration)
$destDir = Join-Path $LertaroRoot ("Plugins\{0}" -f $pluginName)
$targetDll = Join-Path $destDir ($pluginName + '.dll')

# The elevated window disappears on close, so keep a log of every step.
$logPath = Join-Path $repoRoot '_deploy-elevated.log'

function Write-Log([string]$text)
{
    $line = (Get-Date -Format 'HH:mm:ss') + '  ' + $text
    [System.IO.File]::AppendAllText($logPath, $line + [Environment]::NewLine, [System.Text.Encoding]::UTF8)
    Write-Host $line
}

[System.IO.File]::WriteAllText($logPath, '', [System.Text.Encoding]::UTF8)

try
{
    $identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))
    {
        Write-Log 'elevating...'
        Start-Process -FilePath 'powershell.exe' -ArgumentList @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"",
            '-Configuration', $Configuration
        ) -Verb RunAs
        exit 0
    }

    Write-Log ('source   = ' + $sourceDll)
    Write-Log ('destDir  = ' + $destDir)
    Write-Log ('src ok   = ' + (Test-Path $sourceDll) + ' / dir ok = ' + (Test-Path $destDir))

    if (-not (Test-Path $sourceDll))
    {
        throw "build output not found: $sourceDll"
    }

    if (-not (Test-Path $destDir))
    {
        New-Item -ItemType Directory -Path $destDir -Force | Out-Null
        Write-Log 'created plugin folder'
    }

    # 1. Back up the currently installed dll.
    if (Test-Path $targetDll)
    {
        $oldVersion = (Get-Item $targetDll).VersionInfo.FileVersion
        $backupDir = Join-Path 'C:\0000\tools\_archive' ("lertaro-clipboard-$oldVersion-backup")
        if (-not (Test-Path $backupDir))
        {
            New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
        }

        Copy-Item -LiteralPath $targetDll -Destination $backupDir -Force
        Write-Log ('backed up ' + $oldVersion + ' to ' + $backupDir)
    }
    else
    {
        Write-Log 'no installed dll to back up'
    }

    # 2. If the file is still there and locked by the host, rename it aside.
    if (Test-Path $targetDll)
    {
        $locked = $false
        try
        {
            $probe = [System.IO.File]::Open($targetDll, 'Open', 'ReadWrite', 'None')
            $probe.Close()
        }
        catch
        {
            $locked = $true
        }

        if ($locked)
        {
            $stale = $targetDll + '.old-' + (Get-Date -Format 'yyyyMMdd-HHmmss')
            Move-Item -LiteralPath $targetDll -Destination $stale -Force
            Write-Log ('locked by host, moved aside to ' + (Split-Path -Leaf $stale))
        }
        else
        {
            Write-Log 'not locked'
        }
    }

    # 3. Copy the new build in.
    Copy-Item -LiteralPath $sourceDll -Destination $destDir -Force
    Write-Log ('copied, target present = ' + (Test-Path $targetDll))

    # 4. Drop any leftover pdb (debug symbols embed the build machine's source paths).
    foreach ($stalePdb in @(Get-ChildItem -LiteralPath $destDir -Filter '*.pdb' -File -ErrorAction SilentlyContinue))
    {
        [System.IO.File]::Delete($stalePdb.FullName)
        Write-Log ('removed stale ' + $stalePdb.Name)
    }

    # 5. Drop renamed-aside leftovers from earlier deploys. The host no longer holds them
    #    once it has been restarted, so this is harmless; if the host still has one open the
    #    delete is skipped and retried on the next deploy.
    foreach ($aside in @(Get-ChildItem -LiteralPath $destDir -Filter '*.old-*' -File -ErrorAction SilentlyContinue))
    {
        try
        {
            [System.IO.File]::Delete($aside.FullName)
            Write-Log ('removed renamed-aside ' + $aside.Name)
        }
        catch
        {
            Write-Log ('kept ' + $aside.Name + ' (still held by the host)')
        }
    }

    $deployed = Get-Item $targetDll
    Write-Log ('OK version=' + $deployed.VersionInfo.FileVersion + ' size=' + $deployed.Length)
    Write-Log ('SHA256=' + (Get-FileHash $targetDll -Algorithm SHA256).Hash)
    Write-Host ''
    Write-Host 'NEXT: exit Lertaro from the tray icon (right click -> Exit), then start it again.' -ForegroundColor Yellow
}
catch
{
    Write-Log ('FAILED: ' + $_.Exception.Message)
    Write-Log ('at: ' + $_.InvocationInfo.PositionMessage)
    Write-Host ('[X] ' + $_.Exception.Message) -ForegroundColor Red
}

Read-Host 'Press Enter to exit'
