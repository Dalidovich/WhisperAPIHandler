[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'linux-x64')]
    [string]$Runtime = 'win-x64',
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [string]$OutputDir = ''
)

$ErrorActionPreference = 'Stop'

function Write-Step([string]$Message) {
    Write-Host "`n=== $Message ===" -ForegroundColor Cyan
}

function Get-NormalizedPath([string]$Path) {
    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $pathRoot = [System.IO.Path]::GetPathRoot($fullPath)
    if ($fullPath -ne $pathRoot) {
        return $fullPath.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar)
    }

    return $fullPath
}

function Test-PathWithin([string]$Path, [string]$Parent) {
    $normalizedPath = Get-NormalizedPath $Path
    $normalizedParent = Get-NormalizedPath $Parent
    $prefix = $normalizedParent.TrimEnd([System.IO.Path]::DirectorySeparatorChar, [System.IO.Path]::AltDirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
    return $normalizedPath.StartsWith($prefix, [System.StringComparison]::OrdinalIgnoreCase)
}

$repoRoot = Get-NormalizedPath $PSScriptRoot
$projectDir = Get-NormalizedPath (Join-Path $repoRoot 'src/WhisperAPIHandler.Api')
$projectFile = Join-Path $projectDir 'WhisperAPIHandler.Api.csproj'
$sampleFile = Join-Path $repoRoot 'samples/test-audio.ogg'

if (-not $OutputDir) {
    $OutputDir = Join-Path (Join-Path $repoRoot 'publish') $Runtime
}

$outputFullPath = Get-NormalizedPath $OutputDir
if ($outputFullPath -eq $repoRoot -or $outputFullPath -eq $projectDir -or
    (Test-PathWithin $outputFullPath $projectDir) -or
    (Test-PathWithin $projectDir $outputFullPath) -or
    (Test-PathWithin $repoRoot $outputFullPath)) {
    throw "OutputDir must be a dedicated folder outside the repository root and project source: $outputFullPath"
}

if (-not (Test-Path -LiteralPath $projectFile -PathType Leaf)) {
    throw "Project file not found: $projectFile"
}
if (-not (Test-Path -LiteralPath $sampleFile -PathType Leaf)) {
    throw "Test recording not found: $sampleFile"
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'dotnet SDK not found in PATH'
}

$sdkList = & dotnet --list-sdks
if ($LASTEXITCODE -ne 0 -or -not ($sdkList -match '^9\.')) {
    throw 'The .NET 9 SDK is required to publish this application.'
}

$stageDir = Join-Path (Join-Path (Join-Path $projectDir 'obj') 'single-exe-stage') $Runtime
$stageParent = Get-NormalizedPath (Join-Path (Join-Path $projectDir 'obj') 'single-exe-stage')
$stageFullPath = Get-NormalizedPath $stageDir
if (-not (Test-PathWithin $stageFullPath $stageParent)) {
    throw "Unsafe staging path: $stageFullPath"
}

$buildOutputDir = Join-Path (Join-Path (Join-Path (Join-Path $projectDir 'bin') $Configuration) 'net9.0') $Runtime
$nativeRuntimeDir = Join-Path $buildOutputDir 'runtimes'
$cpuRuntimeSource = Join-Path $nativeRuntimeDir $Runtime
$vulkanRuntimeSource = Join-Path (Join-Path $nativeRuntimeDir 'vulkan') $Runtime
$cudaRuntimeSource = Join-Path (Join-Path $nativeRuntimeDir 'cuda12') 'win-x64'

Write-Step "Publishing self-contained single-file app for $Runtime"
if (Test-Path -LiteralPath $stageFullPath) {
    Remove-Item -LiteralPath $stageFullPath -Recurse -Force
}
New-Item -ItemType Directory -Path $stageFullPath -Force | Out-Null

& dotnet publish $projectFile `
    -c $Configuration -r $Runtime --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=false `
    -p:IncludeAllContentForSelfExtract=false `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $stageFullPath
if ($LASTEXITCODE -ne 0) {
    throw 'dotnet publish failed'
}

if (-not (Test-Path -LiteralPath $cpuRuntimeSource -PathType Container)) {
    throw "Whisper CPU native runtime was not produced: $cpuRuntimeSource"
}
if (-not (Test-Path -LiteralPath $vulkanRuntimeSource -PathType Container)) {
    throw "Whisper Vulkan native runtime was not produced for ${Runtime}: $vulkanRuntimeSource"
}

Write-Step 'Preparing portable output folder'
New-Item -ItemType Directory -Path $outputFullPath -Force | Out-Null
$outputRuntimeDir = Join-Path $outputFullPath 'runtimes'
if (Test-Path -LiteralPath $outputRuntimeDir) {
    Remove-Item -LiteralPath $outputRuntimeDir -Recurse -Force
}

$stagedRuntimeDir = Join-Path $stageFullPath 'runtimes'
if (Test-Path -LiteralPath $stagedRuntimeDir) {
    Remove-Item -LiteralPath $stagedRuntimeDir -Recurse -Force
}
New-Item -ItemType Directory -Path (Join-Path $stagedRuntimeDir $Runtime) -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path (Join-Path $stagedRuntimeDir 'vulkan') $Runtime) -Force | Out-Null
Copy-Item -Path (Join-Path $cpuRuntimeSource '*') -Destination (Join-Path $stagedRuntimeDir $Runtime) -Recurse -Force
Copy-Item -Path (Join-Path $vulkanRuntimeSource '*') -Destination (Join-Path (Join-Path $stagedRuntimeDir 'vulkan') $Runtime) -Recurse -Force
if ($Runtime -eq 'win-x64') {
    if (-not (Test-Path -LiteralPath $cudaRuntimeSource -PathType Container)) {
        throw "Whisper CUDA native runtime was not produced: $cudaRuntimeSource"
    }

    $cudaRuntimeTarget = Join-Path (Join-Path $stagedRuntimeDir 'cuda12') 'win-x64'
    New-Item -ItemType Directory -Path $cudaRuntimeTarget -Force | Out-Null
    Copy-Item -Path (Join-Path $cudaRuntimeSource '*') -Destination $cudaRuntimeTarget -Recurse -Force
}

$developmentSettings = Join-Path $stageFullPath 'appsettings.Development.json'
if (Test-Path -LiteralPath $developmentSettings) {
    Remove-Item -LiteralPath $developmentSettings -Force
}

foreach ($stageItem in Get-ChildItem -LiteralPath $stageFullPath -Force) {
    $targetItem = Join-Path $outputFullPath $stageItem.Name
    if ($stageItem.Name -eq 'appsettings.json' -and (Test-Path -LiteralPath $targetItem -PathType Leaf)) {
        continue
    }

    Copy-Item -LiteralPath $stageItem.FullName -Destination $outputFullPath -Recurse -Force
}
$currentExecutableName = if ($Runtime -eq 'win-x64') { 'WhisperAPIHandler.Api.exe' } else { 'WhisperAPIHandler.Api' }
$platformExecutables = @('WhisperAPIHandler.Api.exe', 'WhisperAPIHandler.Api')
foreach ($executableName in $platformExecutables) {
    $executablePath = Join-Path $outputFullPath $executableName
    if ((Test-Path -LiteralPath $executablePath) -and $executableName -ne $currentExecutableName) {
        Remove-Item -LiteralPath $executablePath -Force
    }
}

if ($Runtime -eq 'linux-x64' -and $IsLinux) {
    $linuxExecutable = Join-Path $outputFullPath $currentExecutableName
    $linuxMode = [System.IO.UnixFileMode]::UserRead -bor [System.IO.UnixFileMode]::UserWrite -bor [System.IO.UnixFileMode]::UserExecute -bor [System.IO.UnixFileMode]::GroupRead -bor [System.IO.UnixFileMode]::GroupExecute -bor [System.IO.UnixFileMode]::OtherRead -bor [System.IO.UnixFileMode]::OtherExecute
    [System.IO.File]::SetUnixFileMode($linuxExecutable, $linuxMode)
}

$sampleOutputDir = Join-Path $outputFullPath 'samples'
New-Item -ItemType Directory -Path $sampleOutputDir -Force | Out-Null
Copy-Item -LiteralPath $sampleFile -Destination (Join-Path $sampleOutputDir 'test-audio.ogg') -Force

Write-Host "`nPublished app: $outputFullPath" -ForegroundColor Green
Write-Host 'The model and settings remain in this folder after later builds.' -ForegroundColor Green
