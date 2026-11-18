#requires -Version 5.1
[CmdletBinding()]
param([switch]$Worker,[switch]$SelfTest,[string]$DestinationRoot='D:\Codex')
$ErrorActionPreference='Stop'
$migrationRoot=Join-Path $DestinationRoot 'Migration'
[void][IO.Directory]::CreateDirectory($migrationRoot)
$statusPath=Join-Path $migrationRoot 'status.json'
$logPath=Join-Path $migrationRoot 'migration.log'
if($SelfTest) {
    $diagnostics=Join-Path $migrationRoot ('tests\diagnostics-'+[Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($diagnostics)
    $statusPath=Join-Path $diagnostics 'status.json';$logPath=Join-Path $diagnostics 'migration.log'
}
function Write-Status([string]$state,[string]$message) {
    $payload=[ordered]@{ State=$state; Message=$message; Updated=(Get-Date).ToString('o') }
    $temp=$statusPath+'.tmp'
    [IO.File]::WriteAllText($temp,($payload|ConvertTo-Json),[Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $temp -Destination $statusPath -Force
    [IO.File]::AppendAllText($logPath,((Get-Date).ToString('o')+' '+$message+[Environment]::NewLine),[Text.UTF8Encoding]::new($false))
}
function Get-CodexConsumers {
    @(Get-CimInstance Win32_Process | Where-Object {
        ($_.Name -in @('ChatGPT.exe','Codex.exe','codex.exe','CodexMulti.exe','codex-code-mode-host.exe','codex-computer-use-swift.exe')) -and
        ($_.ExecutablePath -match 'OpenAI.Codex_|OpenAI\\Codex|CodexDual|CodexMulti|D:\\Codex\\Multi')
    })
}
function Get-TreeInventory([string]$root) {
    $records=New-Object 'Collections.Generic.Dictionary[string,long]' ([StringComparer]::OrdinalIgnoreCase)
    $folders=New-Object 'Collections.Generic.Stack[string]'
    $folders.Push($root)
    while($folders.Count -gt 0) {
        $folder=$folders.Pop()
        foreach($item in Get-ChildItem -LiteralPath $folder -Force) {
            if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
            if($item.PSIsContainer) {$folders.Push($item.FullName)}
            else {$records.Add($item.FullName.Substring($root.TrimEnd('\').Length+1),[long]$item.Length)}
        }
    }
    return ,$records
}
function Assert-Target([string]$source,[string]$target,[string]$allowedRoot) {
    $source=[IO.Path]::GetFullPath($source);$target=[IO.Path]::GetFullPath($target);$allowedRoot=[IO.Path]::GetFullPath($allowedRoot)
    if(-not $target.StartsWith($allowedRoot.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase) -or $source -eq $target) {throw '迁移目标不在指定的 D 盘目录内。'}
}
function Test-TreeCanBeRenamed([string]$source) {
    $source=[IO.Path]::GetFullPath($source)
    $probe=$source+'.rename-probe'
    if(Test-Path -LiteralPath $probe) {throw ('重命名探测路径已存在：'+$probe)}
    $renamed=$false
    try {
        Rename-Item -LiteralPath $source -NewName (Split-Path -Leaf $probe) -ErrorAction Stop
        $renamed=$true
        return $true
    }
    catch {return $false}
    finally {
        if($renamed -and (Test-Path -LiteralPath $probe)) {
            Rename-Item -LiteralPath $probe -NewName (Split-Path -Leaf $source) -ErrorAction Stop
        }
    }
}
function Move-UserTree([string]$source,[string]$target,[string]$allowedRoot=$DestinationRoot) {
    Assert-Target $source $target $allowedRoot
    if(-not (Test-Path -LiteralPath $source)) {return}
    $source=[IO.Path]::GetFullPath($source);$target=[IO.Path]::GetFullPath($target)
    $item=Get-Item -LiteralPath $source -Force
    if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        $actual=[IO.Path]::GetFullPath([string]@($item.Target)[0])
        if($actual -eq $target) {Write-Status 'Moving' ('已在 D 盘：'+$target);return}
        throw ('源目录已有其他链接，未覆盖：'+$source)
    }
    if(Test-Path -LiteralPath $target) {throw ('目标目录已存在，未覆盖：'+$target)}
    if(-not (Test-TreeCanBeRenamed $source)) {throw ('目录正被其他程序占用，未开始复制：'+$source)}
    $stage=$target+'.staging-'+[Guid]::NewGuid().ToString('N')
    $hold=$source+'.before-D-'+(Get-Date -Format 'yyyyMMdd-HHmmss')
    $archiveRoot=Join-Path $allowedRoot 'Migration\Originals'
    $archive=Join-Path $archiveRoot ((Split-Path -Leaf $target)+'-'+(Get-Date -Format 'yyyyMMdd-HHmmss'))
    Assert-Target $source $archive $allowedRoot
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    Write-Status 'Moving' ('正在复制并校验：'+$source)
    try {
        & robocopy.exe $source $stage /E /COPY:DAT /DCOPY:DAT /R:1 /W:1 /SJ /SL /NFL /NDL /NJH /NJS /NP | Out-Null
        if($LASTEXITCODE -ge 8) {throw ('复制失败，原目录未改动：'+$source)}
        $before=Get-TreeInventory $source;$after=Get-TreeInventory $stage
        if($before.Count -ne $after.Count) {throw ('文件数量校验失败：'+$source)}
        foreach($entry in $before.GetEnumerator()) {
            if(-not $after.ContainsKey($entry.Key) -or $entry.Value -ne $after[$entry.Key]) {throw ('文件大小校验失败：'+$entry.Key)}
        }
        foreach($name in @('auth.json','config.toml','instances.json','.codex-global-state.json','state_5.sqlite')) {
            $a=Join-Path $source $name;$b=Join-Path $stage $name
            if(Test-Path -LiteralPath $a -PathType Leaf) {
                if((Get-FileHash -LiteralPath $a -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $b -Algorithm SHA256).Hash) {throw ('关键文件哈希校验失败：'+$name)}
            }
        }
        # Same-volume rename is the commit gate. If any application still locks the source, stop here.
        Rename-Item -LiteralPath $source -NewName (Split-Path -Leaf $hold)
        try {
            Move-Item -LiteralPath $stage -Destination $target
            New-Item -ItemType Junction -Path $source -Target $target | Out-Null
        }
        catch {
            if(-not (Test-Path -LiteralPath $source)) {Rename-Item -LiteralPath $hold -NewName (Split-Path -Leaf $source)}
            throw
        }
    }
    catch {
        if(Test-Path -LiteralPath $stage) {Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue}
        throw
    }
    [void][IO.Directory]::CreateDirectory($archiveRoot)
    Write-Status 'Moving' ('已切换到 D 盘，正在保留原始备份：'+$target)
    Move-Item -LiteralPath $hold -Destination $archive
    Write-Status 'Moving' ('完成：'+$target)
}
if($SelfTest) {
    $testRoot=Join-Path $DestinationRoot ('Migration\tests\'+[Guid]::NewGuid().ToString('N'))
    $source=Join-Path $testRoot 'source';$target=Join-Path $testRoot 'target'
    [void][IO.Directory]::CreateDirectory((Join-Path $source 'nested'))
    [IO.File]::WriteAllText((Join-Path $source 'config.toml'),'model="fixture-model"')
    [IO.File]::WriteAllText((Join-Path $source 'nested\history.jsonl'),'fixture history')
    Move-UserTree $source $target $testRoot
    if((Get-Item -LiteralPath $source).LinkType -ne 'Junction') {throw 'Missing compatibility junction'}
    if([IO.File]::ReadAllText((Join-Path $source 'nested\history.jsonl')) -ne 'fixture history') {throw 'History not preserved'}
    Move-UserTree $source $target $testRoot
    [IO.File]::WriteAllText((Join-Path $source 'after.txt'),'new data')
    if(-not (Test-Path -LiteralPath (Join-Path $target 'after.txt'))) {throw 'Junction does not redirect writes'}
    Write-Output 'PASS: copied files, critical hashes, compatibility junction, original backup, repeated migration, redirected new writes.'
    exit 0
}
function Get-AppxActivityStamp {
    $eventTime=''
    try {
        $event=@(Get-WinEvent -FilterHashtable @{LogName='Microsoft-Windows-AppXDeploymentServer/Operational';StartTime=(Get-Date).AddHours(-6)} -MaxEvents 1 -ErrorAction Stop)[0]
        if($event) {$eventTime=$event.TimeCreated.ToString('o')}
    } catch {}
    $dirTime=''
    foreach($dir in @('D:\WindowsApps','C:\Program Files\WindowsApps')) {
        if(Test-Path -LiteralPath $dir) {$dirTime+=((Get-Item -LiteralPath $dir -Force).LastWriteTime.ToString('o'))}
    }
    return ($eventTime+'|'+$dirTime)
}
function Get-AppxCpu {
    try {
        $svc=Get-CimInstance Win32_Service -Filter "Name='AppXSVC'"
        if($svc -and $svc.ProcessId) {return [double](Get-Process -Id $svc.ProcessId -ErrorAction Stop).CPU}
    } catch {}
    return $null
}
function Test-CodexPackageOnD {
    $root='HKCU:\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages'
    foreach($item in @(Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue | Where-Object {$_.PSChildName -like 'OpenAI.Codex*'})) {
        $folder=[string](Get-ItemProperty -LiteralPath $item.PSPath).PackageRootFolder
        if($folder.StartsWith('D:\',[StringComparison]::OrdinalIgnoreCase)) {return $true}
    }
    return $false
}
function Stop-StuckAppxDeployment {
    try {Restart-Service -Name AppXSVC -Force -ErrorAction Stop}
    catch {
        & sc.exe stop AppXSVC | Out-Null
        Start-Sleep -Seconds 2
        & sc.exe start AppXSVC | Out-Null
    }
}
function Invoke-OfficialPackageMove {
    $resultPath=Join-Path $migrationRoot 'package-move-result.json'
    $runnerPath=Join-Path $migrationRoot 'package-move-runner.ps1'
    if(Test-Path -LiteralPath $resultPath) {Remove-Item -LiteralPath $resultPath -Force}
    $runner=@'
$ErrorActionPreference="Stop"
$resultPath=$args[0]
try {
    $package=Get-AppxPackage -Name OpenAI.Codex | Sort-Object Version -Descending | Select-Object -First 1
    if($null -eq $package) {throw "package-missing"}
    if(-not $package.InstallLocation.StartsWith("D:\",[StringComparison]::OrdinalIgnoreCase)) {
        $volume=@(Get-AppxVolume | Where-Object {$_.PackageStorePath -like "D:\*"}) | Select-Object -First 1
        if($null -eq $volume) {$volume=Add-AppxVolume -Path "D:\WindowsApps"}
        Move-AppxPackage -Package $package.PackageFullName -Volume $volume -Confirm:$false
    }
    $package=Get-AppxPackage -Name OpenAI.Codex
    if(-not $package.InstallLocation.StartsWith("D:\",[StringComparison]::OrdinalIgnoreCase)) {throw "package-not-on-d"}
    @{Ok=$true;Message=$package.InstallLocation}|ConvertTo-Json|Set-Content -LiteralPath $resultPath -Encoding UTF8
    exit 0
}
catch {
    @{Ok=$false;Message=$_.Exception.Message}|ConvertTo-Json|Set-Content -LiteralPath $resultPath -Encoding UTF8
    exit 1
}
'@
    [IO.File]::WriteAllText($runnerPath,$runner,[Text.UTF8Encoding]::new($true))
    $shell=Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $arguments='-NoProfile -STA -ExecutionPolicy Bypass -WindowStyle Hidden -File "'+$runnerPath+'" "'+$resultPath+'"'
    $proc=Start-Process -FilePath $shell -ArgumentList $arguments -WindowStyle Hidden -PassThru
    $quietLimit=[TimeSpan]::FromSeconds(90)
    $deadline=(Get-Date).AddMinutes(20)
    $stamp=Get-AppxActivityStamp
    $cpuStart=Get-AppxCpu
    $lastChange=Get-Date
    while(-not $proc.HasExited) {
        Start-Sleep -Seconds 5
        $next=Get-AppxActivityStamp
        if($next -ne $stamp) {$stamp=$next;$cpuStart=Get-AppxCpu;$lastChange=Get-Date}
        $silent=((Get-Date)-$lastChange) -ge $quietLimit
        $expired=(Get-Date) -gt $deadline
        if($silent) {
            $cpuNow=Get-AppxCpu
            if($null -ne $cpuStart -and $null -ne $cpuNow -and ($cpuNow-$cpuStart) -ge 1) {$cpuStart=$cpuNow;$lastChange=Get-Date;$silent=$false}
        }
        if(-not $silent -and -not $expired) {continue}
        if($silent -and (Test-CodexPackageOnD)) {
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
            $located=@(Get-ChildItem -LiteralPath 'HKCU:\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages' -ErrorAction SilentlyContinue | Where-Object {$_.PSChildName -like 'OpenAI.Codex*'}) | Select-Object -First 1
            return [string](Get-ItemProperty -LiteralPath $located.PSPath).PackageRootFolder
        }
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        $proc.WaitForExit(5000) | Out-Null
        if(-not (Test-CodexPackageOnD)) {Stop-StuckAppxDeployment}
        if($silent) {throw '官方安装包迁移在签名校验处停止响应，已中止。安装包仍留在原位置。'}
        throw '官方安装包迁移超过 20 分钟，已中止。安装包仍留在原位置。'
    }
    if(-not (Test-Path -LiteralPath $resultPath)) {throw '官方安装包迁移没有返回结果。'}
    $result=Get-Content -LiteralPath $resultPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if(-not $result.Ok) {
        if([string]$result.Message -eq 'package-missing') {throw '未找到 Codex 应用包。'}
        if([string]$result.Message -eq 'package-not-on-d') {throw 'Windows 未确认应用包位于 D 盘。'}
        throw [string]$result.Message
    }
    return [string]$result.Message
}
if($Worker) {
    try {
        $principal=[Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
        if(-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {throw '迁移商店应用需要 Windows 管理员确认。'}
        if((Get-CodexConsumers).Count -gt 0) {throw '仍有 Codex 或多开管理器进程，未迁移。请完全退出后重试。'}
        $acl=New-Object Security.AccessControl.DirectorySecurity
        $acl.SetAccessRuleProtection($true,$false)
        foreach($sid in @([Security.Principal.WindowsIdentity]::GetCurrent().User,[Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::LocalSystemSid,$null))) {
            $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
        }
        Set-Acl -LiteralPath $DestinationRoot -AclObject $acl
        Write-Status 'Moving' '正在通过 Windows 正式迁移 Codex 安装包…'
        $packageError=$null
        try {
            $packageLocation=Invoke-OfficialPackageMove
            Write-Status 'Moving' ('官方 Codex 程序位置：'+$packageLocation)
        }
        catch {$packageError=$_.Exception.Message;Write-Status 'Moving' ('Windows 应用包迁移未完成，继续迁移账号与运行时数据：'+$packageError)}
        # The Codex sandbox service can keep a runtime binary open after the desktop app exits.
        foreach($service in @(Get-CimInstance Win32_Service | Where-Object {$_.PathName -match 'codex-windows-sandbox-service\.exe' -and $_.PathName -match 'OpenAI\\Codex|CodexDual|CodexMulti'})) {
            Stop-Service -Name $service.Name -ErrorAction Stop
        }
        $user=[Environment]::GetFolderPath('UserProfile');$local=[Environment]::GetFolderPath('LocalApplicationData');$roaming=[Environment]::GetFolderPath('ApplicationData');$documents=[Environment]::GetFolderPath('MyDocuments')
        # After all frontends are closed, stop orphaned helpers whose binaries live exclusively in this user's Codex runtimes.
        $runtimeRoots=@((Join-Path $local 'OpenAI\Codex'),(Join-Path $local 'CodexDual'),(Join-Path $local 'CodexMulti'),(Join-Path $user '.codex'),(Join-Path $user '.cache\codex-runtimes'),(Join-Path $DestinationRoot 'Multi'))
        foreach($orphan in @(Get-CimInstance Win32_Process)) {
            if(-not $orphan.ExecutablePath -or $orphan.ProcessId -eq $PID) {continue}
            foreach($runtimeRoot in $runtimeRoots) {
                if($orphan.ExecutablePath.StartsWith($runtimeRoot.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)) {
                    Stop-Process -Id $orphan.ProcessId -Force -ErrorAction SilentlyContinue
                    break
                }
            }
        }
        $maps=@(
            @((Join-Path $local 'CodexMulti'),(Join-Path $DestinationRoot 'Multi')),
            @((Join-Path $local 'CodexDual'),(Join-Path $DestinationRoot 'Dual')),
            @((Join-Path $user '.codex'),(Join-Path $DestinationRoot 'Data\company-legacy')),
            @((Join-Path $user '.codex-personal'),(Join-Path $DestinationRoot 'Data\personal')),
            @((Join-Path $local 'OpenAI\Codex'),(Join-Path $DestinationRoot 'Runtime\default')),
            @((Join-Path $roaming 'Codex-Personal'),(Join-Path $DestinationRoot 'UI\personal')),
            @((Join-Path $roaming 'Codex'),(Join-Path $DestinationRoot 'UI\default')),
            @((Join-Path $user '.cache\codex-runtimes'),(Join-Path $DestinationRoot 'Runtime\shared')),
            @((Join-Path $documents 'Codex'),(Join-Path $DestinationRoot 'Documents'))
        )
        $treeErrors=New-Object 'System.Collections.Generic.List[string]'
        foreach($map in $maps) {
            try {Move-UserTree $map[0] $map[1]}
            catch {$treeErrors.Add($_.Exception.Message);Write-Status 'Moving' ('此项暂停，继续其余目录：'+$_.Exception.Message)}
        }
        $manager=Join-Path $DestinationRoot 'Multi\app\CodexMulti.exe'
        if(Test-Path -LiteralPath $manager) {
            # The manager performs company-history takeover only after all legacy apps are closed.
            Write-Status 'DataReady' 'D 盘数据迁移完成，正在由普通权限的管理器接管公司历史…'
            $registryPath=Join-Path $DestinationRoot 'Multi\instances.json'
            $initialCompanyError=''
            if(Test-Path -LiteralPath $registryPath) {
                $initialRegistry=Get-Content -LiteralPath $registryPath -Raw -Encoding UTF8 | ConvertFrom-Json
                $initialCompany=@($initialRegistry.Profiles|Where-Object Id -eq 'company')[0]
                $initialCompanyError=[string]$initialCompany.LastError
            }
            $deadline=(Get-Date).AddMinutes(10)
            do {
                Start-Sleep -Seconds 2
                $registry=Get-Content -LiteralPath $registryPath -Raw -Encoding UTF8 | ConvertFrom-Json
                $company=@($registry.Profiles|Where-Object Id -eq 'company')[0]
                if($company.LastError -and [string]$company.LastError -ne $initialCompanyError) {throw ('公司接管未完成：'+$company.LastError)}
            } while(($company.PendingMigration -or -not $registry.LegacyShortcutsSwitched) -and (Get-Date) -lt $deadline)
            if($company.PendingMigration -or -not $registry.LegacyShortcutsSwitched) {throw '公司历史接管超时，数据与备份均已保留。'}
        }
        if($packageError -or $treeErrors.Count -gt 0) {
            $detail=New-Object 'System.Collections.Generic.List[string]'
            if($packageError) {$detail.Add('官方应用包仍需处理：'+$packageError)}
            foreach($treeError in $treeErrors) {$detail.Add($treeError)}
            Write-Status 'Partial' ('部分内容已迁入 D 盘。'+($detail -join ' '))
        }
        else {Write-Status 'Complete' 'Codex 程序、账号、聊天、运行时及多开工具已迁入 D 盘。旧路径兼容入口与 D 盘原始备份已保留。'}
        exit 0
    }
    catch {Write-Status 'Failed' ('迁移暂停，数据未被删除：'+$_.Exception.Message);exit 1}
}

# Standalone UI: launched by Explorer so exiting Codex does not stop this helper.
Write-Status 'Waiting' '迁移助手已就绪，正在等待 Codex 退出。'
Add-Type -AssemblyName PresentationFramework
$window=New-Object Windows.Window
$window.Title='Codex 迁移到 D 盘';$window.Width=660;$window.Height=520;$window.WindowStartupLocation='CenterScreen';$window.Background='#101621';$window.Foreground='#EDF3FD';$window.FontFamily='Microsoft YaHei UI'
$stack=New-Object Windows.Controls.StackPanel;$stack.Margin='28';$window.Content=$stack
$heading=New-Object Windows.Controls.TextBlock;$heading.Text='最后一步：退出 Codex 后自动迁移';$heading.FontSize=22;$heading.Margin='0,0,0,20';[void]$stack.Children.Add($heading)
$info=New-Object Windows.Controls.TextBlock;$info.Text="请保存任务，并完全退出所有 Codex 窗口和多开管理器（包括当前聊天）。`n`n退出后会弹出 Windows 管理员确认。确认后自动迁移到 D:\Codex，并重新打开多开管理器。`n`n此助手独立运行，请保留这个窗口。";$info.TextWrapping='Wrap';$info.LineHeight=25;[void]$stack.Children.Add($info)
$label=New-Object Windows.Controls.TextBlock;$label.Text='正在等待 Codex 完全退出…';$label.TextWrapping='Wrap';$label.Margin='0,22,0,18';$label.Foreground='#9DC1FF';[void]$stack.Children.Add($label)
$retry=New-Object Windows.Controls.Button;$retry.Content='重新检查 / 重试';$retry.Padding='15,8';$retry.HorizontalAlignment='Left';[void]$stack.Children.Add($retry)
$closeCodex=New-Object Windows.Controls.Button;$closeCodex.Content='已保存任务，关闭 Codex 并开始迁移';$closeCodex.Padding='15,10';$closeCodex.Margin='0,12,0,0';$closeCodex.HorizontalAlignment='Left';[void]$stack.Children.Add($closeCodex)
$script:workerStarted=$false;$script:workerProcess=$null;$script:paused=$false;$script:managerStarted=$false;$script:terminal=$false
$startWorker={
    if($script:workerStarted -or $script:paused) {return}
    $count=(Get-CodexConsumers).Count
    if($count -gt 0) {$label.Text='Codex 仍在运行。完成任务后，可点击下方按钮关闭 Codex 并迁移。';return}
    try {
        $script:workerStarted=$true
        $script:terminal=$false;$script:managerStarted=$false
        $shell=Join-Path ([Environment]::GetFolderPath('System')) 'WindowsPowerShell\v1.0\powershell.exe'
        $arguments='-NoProfile -STA -ExecutionPolicy Bypass -WindowStyle Hidden -File "'+$PSCommandPath+'" -Worker -DestinationRoot "'+$DestinationRoot+'"'
        $script:workerProcess=Start-Process -FilePath $shell -Verb RunAs -ArgumentList $arguments -WindowStyle Hidden -PassThru
        $label.Text='Windows 已接收迁移请求，正在处理…'
    }
    catch {$script:workerStarted=$false;$script:paused=$true;$label.Text='管理员确认未完成。点击“重新检查 / 重试”继续。'}
}
$retry.Add_Click({$script:paused=$false;if($script:workerProcess -and $script:workerProcess.HasExited){$script:workerStarted=$false};& $startWorker})
$closeCodex.Add_Click({
    if($script:workerStarted){return}
    $closeCodex.IsEnabled=$false;$label.Text='正在结束已保存的 Codex 会话…'
    try {
        foreach($consumer in @(Get-CodexConsumers)) {
            $process=Get-Process -Id $consumer.ProcessId -ErrorAction SilentlyContinue
            if($process -and $process.Path -eq $consumer.ExecutablePath) {Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue}
        }
        $script:paused=$false;& $startWorker
    } catch {$label.Text=$_.Exception.Message}
})
$timer=New-Object Windows.Threading.DispatcherTimer;$timer.Interval=[TimeSpan]::FromSeconds(3)
$timer.Add_Tick({
    if(-not $script:workerStarted){& $startWorker;return}
    if(Test-Path -LiteralPath $statusPath) {
        try {
            $status=Get-Content -LiteralPath $statusPath -Raw -Encoding UTF8 | ConvertFrom-Json;$label.Text=$status.Message
            if($status.State -eq 'DataReady' -and -not $script:managerStarted) {
                Start-Process -FilePath (Join-Path $DestinationRoot 'Multi\app\CodexMulti.exe') -ArgumentList '--migrate-company company' -WindowStyle Hidden
                $script:managerStarted=$true
            }
            if($status.State -in @('Complete','Partial','Failed')){$script:paused=$true;$script:terminal=$true}
        } catch {}
    }
})
$window.Add_Closing({param($sender,$eventArgs) if($script:workerStarted -and -not $script:terminal){$eventArgs.Cancel=$true;$label.Text='迁移正在进行，请等待此窗口显示结果。'}})
$window.Add_Closed({$timer.Stop()});$timer.Start();[void]$window.ShowDialog()
