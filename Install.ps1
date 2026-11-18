#requires -Version 5.1
[CmdletBinding()]
param([switch]$NoLaunch)
$ErrorActionPreference = 'Stop'
$installRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CodexMulti'
if ((Test-Path -LiteralPath $installRoot) -and (Get-Item -LiteralPath $installRoot).LinkType -eq 'Junction') { $installRoot = [string]@( (Get-Item -LiteralPath $installRoot).Target )[0] }
$appRoot = Join-Path $installRoot 'app'
$project = Join-Path $PSScriptRoot 'CodexMulti.csproj'
$running = @(Get-Process CodexMulti -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $appRoot 'CodexMulti.exe') })
foreach ($process in $running) { [void]$process.WaitForExit(5000) }
$running = @($running | Where-Object { -not $_.HasExited })
if ($running.Count -gt 0) { throw '请先从托盘退出多开管理器，再安装更新。Codex 窗口无需关闭。' }
$publishRoot = Join-Path $PSScriptRoot 'publish/win-x64'
& dotnet publish $project -c Release -r win-x64 --self-contained true -o $publishRoot --nologo
if ($LASTEXITCODE -ne 0) { throw '发布失败，原安装未改变。' }
$stagingRoot = Join-Path $installRoot ('app.staging-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($stagingRoot)
Copy-Item -LiteralPath (Join-Path $publishRoot 'CodexMulti.exe') -Destination $stagingRoot
Get-ChildItem -LiteralPath $publishRoot -Force | Where-Object { $_.Name -ne 'CodexMulti.exe' } | Copy-Item -Destination $stagingRoot -Recurse -Force
if (Test-Path -LiteralPath $appRoot) {
    $backupRoot = Join-Path $PSScriptRoot ('work/installation-backups/app-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $backupRoot))
    Move-Item -LiteralPath $appRoot -Destination $backupRoot
}
Move-Item -LiteralPath $stagingRoot -Destination $appRoot
$exe = Join-Path $appRoot 'CodexMulti.exe'
$desktop = [Environment]::GetFolderPath('DesktopDirectory')
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut((Join-Path $desktop 'Codex 多开管理器.lnk'))
$link.TargetPath = $exe
$link.WorkingDirectory = $appRoot
$icon = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CodexDual/codex.ico'
if (Test-Path -LiteralPath $icon) { $link.IconLocation = $icon }
$link.Save()
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Rollback.ps1') -Destination (Join-Path $installRoot 'Rollback.ps1') -Force
Write-Output "Installed: $exe"
if (-not $NoLaunch) { Start-Process -FilePath $exe -WindowStyle Hidden }
