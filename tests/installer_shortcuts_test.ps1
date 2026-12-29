# Exercise the actual installer with a minimal payload and private per-user identities.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$compiler = & "$root\scripts\prepare_inno_setup.ps1" | Select-Object -Last 1
$id = 'Mirract.Shortcuts.' + [guid]::NewGuid().ToString('N')
$work = Join-Path $root "work\$id"
$programs = [Environment]::GetFolderPath('Programs')
$current = "$programs\$id"
$old = "$programs\$id-old"
$transition = "$programs\$id-transition"
$installed = "$work\installed"
$shell = New-Object -ComObject WScript.Shell

function New-TestShortcut($path, $target) {
    $link = $shell.CreateShortcut($path)
    $link.TargetPath = $target
    $link.Save()
}

function Invoke-TestSetup($exe, $options) {
    $process = Start-Process -FilePath $exe -ArgumentList @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', $options
    ) -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode) { throw "$exe exited with $($process.ExitCode)" }
}

try {
    New-Item -ItemType Directory -Path "$work\payload", $old, $transition | Out-Null
    Copy-Item "$root\CHANGELOG*.md" "$work\payload"
    foreach ($name in 'iPhoneMirror.exe', 'libusb0.dll') {
        New-Item -ItemType File -Path "$work\payload\$name" | Out-Null
    }
    & $compiler /Q /DMyAppVersion=1.0.0 /DMyNumericVersion=1.0.0.0 "/DMyAppId=$id" `
        "/DMyAppName=$id" "/DMyPreviousAppName=$id-old" "/DMyTransitionAppName=$id-transition" `
        "/DMyAppUserModelId=$id" "/DMyAppPathName=$id.exe" "/DMyDefaultDir=$installed" `
        "/DMyUserDataDir=$work\data" /DMyPrivilegesRequired=lowest "/DMySourceDir=$work\payload" `
        "/DMyOutputDir=$work" "$root\installer\iPhoneMirror.iss"
    if ($LASTEXITCODE) { throw 'Installer compilation failed' }
    $setup = "$work\Mirract-Setup-v1.0.0-x64.exe"
    Invoke-TestSetup $setup '/CURRENTUSER /LANG=english'
    New-TestShortcut "$old\Changelog.lnk" "$installed\CHANGELOG.md"
    New-TestShortcut "$transition\更新記錄.lnk" "$installed\CHANGELOG.zh-TW.md"
    New-TestShortcut "$transition\更新日志.lnk" "$work\payload\CHANGELOG.md"
    New-TestShortcut "$old\Custom.lnk" "$installed\CHANGELOG.md"
    Invoke-TestSetup $setup '/CURRENTUSER /LANG=chinesetaiwan'
    foreach ($path in "$old\Changelog.lnk", "$transition\更新記錄.lnk", "$current\Changelog.lnk") {
        if (Test-Path -LiteralPath $path) { throw "Stale shortcut: $path" }
    }
    foreach ($path in "$transition\更新日志.lnk", "$old\Custom.lnk") {
        if (!(Test-Path -LiteralPath $path)) { throw "Unrelated shortcut deleted: $path" }
    }
    $folder = (New-Object -ComObject Shell.Application).Namespace($current)
    foreach ($name in $id, '更新記錄') {
        $expected = if ($name -eq $id) { $id } else { "$id.Changelog" }
        $item = $folder.ParseName("$name.lnk")
        if ($item.ExtendedProperty('System.AppUserModel.ID') -ne $expected) {
            throw "Incorrect AppUserModelID for $name"
        }
    }
    if ($shell.CreateShortcut("$current\更新記錄.lnk").TargetPath -ne "$installed\CHANGELOG.zh-TW.md") {
        throw 'Incorrect Taiwan changelog target'
    }
} finally {
    if (Test-Path "$installed\unins000.exe") {
        Invoke-TestSetup "$installed\unins000.exe" '/KEEPUSERDATA=1'
    }
    foreach ($path in $old, $transition, $work) {
        if ((Split-Path $path -Leaf) -like "$id*" -and (Test-Path -LiteralPath $path)) {
            Remove-Item -LiteralPath $path -Recurse -Force
        }
    }
}
if (Test-Path -LiteralPath $current) { throw 'Current group remained after uninstall' }
Write-Output 'Installer shortcut migration passed.'
