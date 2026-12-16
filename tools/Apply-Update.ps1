#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][int]$ManagerPid,
    [Parameter(Mandatory=$true)][long]$ManagerStartTicks,
    [Parameter(Mandatory=$true)][version]$Version
)
$ErrorActionPreference = 'Stop'
$stage = [IO.Path]::GetFullPath($PSScriptRoot)
$ticket = Split-Path -Leaf $stage
$updates = Split-Path -Parent $stage
$root = Split-Path -Parent $updates
if ($ticket -notmatch '^[0-9a-f]{32}$' -or (Split-Path -Leaf $updates) -ne 'updates') { throw 'Invalid update location' }

function Get-UpdatePath([string]$relative) {
    $full = [IO.Path]::GetFullPath((Join-Path $root $relative))
    if (-not $full.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Path outside the installation'
    }
    $check = $full
    while ($check -ne $root) {
        if ((Test-Path -LiteralPath $check) -and ((Get-Item -LiteralPath $check -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected directory link'
        }
        $check = Split-Path -Parent $check
    }
    return $full
}

function Move-ManagerDirectory([string]$from, [string]$to) {
    $source = Get-UpdatePath $from
    $destination = Get-UpdatePath $to
    for ($attempt=0; $attempt -lt 30; $attempt++) {
        try {
            [IO.Directory]::Move($source,$destination)
            return
        } catch {
            if ($attempt -eq 29) { throw }
            Start-Sleep -Milliseconds 200
        }
    }
}

$exe = Get-UpdatePath 'app\CodexMulti.exe'
$newExe = Get-UpdatePath "updates\$ticket\app\CodexMulti.exe"
$old = Get-Process -Id $ManagerPid
if ($old.StartTime.ToUniversalTime().Ticks -ne $ManagerStartTicks -or $old.Path -ne $exe) {
    throw 'Manager process changed'
}
$versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($newExe)
if ([version]::new($versionInfo.FileMajorPart,$versionInfo.FileMinorPart,$versionInfo.FileBuildPart) -ne $Version) {
    throw 'Package version changed'
}
$backup = "backups\installation\before-$ticket"
[void][IO.Directory]::CreateDirectory((Get-UpdatePath 'backups\installation'))
$boot = [Threading.EventWaitHandle]::new($false,[Threading.EventResetMode]::ManualReset,"Local\CodexMulti-Boot-$ticket")
$ready = [Threading.EventWaitHandle]::OpenExisting("Local\CodexMulti-Ready-$ticket")
[void]$ready.Set()
if (-not $old.WaitForExit(30000)) { throw 'Manager did not exit in time' }
$backedUp = $false
$swapped = $false
$child = $null
try {
    Move-ManagerDirectory 'app' $backup
    $backedUp = $true
    Move-ManagerDirectory "updates\$ticket\app" 'app'
    $swapped = $true
    $child = Start-Process -FilePath $exe -ArgumentList @('--updated',$ticket) -WorkingDirectory (Split-Path -Parent $exe) -WindowStyle Hidden -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    while (-not $boot.WaitOne(300)) {
        if ($child.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'New manager failed to start' }
    }
    try { [IO.File]::WriteAllText((Join-Path $stage 'result.txt'), 'success') } catch { }
} catch {
    $reason = $_.Exception.Message
    if ($child -and -not $child.HasExited) {
        if ($child.Path -ne $exe) { throw 'Unexpected child process' }
        $child.Kill()
        if (-not $child.WaitForExit(7000)) { throw 'New manager is still running' }
    }
    if ($swapped) { Move-ManagerDirectory 'app' "updates\$ticket\failed-app" }
    if ($backedUp) { Move-ManagerDirectory $backup 'app' }
    [IO.File]::WriteAllText((Join-Path $stage 'result.txt'), 'rollback: ' + $reason)
    Start-Process -FilePath $exe -ArgumentList @('--update-failed',$ticket) -WorkingDirectory (Split-Path -Parent $exe) -WindowStyle Hidden
    exit 1
} finally {
    $boot.Dispose()
    $ready.Dispose()
}
