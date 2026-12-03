param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/windows-x64'),
    [string]$Dotnet = 'dotnet',
    [string]$ZipPath
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if ($ZipPath) {
    $ZipPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ZipPath)
    if ([IO.Path]::GetExtension($ZipPath) -ine '.zip' -or (Test-Path -LiteralPath $ZipPath) -or
        $ZipPath.StartsWith("$OutputDirectory\", [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a new ZIP file outside the build output directory.'
    }
}
if ((Test-Path -LiteralPath $OutputDirectory) -and @(Get-ChildItem -LiteralPath $OutputDirectory -Force).Count -ne 0) {
    throw 'Use an empty output directory for the portable package.'
}
$project = Join-Path $root 'src/Harmony.Desktop/Harmony.Desktop.csproj'
if (Test-Path -LiteralPath $Dotnet -PathType Leaf) { $Dotnet = (Resolve-Path -LiteralPath $Dotnet).Path }
Push-Location -LiteralPath $root
try {
    & $Dotnet publish $project -c Release -r win-x64 --self-contained true `
        -p:DebugType=None -p:DebugSymbols=false -p:HarmonyPortablePackage=true `
        -p:Deterministic=true -p:ContinuousIntegrationBuild=true -p:IncludeSourceRevisionInInformationalVersion=false `
        "-p:PathMap=$root=/_/" -o $OutputDirectory
    if ($LASTEXITCODE -ne 0) { throw 'Windows publish failed.' }
} finally {
    Pop-Location
}
foreach ($file in @('README.md','THIRD_PARTY_NOTICES.md','LICENSE','scripts/Initialize-Models.ps1',
        'scripts/model-requirements.txt','build/btc-assets.json',
        'docs/overlay-chord-example.png','docs/overlay-out-of-scale-example.png')) {
    $source = Join-Path $root $file
    if ($file -eq 'LICENSE' -and !(Test-Path -LiteralPath $source -PathType Leaf)) { continue }
    $target = Join-Path $OutputDirectory $file
    $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
    Copy-Item -LiteralPath $source -Destination $target
}
$exe = Get-Item -LiteralPath (Join-Path $OutputDirectory 'HarmonyOverlay.exe')
$exe.FullName
if ($ZipPath) {
    $null = New-Item -ItemType Directory -Path (Split-Path -Parent $ZipPath) -Force
    Compress-Archive -LiteralPath $OutputDirectory -DestinationPath $ZipPath
    $ZipPath
}
