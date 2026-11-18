#requires -Version 5.1

[CmdletBinding()]
param(
    [string]$ProfileName,
    [string]$ThreadId,
    [string]$OutputDirectory,
    [switch]$AllowCompanyData
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'CodexDual.Common.ps1')

function Get-ManagedProfiles {
    $registryPath = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'CodexMulti/instances.json'
    if (-not (Test-Path -LiteralPath $registryPath)) { throw 'Codex Multi registry not found.' }
    $registry = Get-Content -LiteralPath $registryPath -Raw -Encoding UTF8 | ConvertFrom-Json
    @($registry.Profiles | Where-Object { -not $_.Archived } | ForEach-Object {
        $home = if ($_.PendingMigration) { Join-Path ([Environment]::GetFolderPath('UserProfile')) '.codex' } else { $_.Home }
        [pscustomobject]@{ Name=$_.Id; Label=$_.Name; Home=$home; IsCompany=($_.AuthKind -eq 'ApiKey') }
    })
}
function Get-ProfileDefinition {
    param([Parameter(Mandatory=$true)][string]$Name)
    if ($Name -eq 'Company') { $Name = 'company' }
    if ($Name -eq 'Personal') { $Name = 'personal' }
    $profile = @(Get-ManagedProfiles | Where-Object Name -eq $Name)
    if ($profile.Count -ne 1) { throw "Unknown profile: $Name" }
    $profile[0]
}

function Convert-ToDateTimeOffset {
    param([object]$Value)

    if ($null -eq $Value -or [string]::IsNullOrWhiteSpace([string]$Value)) {
        return [DateTimeOffset]::MinValue
    }

    try {
        return [DateTimeOffset]::Parse([string]$Value)
    }
    catch {
        return [DateTimeOffset]::MinValue
    }
}

function Get-CodexThreads {
    param([Parameter(Mandatory = $true)][string]$CodexHome)

    $indexPath = Join-Path $CodexHome 'session_index.jsonl'
    if (-not (Test-Path -LiteralPath $indexPath -PathType Leaf)) {
        return @()
    }

    $latestById = @{}
    $stream = [System.IO.File]::Open($indexPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    $reader = [System.IO.StreamReader]::new($stream, [System.Text.Encoding]::UTF8, $true, 65536, $false)
    try {
        while (($line = $reader.ReadLine()) -ne $null) {
            if ([string]::IsNullOrWhiteSpace($line)) {
                continue
            }

            try {
                $item = $line | ConvertFrom-Json
                if ([string]::IsNullOrWhiteSpace([string]$item.id)) {
                    continue
                }

                $updatedAt = Convert-ToDateTimeOffset $item.updated_at
                $record = [pscustomobject]@{
                    Id = [string]$item.id
                    Title = if ([string]::IsNullOrWhiteSpace([string]$item.thread_name)) { '未命名对话' } else { [string]$item.thread_name }
                    UpdatedAt = $updatedAt
                    UpdatedDisplay = if ($updatedAt -eq [DateTimeOffset]::MinValue) { '-' } else { $updatedAt.LocalDateTime.ToString('yyyy-MM-dd HH:mm:ss') }
                }

                if (-not $latestById.ContainsKey($record.Id) -or $record.UpdatedAt -gt $latestById[$record.Id].UpdatedAt) {
                    $latestById[$record.Id] = $record
                }
            }
            catch {
                # Ignore incomplete trailing records while Codex is writing the index.
            }
        }
    }
    finally {
        $reader.Dispose()
        $stream.Dispose()
    }

    @($latestById.Values | Sort-Object UpdatedAt -Descending | Select-Object -First 500)
}

function Find-CodexSessionFile {
    param(
        [Parameter(Mandatory = $true)][string]$CodexHome,
        [Parameter(Mandatory = $true)][string]$Id
    )

    $sessionsPath = Join-Path $CodexHome 'sessions'
    if (-not (Test-Path -LiteralPath $sessionsPath -PathType Container)) {
        throw "No sessions directory exists under $CodexHome. Start a new conversation in this profile first."
    }

    $matches = @(Get-ChildItem -LiteralPath $sessionsPath -Recurse -File -Filter "*$Id*.jsonl" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending)
    if ($matches.Count -eq 0) {
        throw "Cannot find the session JSONL for thread $Id. The desktop app may have changed its internal storage format."
    }

    $matches[0].FullName
}

function Protect-ExportText {
    param([Parameter(Mandatory = $true)][AllowEmptyString()][string]$Text)

    $safe = $Text
    $safe = [regex]::Replace($safe, '(?i)\bOPENAI_API_KEY\b', '[REDACTED_API_KEY_VARIABLE]')
    $safe = [regex]::Replace($safe, '(?i)\bCODEX_API_KEY\b', '[REDACTED_CODEX_KEY_VARIABLE]')
    $safe = [regex]::Replace($safe, '(?i)\bCODEX_ACCESS_TOKEN\b', '[REDACTED_ACCESS_TOKEN_VARIABLE]')
    $safe = [regex]::Replace($safe, '(?i)\bauth\.json\b', '[REDACTED_AUTH_FILE]')
    $safe = [regex]::Replace($safe, '(?i)\bsk-[A-Za-z0-9_-]{16,}\b', '[REDACTED_OPENAI_KEY]')
    $safe = [regex]::Replace($safe, '(?i)(Bearer\s+)[A-Za-z0-9._~+/-]{16,}', '${1}[REDACTED]')
    $safe = [regex]::Replace(
        $safe,
        '(?im)\b(api[_-]?key|access[_-]?token|authorization)\b(\s*[:=]\s*)([^\s`"'']{12,})',
        '${1}${2}[REDACTED]'
    )
    $safe
}

function Get-VisibleConversation {
    param([Parameter(Mandatory = $true)][string]$SessionPath)

    $messages = New-Object System.Collections.Generic.List[object]
    $workspace = $null

    $stream = [System.IO.File]::Open($SessionPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    $reader = [System.IO.StreamReader]::new($stream, [System.Text.Encoding]::UTF8, $true, 65536, $false)
    try {
        while (($line = $reader.ReadLine()) -ne $null) {
            if ([string]::IsNullOrWhiteSpace($line)) {
                continue
            }

            try {
                $entry = $line | ConvertFrom-Json
            }
            catch {
                continue
            }

            $payload = $entry.payload
            if ($entry.type -eq 'session_meta' -and $null -ne $payload -and $payload.PSObject.Properties.Name -contains 'cwd') {
                $workspace = [string]$payload.cwd
                continue
            }

            if ($entry.type -ne 'response_item' -or $null -eq $payload -or $payload.type -ne 'message') {
                continue
            }

            $role = [string]$payload.role
            if ($role -notin @('user', 'assistant')) {
                continue
            }

            $textParts = New-Object System.Collections.Generic.List[string]
            foreach ($part in @($payload.content)) {
                if ($part.type -in @('input_text', 'output_text') -and $part.PSObject.Properties.Name -contains 'text') {
                    [void]$textParts.Add([string]$part.text)
                }
            }

            $text = ($textParts -join [Environment]::NewLine).Trim()
            if ([string]::IsNullOrWhiteSpace($text)) {
                continue
            }

            if ($role -eq 'user' -and $text -match '(?s)^\s*<environment_context>.*</environment_context>\s*$') {
                continue
            }

            [void]$messages.Add([pscustomobject]@{
                Role = $role
                Phase = if ($payload.PSObject.Properties.Name -contains 'phase') { [string]$payload.phase } else { '' }
                Timestamp = Convert-ToDateTimeOffset $entry.timestamp
                Text = Protect-ExportText $text
            })
        }
    }
    finally {
        $reader.Dispose()
        $stream.Dispose()
    }

    if ($messages.Count -eq 0) {
        throw 'No visible user or assistant messages were found. The desktop app may have changed its internal session format.'
    }

    [pscustomobject]@{
        Workspace = $workspace
        Messages = $messages.ToArray()
    }
}

function Convert-ToSafeFileName {
    param([Parameter(Mandatory = $true)][string]$Value)

    $safe = Protect-ExportText $Value
    foreach ($invalidCharacter in [System.IO.Path]::GetInvalidFileNameChars()) {
        $safe = $safe.Replace([string]$invalidCharacter, '_')
    }
    $safe = $safe.Trim().TrimEnd('.')
    if ([string]::IsNullOrWhiteSpace($safe)) {
        $safe = 'untitled'
    }
    if ($safe.Length -gt 60) {
        $safe = $safe.Substring(0, 60).Trim()
    }
    $safe
}

function Export-CodexThread {
    param(
        [Parameter(Mandatory = $true)][psobject]$Profile,
        [Parameter(Mandatory = $true)][psobject]$Thread,
        [Parameter(Mandatory = $true)][string]$DestinationDirectory
    )

    [void][System.IO.Directory]::CreateDirectory($DestinationDirectory)
    $sessionPath = Find-CodexSessionFile -CodexHome $Profile.Home -Id $Thread.Id
    $conversation = Get-VisibleConversation -SessionPath $sessionPath

    $builder = New-Object System.Text.StringBuilder
    [void]$builder.AppendLine('# Codex 对话导出')
    [void]$builder.AppendLine()
    [void]$builder.AppendLine("- 标题：$(Protect-ExportText $Thread.Title)")
    [void]$builder.AppendLine("- 来源：$($Profile.Label)")
    [void]$builder.AppendLine("- 会话 ID：$($Thread.Id)")
    [void]$builder.AppendLine("- 会话更新时间：$($Thread.UpdatedDisplay)")
    [void]$builder.AppendLine("- 导出时间：$([DateTimeOffset]::Now.ToString('yyyy-MM-dd HH:mm:ss zzz'))")
    if (-not [string]::IsNullOrWhiteSpace([string]$conversation.Workspace)) {
        [void]$builder.AppendLine("- 工作目录：$($conversation.Workspace)")
    }
    [void]$builder.AppendLine()
    [void]$builder.AppendLine('> 此文件只包含界面可见的用户与 Codex 消息。开发者指令、内部推理、工具调用和常见凭据标识已排除或脱敏。')
    [void]$builder.AppendLine()
    [void]$builder.AppendLine('## 对话')

    $number = 0
    foreach ($message in $conversation.Messages) {
        $number++
        $roleLabel = if ($message.Role -eq 'user') { '用户' } elseif ($message.Phase -eq 'commentary') { 'Codex（进度）' } else { 'Codex' }
        [void]$builder.AppendLine()
        [void]$builder.AppendLine("### $number. $roleLabel")
        if ($message.Timestamp -ne [DateTimeOffset]::MinValue) {
            [void]$builder.AppendLine()
            [void]$builder.AppendLine("时间：$($message.Timestamp.LocalDateTime.ToString('yyyy-MM-dd HH:mm:ss'))")
        }
        [void]$builder.AppendLine()
        [void]$builder.AppendLine($message.Text)
    }

    $shortId = if ($Thread.Id.Length -gt 8) { $Thread.Id.Substring(0, 8) } else { $Thread.Id }
    $fileName = '{0}-{1}-{2}-{3}.md' -f [DateTime]::Now.ToString('yyyyMMdd-HHmmss'), $Profile.Name, (Convert-ToSafeFileName $Thread.Title), $shortId
    $outputPath = Join-Path $DestinationDirectory $fileName
    $utf8 = New-Object System.Text.UTF8Encoding($true)
    [System.IO.File]::WriteAllText($outputPath, $builder.ToString(), $utf8)
    $outputPath
}

function Get-ContinuationPrompt {
    param([Parameter(Mandatory = $true)][string]$Path)

    "请读取并接续这个 Codex 对话导出文件：$Path。先简要复述当前目标、已经完成的事项和下一步，再继续处理；不要假设文件中提到的任何凭据仍然可用。"
}

function Show-ExporterWindow {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    [System.Windows.Forms.Application]::EnableVisualStyles()

    $defaultOutput = if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
        Join-Path (Get-CodexDualKnownFolder -Name Documents) 'Codex-Handoffs'
    }
    else {
        $OutputDirectory
    }

    $form = New-Object System.Windows.Forms.Form
    $form.Text = '导出 Codex 对话'
    $form.StartPosition = 'CenterScreen'
    $form.Size = New-Object System.Drawing.Size(940, 620)
    $form.MinimumSize = New-Object System.Drawing.Size(760, 500)
    $form.Font = New-Object System.Drawing.Font('Microsoft YaHei UI', 9)

    $titleLabel = New-Object System.Windows.Forms.Label
    $titleLabel.Text = '选择要手动同步的 Codex 对话'
    $titleLabel.Font = New-Object System.Drawing.Font('Microsoft YaHei UI', 15, [System.Drawing.FontStyle]::Bold)
    $titleLabel.Location = New-Object System.Drawing.Point(18, 16)
    $titleLabel.AutoSize = $true
    $form.Controls.Add($titleLabel)

    $profileLabel = New-Object System.Windows.Forms.Label
    $profileLabel.Text = '来源'
    $profileLabel.Location = New-Object System.Drawing.Point(20, 61)
    $profileLabel.AutoSize = $true
    $form.Controls.Add($profileLabel)

    $profileCombo = New-Object System.Windows.Forms.ComboBox
    $profileCombo.DropDownStyle = [System.Windows.Forms.ComboBoxStyle]::DropDownList
    $profileCombo.Location = New-Object System.Drawing.Point(70, 57)
    $profileCombo.Size = New-Object System.Drawing.Size(150, 28)
    $script:managedProfiles = @(Get-ManagedProfiles)
    $selectedIndex = 0
    for ($i=0; $i -lt $script:managedProfiles.Count; $i++) {
        [void]$profileCombo.Items.Add($script:managedProfiles[$i].Label)
        if ($script:managedProfiles[$i].Name -eq $ProfileName) { $selectedIndex = $i }
    }
    $profileCombo.SelectedIndex = $selectedIndex
    $form.Controls.Add($profileCombo)

    $refreshButton = New-Object System.Windows.Forms.Button
    $refreshButton.Text = '刷新'
    $refreshButton.Location = New-Object System.Drawing.Point(232, 55)
    $refreshButton.Size = New-Object System.Drawing.Size(82, 30)
    $form.Controls.Add($refreshButton)

    $grid = New-Object System.Windows.Forms.DataGridView
    $grid.Location = New-Object System.Drawing.Point(20, 98)
    $grid.Size = New-Object System.Drawing.Size(884, 390)
    $grid.Anchor = [System.Windows.Forms.AnchorStyles]::Top -bor [System.Windows.Forms.AnchorStyles]::Bottom -bor [System.Windows.Forms.AnchorStyles]::Left -bor [System.Windows.Forms.AnchorStyles]::Right
    $grid.ReadOnly = $true
    $grid.MultiSelect = $false
    $grid.SelectionMode = [System.Windows.Forms.DataGridViewSelectionMode]::FullRowSelect
    $grid.AllowUserToAddRows = $false
    $grid.AllowUserToDeleteRows = $false
    $grid.AutoGenerateColumns = $false
    $grid.RowHeadersVisible = $false

    $titleColumn = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
    $titleColumn.HeaderText = '对话标题'
    $titleColumn.DataPropertyName = 'Title'
    $titleColumn.AutoSizeMode = [System.Windows.Forms.DataGridViewAutoSizeColumnMode]::Fill
    [void]$grid.Columns.Add($titleColumn)

    $updatedColumn = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
    $updatedColumn.HeaderText = '更新时间'
    $updatedColumn.DataPropertyName = 'UpdatedDisplay'
    $updatedColumn.Width = 170
    [void]$grid.Columns.Add($updatedColumn)

    $idColumn = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
    $idColumn.HeaderText = '会话 ID'
    $idColumn.DataPropertyName = 'Id'
    $idColumn.Width = 285
    [void]$grid.Columns.Add($idColumn)
    $form.Controls.Add($grid)

    $statusLabel = New-Object System.Windows.Forms.Label
    $statusLabel.Location = New-Object System.Drawing.Point(20, 500)
    $statusLabel.Size = New-Object System.Drawing.Size(884, 24)
    $statusLabel.Anchor = [System.Windows.Forms.AnchorStyles]::Bottom -bor [System.Windows.Forms.AnchorStyles]::Left -bor [System.Windows.Forms.AnchorStyles]::Right
    $statusLabel.Text = '正在读取对话列表...'
    $form.Controls.Add($statusLabel)

    $exportButton = New-Object System.Windows.Forms.Button
    $exportButton.Text = '导出 Markdown'
    $exportButton.Location = New-Object System.Drawing.Point(20, 533)
    $exportButton.Size = New-Object System.Drawing.Size(145, 34)
    $exportButton.Anchor = [System.Windows.Forms.AnchorStyles]::Bottom -bor [System.Windows.Forms.AnchorStyles]::Left
    $form.Controls.Add($exportButton)

    $copyButton = New-Object System.Windows.Forms.Button
    $copyButton.Text = '复制续聊提示'
    $copyButton.Location = New-Object System.Drawing.Point(176, 533)
    $copyButton.Size = New-Object System.Drawing.Size(145, 34)
    $copyButton.Enabled = $false
    $copyButton.Anchor = [System.Windows.Forms.AnchorStyles]::Bottom -bor [System.Windows.Forms.AnchorStyles]::Left
    $form.Controls.Add($copyButton)

    $openButton = New-Object System.Windows.Forms.Button
    $openButton.Text = '打开导出目录'
    $openButton.Location = New-Object System.Drawing.Point(332, 533)
    $openButton.Size = New-Object System.Drawing.Size(145, 34)
    $openButton.Anchor = [System.Windows.Forms.AnchorStyles]::Bottom -bor [System.Windows.Forms.AnchorStyles]::Left
    $form.Controls.Add($openButton)

    $script:lastExportPath = $null

    $getSelectedProfile = { $script:managedProfiles[$profileCombo.SelectedIndex] }

    $refreshGrid = {
        try {
            $profile = & $getSelectedProfile
            $threads = @(Get-CodexThreads -CodexHome $profile.Home)
            $grid.DataSource = $null
            $grid.DataSource = $threads
            if ($threads.Count -eq 0) {
                $statusLabel.Text = "$($profile.Label)配置中还没有可导出的新格式对话。请先在该窗口创建一轮对话。"
                $exportButton.Enabled = $false
            }
            else {
                $statusLabel.Text = "已加载 $($threads.Count) 个$($profile.Label)对话。"
                $exportButton.Enabled = $true
            }
        }
        catch {
            $grid.DataSource = $null
            $statusLabel.Text = $_.Exception.Message
            $exportButton.Enabled = $false
        }
    }

    $refreshButton.Add_Click($refreshGrid)
    $profileCombo.Add_SelectedIndexChanged($refreshGrid)
    $form.Add_Shown($refreshGrid)

    $exportButton.Add_Click({
        if ($grid.SelectedRows.Count -eq 0) {
            [void][System.Windows.Forms.MessageBox]::Show('请先选择一个对话。', '导出 Codex 对话')
            return
        }

        $profile = & $getSelectedProfile
        $thread = $grid.SelectedRows[0].DataBoundItem
        $warning = if ($profile.IsCompany) {
            "你将导出公司侧对话：`n`n$($thread.Title)`n`n导出文件只保存在本机，但随后交给个人账号可能受公司数据政策限制。确认继续吗？"
        }
        else {
            "确认导出个人侧对话：`n`n$($thread.Title)"
        }

        $choice = [System.Windows.Forms.MessageBox]::Show(
            $warning,
            '确认导出',
            [System.Windows.Forms.MessageBoxButtons]::YesNo,
            [System.Windows.Forms.MessageBoxIcon]::Warning
        )
        if ($choice -ne [System.Windows.Forms.DialogResult]::Yes) {
            return
        }

        try {
            $script:lastExportPath = Export-CodexThread -Profile $profile -Thread $thread -DestinationDirectory $defaultOutput
            $copyButton.Enabled = $true
            $statusLabel.Text = "已导出：$script:lastExportPath"
            [void][System.Windows.Forms.MessageBox]::Show(
                "导出完成。`n`n$script:lastExportPath",
                '导出 Codex 对话',
                [System.Windows.Forms.MessageBoxButtons]::OK,
                [System.Windows.Forms.MessageBoxIcon]::Information
            )
        }
        catch {
            [void][System.Windows.Forms.MessageBox]::Show(
                $_.Exception.Message,
                '导出失败',
                [System.Windows.Forms.MessageBoxButtons]::OK,
                [System.Windows.Forms.MessageBoxIcon]::Error
            )
        }
    })

    $copyButton.Add_Click({
        if (-not [string]::IsNullOrWhiteSpace($script:lastExportPath)) {
            [System.Windows.Forms.Clipboard]::SetText((Get-ContinuationPrompt -Path $script:lastExportPath))
            $statusLabel.Text = '续聊提示已复制。请在另一个 Codex 窗口粘贴发送。'
        }
    })

    $openButton.Add_Click({
        [void][System.IO.Directory]::CreateDirectory($defaultOutput)
        Start-Process -FilePath 'explorer.exe' -ArgumentList @($defaultOutput) | Out-Null
    })

    [void]$form.ShowDialog()
}

if (-not [string]::IsNullOrWhiteSpace($ThreadId)) {
    if ([string]::IsNullOrWhiteSpace($ProfileName)) {
        throw 'ProfileName is required when ThreadId is provided.'
    }
    $profile = Get-ProfileDefinition -Name $ProfileName
    if ($profile.IsCompany -and -not $AllowCompanyData) {
        throw 'Use -AllowCompanyData to confirm a non-interactive company conversation export.'
    }

    $profile = Get-ProfileDefinition -Name $ProfileName
    $thread = @(Get-CodexThreads -CodexHome $profile.Home | Where-Object Id -eq $ThreadId | Select-Object -First 1)
    if ($thread.Count -eq 0) {
        throw "Thread $ThreadId is not present in $($profile.Home)\session_index.jsonl."
    }
    if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
        $OutputDirectory = Join-Path (Get-CodexDualKnownFolder -Name Documents) 'Codex-Handoffs'
    }

    Export-CodexThread -Profile $profile -Thread $thread[0] -DestinationDirectory $OutputDirectory
    exit 0
}

Show-ExporterWindow
