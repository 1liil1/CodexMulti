#requires -Version 5.1
$ErrorActionPreference = 'Stop'
$exe = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CodexMulti/app/CodexMulti.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw '找不到多开管理器。' }
Start-Process -FilePath $exe -ArgumentList '--rollback' -WindowStyle Hidden -Wait
