[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$')]
    [string]$Version,
    [switch]$AllowVersionOverride,
    [switch]$SkipAppBuild,
    [switch]$FastCompression,
    [switch]$OmitUxPlayRuntime,
    [switch]$IncludeUxPlayRuntime,
    [string]$SourceDirectory,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$UsbTouchBridgeRuntimeScript = Join-Path $Root 'scripts\UsbTouchBridgeRuntime.ps1'
if (-not (Test-Path -LiteralPath $UsbTouchBridgeRuntimeScript -PathType Leaf)) {
    throw "USB touch bridge runtime validator is missing: $UsbTouchBridgeRuntimeScript"
}
. $UsbTouchBridgeRuntimeScript
$UxPlayRuntimeManifestPath = Join-Path $Root 'scripts\uxplay-runtime-manifest.psd1'
if (-not (Test-Path -LiteralPath $UxPlayRuntimeManifestPath -PathType Leaf)) {
    throw "UxPlay runtime manifest is missing: $UxPlayRuntimeManifestPath"
}
$UxPlayRuntimeManifest = Import-PowerShellDataFile -LiteralPath $UxPlayRuntimeManifestPath
$UxPlayRuntimeFiles = @($UxPlayRuntimeManifest.Files)
if ($UxPlayRuntimeFiles.Count -eq 0 -or
    @($UxPlayRuntimeFiles | Select-Object -Unique).Count -ne $UxPlayRuntimeFiles.Count -or
    @($UxPlayRuntimeFiles | Where-Object {
        [string]::IsNullOrWhiteSpace($_) -or [IO.Path]::IsPathRooted($_) -or
        $_.Split([IO.Path]::DirectorySeparatorChar) -contains '..'
    }).Count -ne 0) {
    throw 'UxPlay runtime manifest is invalid.'
}

function Get-ProjectVersion([string]$ProjectPath) {
    [xml]$project = Get-Content -LiteralPath $ProjectPath -Raw
    $versions = @($project.Project.PropertyGroup | ForEach-Object {
        if ($null -ne $_.Version -and
            -not [string]::IsNullOrWhiteSpace([string]$_.Version)) {
            ([string]$_.Version).Trim()
        }
    } | Select-Object -Unique)
    if ($versions.Count -ne 1) {
        throw "Project must declare exactly one Version: $ProjectPath"
    }
    return $versions[0]
}

$AppProjectPath = Join-Path $Root 'src\App\iPhoneMirror.App.csproj'
$AppProjectVersion = Get-ProjectVersion $AppProjectPath
$VersionWasSpecified = -not [string]::IsNullOrWhiteSpace($Version)
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = $AppProjectVersion
}
if ($Version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') {
    throw "Invalid installer version in ${AppProjectPath}: $Version"
}
if ($AllowVersionOverride -and -not $VersionWasSpecified) {
    throw '-AllowVersionOverride requires an explicit -Version.'
}
foreach ($project in @(
    $AppProjectPath,
    (Join-Path $Root 'src\DriverInstaller\iPhoneMirror.DriverInstaller.csproj')
)) {
    $projectVersion = Get-ProjectVersion $project
    if (-not $AllowVersionOverride -and
        -not [string]::Equals($projectVersion, $Version,
            [StringComparison]::Ordinal)) {
        throw "Installer version $Version does not match $project version $projectVersion."
    }
}
$SourceDirectory = if ($SourceDirectory) {
    [IO.Path]::GetFullPath($SourceDirectory)
} else { Join-Path $Root 'outputs\iPhoneMirror.Installer' }
$OutputDirectory = if ($OutputDirectory) {
    [IO.Path]::GetFullPath($OutputDirectory)
} else { Join-Path $Root 'outputs\releases' }
. (Join-Path $PSScriptRoot 'DdiBundle.ps1')
$numericVersion = ($Version -split '-', 2)[0] + '.0'
$expectedName = "Mirract-Setup-v$Version-x64.exe"
$expectedPath = Join-Path $OutputDirectory $expectedName

Push-Location $Root
try {
    if (-not $SkipAppBuild) {
        & (Join-Path $Root 'build.ps1') -Configuration Release -Version $Version -OmitUxPlayRuntime:$OmitUxPlayRuntime -IncludeUxPlayRuntime:$IncludeUxPlayRuntime
        if ($LASTEXITCODE -ne 0) { throw "Release build failed: $LASTEXITCODE" }
    }
    $appExecutable = Join-Path $SourceDirectory 'iPhoneMirror.exe'
    if (Test-Path -LiteralPath (Join-Path $SourceDirectory 'FrameGeneration')) {
        throw 'Remove bundled frame generation components from the installer payload.'
    }
    if (Test-Path -LiteralPath (Join-Path $SourceDirectory 'tools\NekoDrop')) {
        throw 'Installer input contains an old NekoDrop bundle. Rebuild the application payload first.'
    }
    Assert-BundledDdi (Join-Path $SourceDirectory 'tools\ddi')
    if (-not (Test-Path -LiteralPath $appExecutable -PathType Leaf)) {
        throw "Published application is missing: $appExecutable"
    }
    $productVersion = (Get-Item -LiteralPath $appExecutable).VersionInfo.ProductVersion
    $actualVersion = ($productVersion -split '\+', 2)[0].Trim()
    if ($actualVersion -ne $Version) {
        throw "Installer version $Version does not match application version $actualVersion."
    }
    $driverExecutable = Join-Path $SourceDirectory 'iPhoneMirror.Driver.exe'
    if (-not (Test-Path -LiteralPath $driverExecutable -PathType Leaf)) {
        throw "Published driver manager is missing: $driverExecutable"
    }
    $driverProductVersion = (Get-Item -LiteralPath $driverExecutable).VersionInfo.ProductVersion
    $actualDriverVersion = ($driverProductVersion -split '\+', 2)[0].Trim()
    if ($actualDriverVersion -ne $Version) {
        throw "Installer version $Version does not match driver version $actualDriverVersion."
    }
    $requiredPayload = @('CHANGELOG.md', 'CHANGELOG.zh-TW.md', 'DRIVER_DEPENDENCIES.md', 'LICENSE',
            'THIRD_PARTY_NOTICES.md',
            'tools\iUsbBridge.exe', 'tools\iUsbBridge.runtime.json',
            'tools\updater\Apply-ZipUpdate.ps1',
            'libusb0.dll', 'msvcp140.dll',
            'vcruntime140.dll', 'vcruntime140_1.dll',
            'iPhoneMirror.Core.dll', 'iPhoneMirror.UsbConfigurationSwitch.exe',
            'iPhoneMirror.dll', 'iPhoneMirror.deps.json',
            'iPhoneMirror.runtimeconfig.json', 'iPhoneMirror.Driver.exe', 'hostfxr.dll',
            'hostpolicy.dll', 'coreclr.dll', 'PresentationFramework.dll',
            'createdump.exe', 'mscordaccore.dll', 'mscordbi.dll', 'mscorrc.dll',
            'Wireless\msvcp140.dll', 'Wireless\vcruntime140.dll',
            'Wireless\vcruntime140_1.dll')
    if ($IncludeUxPlayRuntime -and -not $OmitUxPlayRuntime) {
        $requiredPayload += @($UxPlayRuntimeFiles | ForEach-Object {
            Join-Path 'Wireless\UxPlay' $_
        })
    }
    foreach ($required in $requiredPayload) {
        if (-not (Test-Path -LiteralPath (Join-Path $SourceDirectory $required) -PathType Leaf)) {
            throw "Installer payload is missing: $required"
        }
    }
    Assert-UsbTouchBridgeRuntime (Join-Path $SourceDirectory 'tools') 'Installer payload'
    $versionedDac = @(Get-ChildItem -LiteralPath $SourceDirectory `
        -Filter 'mscordaccore_amd64_amd64_*.dll' -File)
    if ($versionedDac.Count -ne 1) {
        throw 'Installer payload must contain exactly one versioned .NET DAC.'
    }
    $appleSupportPackage = Join-Path $SourceDirectory 'AppleMobileDeviceSupport64.msi'
    if (Test-Path -LiteralPath $appleSupportPackage -PathType Leaf) {
        . (Join-Path $Root 'scripts\AppleSupportPackage.ps1')
        [void](Assert-TrustedAppleSupportPackage $appleSupportPackage)
    }
    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    $compiler = & (Join-Path $Root 'scripts\prepare_inno_setup.ps1') |
        Select-Object -Last 1
    if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
        throw "Inno Setup compiler is missing: $compiler"
    }
    $compression = @()
    if ($FastCompression) {
        $compression = @('/DMyCompression=lzma2/fast', '/DFastCiCompression')
    }
    & $compiler @compression "/DMyAppVersion=$Version" "/DMyNumericVersion=$numericVersion" `
        "/DMySourceDir=$SourceDirectory" "/DMyOutputDir=$OutputDirectory" `
        (Join-Path $Root 'installer\iPhoneMirror.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup build failed: $LASTEXITCODE" }
    if (-not (Test-Path -LiteralPath $expectedPath -PathType Leaf)) {
        throw "Installer output is missing: $expectedPath"
    }
    $setupVersion = (Get-Item -LiteralPath $expectedPath).VersionInfo.ProductVersion
    $actualSetupVersion = ($setupVersion -split '\+', 2)[0].Trim()
    if ($actualSetupVersion -ne $Version) {
        throw "Installer product version mismatch: expected $Version, got $setupVersion"
    }
    Write-Output $expectedPath
}
finally { Pop-Location }
