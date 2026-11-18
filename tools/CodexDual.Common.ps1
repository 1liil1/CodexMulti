Set-StrictMode -Version Latest

function Get-CodexDualPaths {
    # Resolve physical Windows known folders, even when called from the other instance.
    $profileRoot = [Environment]::GetFolderPath('UserProfile')
    $localRoot = [Environment]::GetFolderPath('LocalApplicationData')
    $roamingRoot = [Environment]::GetFolderPath('ApplicationData')
    if ([string]::IsNullOrWhiteSpace($profileRoot) -or
        [string]::IsNullOrWhiteSpace($localRoot) -or
        [string]::IsNullOrWhiteSpace($roamingRoot)) {
        throw 'Cannot resolve the Windows profile directories for Codex Dual.'
    }

    [pscustomobject]@{
        ProfileRoot = $profileRoot
        LocalAppData = $localRoot
        RoamingAppData = $roamingRoot
        LauncherRoot = Join-Path $localRoot 'CodexDual'
        CompanyHome = Join-Path $profileRoot '.codex'
        PersonalHome = Join-Path $profileRoot '.codex-personal'
        PersonalUserData = Join-Path $roamingRoot 'Codex-Personal'
        PersonalLocalAppData = Join-Path $localRoot 'CodexDual\PersonalLocalAppData'
    }
}

function New-CodexDualStartInfo {
    param(
        [Parameter(Mandatory = $true)][string]$GuiPath,
        [Parameter(Mandatory = $true)][ValidateSet('Company', 'Personal')][string]$Instance,
        [Parameter(Mandatory = $true)]$Paths
    )

    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $GuiPath
    $startInfo.WorkingDirectory = $Paths.ProfileRoot
    $startInfo.UseShellExecute = $false
    $startInfo.EnvironmentVariables['APPDATA'] = $Paths.RoamingAppData

    # These paths/pipes belong to the caller's running app. The new app resolves its own.
    foreach ($variable in @('CODEX_CLI_PATH', 'CODEX_MCP_NODE_PATH',
        'CODEX_APP_TOOLS_PIPE_PATH', 'CODEX_WINDOWS_REGISTERED_CORE',
        'CODEX_WINDOWS_SANDBOX_PACKAGE_FAMILY', 'SKY_CUA_SERVICE_PATH',
        'SKY_CUA_SERVICE_NATIVE_PIPE_PATH', 'SKY_CUA_NATIVE_PIPE_DIRECTORY')) {
        $startInfo.EnvironmentVariables.Remove($variable)
    }

    if ($Instance -eq 'Personal') {
        $startInfo.Arguments = "--user-data-dir=`"$($Paths.PersonalUserData)`""
        $startInfo.EnvironmentVariables['CODEX_HOME'] = $Paths.PersonalHome
        $startInfo.EnvironmentVariables['CODEX_ELECTRON_USER_DATA_PATH'] = $Paths.PersonalUserData
        # Desktop runtime relocation uses LOCALAPPDATA, not CODEX_HOME or Electron
        # userData. Scope this override to the personal child process only.
        $startInfo.EnvironmentVariables['LOCALAPPDATA'] = $Paths.PersonalLocalAppData
        foreach ($variable in @('OPENAI_API_KEY', 'CODEX_API_KEY', 'CODEX_ACCESS_TOKEN', 'OPENAI_BASE_URL')) {
            $startInfo.EnvironmentVariables.Remove($variable)
        }
    }
    else {
        $startInfo.EnvironmentVariables['CODEX_HOME'] = $Paths.CompanyHome
        $startInfo.EnvironmentVariables['LOCALAPPDATA'] = $Paths.LocalAppData
        # Preserve the default app's single-instance handling when launched from
        # a terminal belonging to the personal profile.
        $startInfo.EnvironmentVariables.Remove('CODEX_ELECTRON_USER_DATA_PATH')
    }

    return $startInfo
}

function Get-CodexInstallInfo {
    $candidateGuiPaths = New-Object System.Collections.Generic.List[string]

    # The installed desktop package is the only build whose side-by-side
    # dependencies still exist after an update. A process left running from
    # the previous package must not win, or both shortcuts relaunch a binary
    # Windows can no longer activate.
    try {
        foreach ($package in @(Get-AppxPackage -Name 'OpenAI.Codex' -ErrorAction SilentlyContinue | Sort-Object Version -Descending)) {
            if (-not [string]::IsNullOrWhiteSpace($package.InstallLocation)) {
                [void]$candidateGuiPaths.Add((Join-Path $package.InstallLocation 'app\ChatGPT.exe'))
            }
        }
    }
    catch {
        # Get-AppxPackage is unavailable in some restricted launcher contexts.
    }

    $codexCommand = Get-Command codex -ErrorAction SilentlyContinue
    if ($null -ne $codexCommand -and -not [string]::IsNullOrWhiteSpace($codexCommand.Source)) {
        $resourcesPath = Split-Path -Parent $codexCommand.Source
        [void]$candidateGuiPaths.Add((Join-Path (Split-Path -Parent $resourcesPath) 'ChatGPT.exe'))
    }

    foreach ($process in @(Get-Process ChatGPT -ErrorAction SilentlyContinue)) {
        try {
            if (-not [string]::IsNullOrWhiteSpace($process.Path)) {
                [void]$candidateGuiPaths.Add($process.Path)
            }
        }
        catch {
            # Some protected child processes do not expose their executable path.
        }
    }

    foreach ($guiPath in @($candidateGuiPaths | Select-Object -Unique)) {
        if (-not (Test-Path -LiteralPath $guiPath -PathType Leaf)) {
            continue
        }

        $appPath = Split-Path -Parent $guiPath
        $resourcesPath = Join-Path $appPath 'resources'
        $asarPath = Join-Path $resourcesPath 'app.asar'
        if (-not (Test-Path -LiteralPath $asarPath -PathType Leaf)) {
            continue
        }

        return [pscustomobject]@{
            GuiPath       = $guiPath
            ResourcesPath = $resourcesPath
            AsarPath      = $asarPath
        }
    }

    throw 'Cannot find a complete ChatGPT desktop installation. Install or repair the desktop app first.'
}

function Test-FileContainsAscii {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Text
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return $false
    }

    $needle = [System.Text.Encoding]::ASCII.GetBytes($Text)
    if ($needle.Length -eq 0) {
        return $true
    }

    $stream = [System.IO.File]::Open($Path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    try {
        $buffer = New-Object byte[] 65536
        $matched = 0

        while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            for ($index = 0; $index -lt $read; $index++) {
                $current = $buffer[$index]
                if ($current -eq $needle[$matched]) {
                    $matched++
                    if ($matched -eq $needle.Length) {
                        return $true
                    }
                }
                elseif ($current -eq $needle[0]) {
                    $matched = 1
                }
                else {
                    $matched = 0
                }
            }
        }

        return $false
    }
    finally {
        $stream.Dispose()
    }
}

function Show-CodexDualMessage {
    param(
        [Parameter(Mandatory = $true)][string]$Message,
        [string]$Title = 'Codex Dual',
        [ValidateSet('Info', 'Warning', 'Error')][string]$Kind = 'Info'
    )

    try {
        Add-Type -AssemblyName System.Windows.Forms -ErrorAction Stop
        $icon = switch ($Kind) {
            'Warning' { [System.Windows.Forms.MessageBoxIcon]::Warning }
            'Error' { [System.Windows.Forms.MessageBoxIcon]::Error }
            default { [System.Windows.Forms.MessageBoxIcon]::Information }
        }
        [void][System.Windows.Forms.MessageBox]::Show(
            $Message,
            $Title,
            [System.Windows.Forms.MessageBoxButtons]::OK,
            $icon
        )
    }
    catch {
        Write-Host "$Title`: $Message"
    }
}

function Get-CodexDualKnownFolder {
    param([Parameter(Mandatory = $true)][ValidateSet('Desktop', 'Documents')][string]$Name)

    $specialFolder = if ($Name -eq 'Desktop') { 'Desktop' } else { 'MyDocuments' }
    $path = [Environment]::GetFolderPath($specialFolder)
    if ([string]::IsNullOrWhiteSpace($path)) {
        if ([string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
            throw "Cannot resolve the current user profile directory for $Name."
        }
        $leaf = if ($Name -eq 'Desktop') { 'Desktop' } else { 'Documents' }
        $path = Join-Path $env:USERPROFILE $leaf
    }
    $path
}

function Set-PersonalCredentialStorage {
    param([Parameter(Mandatory = $true)][string]$CodexHome)

    [void][System.IO.Directory]::CreateDirectory($CodexHome)
    $configPath = Join-Path $CodexHome 'config.toml'
    $credentialSetting = 'cli_auth_credentials_store = "file"'
    $sandboxSetting = 'sandbox = "unelevated"'
    $content = $null

    if (Test-Path -LiteralPath $configPath -PathType Leaf) {
        $content = [System.IO.File]::ReadAllText($configPath)
        if ($content -match '(?m)^\s*cli_auth_credentials_store\s*=') {
            $updated = [regex]::Replace(
                $content,
                '(?m)^\s*cli_auth_credentials_store\s*=\s*[^\r\n]+',
                $credentialSetting,
                1
            )
        }
        else {
            $updated = $credentialSetting + [Environment]::NewLine + $content
        }
    }
    else {
        $updated = $credentialSetting + [Environment]::NewLine
    }

    # Two isolated elevated CODEX_HOME directories compete for the same system-level
    # Windows sandbox users. Keep the personal instance sandboxed without UAC setup.
    $windowsSectionPattern = '(?ms)^(?<header>\s*\[windows\]\s*\r?\n)(?<body>.*?)(?=^\s*\[|\z)'
    $windowsSection = [regex]::Match($updated, $windowsSectionPattern)
    if ($windowsSection.Success) {
        $windowsBody = $windowsSection.Groups['body'].Value
        if ($windowsBody -match '(?m)^\s*sandbox\s*=') {
            $updatedBody = [regex]::Replace(
                $windowsBody,
                '(?m)^\s*sandbox\s*=\s*[^\r\n]+',
                $sandboxSetting,
                1
            )
        }
        else {
            $updatedBody = $sandboxSetting + [Environment]::NewLine + $windowsBody
        }

        $updated = $updated.Substring(0, $windowsSection.Index) +
            $windowsSection.Groups['header'].Value +
            $updatedBody +
            $updated.Substring($windowsSection.Index + $windowsSection.Length)
    }
    else {
        if ($updated.Length -gt 0 -and -not $updated.EndsWith([Environment]::NewLine)) {
            $updated += [Environment]::NewLine
        }
        $updated += [Environment]::NewLine +
            '[windows]' + [Environment]::NewLine +
            $sandboxSetting + [Environment]::NewLine
    }

    if (-not (Test-Path -LiteralPath $configPath) -or $updated -ne $content) {
        $temporaryPath = "$configPath.codexdual.tmp"
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($temporaryPath, $updated, $utf8)
        Move-Item -LiteralPath $temporaryPath -Destination $configPath -Force
    }
}
