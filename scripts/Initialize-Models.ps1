param(
    [string]$AppDirectory,
    [string]$Python,
    [string]$CacheRoot,
    [string]$BtcDirectory,
    [switch]$RhythmOnly,
    [switch]$ReplaceConfig
)

$ErrorActionPreference = 'Stop'
if ($RhythmOnly -and $BtcDirectory) { throw 'Choose rhythm-only mode or a BTC directory.' }
if (!$IsWindows -and !$IsMacOS) { throw 'Use PowerShell 7 on Windows or macOS to install the models.' }
$root = Split-Path -Parent $PSScriptRoot

if ($IsMacOS) {
    $userProfileDirectory = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
    $dataRoot = Join-Path $userProfileDirectory 'Library/Application Support/HarmonyOverlay'
    if (!$Python) { $Python = 'python3' }
    if (!$CacheRoot) { $CacheRoot = Join-Path $dataRoot 'model-cache-v1' }
    if ($AppDirectory) {
        $app = (Resolve-Path -LiteralPath $AppDirectory).ProviderPath
        if ($app.EndsWith('.app',[StringComparison]::OrdinalIgnoreCase)) {
            $app = Join-Path $app 'Contents/MacOS'
        }
        $hasWorker = (Test-Path -LiteralPath (Join-Path $app '../Resources/models/chord_worker.py') -PathType Leaf) -or
            (Test-Path -LiteralPath (Join-Path $app 'models/chord_worker.py') -PathType Leaf)
        if (!(Test-Path -LiteralPath (Join-Path $app 'HarmonyOverlay') -PathType Leaf) -or !$hasWorker) {
            throw 'AppDirectory must point to HarmonyOverlay.app or its Contents/MacOS folder.'
        }
    }
    $config = Join-Path $dataRoot 'harmony-model.json'
    $venvExecutable = 'bin/python'
    $expectedMachine = 'arm64'
    $pythonDescription = 'arm64 Python 3.13'
    $torchArguments = @('--index-url', 'https://pypi.org/simple', 'torch==2.13.0')
} else {
    if (!$Python) { $Python = 'python' }
    if (!$CacheRoot) { $CacheRoot = Join-Path $env:LOCALAPPDATA 'HarmonyOverlay/model-cache-v1' }
    if (!$AppDirectory) {
        $AppDirectory = if (Test-Path -LiteralPath (Join-Path $root 'HarmonyOverlay.exe') -PathType Leaf) {
            $root
        } else {
            Join-Path $root 'artifacts/windows-x64'
        }
    }
    $app = (Resolve-Path -LiteralPath $AppDirectory).ProviderPath
    if (!(Test-Path -LiteralPath (Join-Path $app 'HarmonyOverlay.exe') -PathType Leaf) -or
        !(Test-Path -LiteralPath (Join-Path $app 'models/chord_worker.py') -PathType Leaf)) {
        throw 'AppDirectory must point to the complete Windows application folder.'
    }
    $config = Join-Path $app 'harmony-model.json'
    $venvExecutable = 'Scripts/python.exe'
    $expectedMachine = 'any64'
    $pythonDescription = '64-bit Python 3.13'
    $torchArguments = @('--index-url', 'https://download.pytorch.org/whl/cpu', 'torch==2.13.0+cpu')
}

$CacheRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CacheRoot)
if ($IsMacOS -and $CacheRoot -match '(?i)(?:^|/)[^/]+\.app(?:/|$)') {
    throw 'Choose a CacheRoot outside the macOS application bundle.'
}
if ((Test-Path -LiteralPath $config) -and !$ReplaceConfig) {
    throw 'harmony-model.json already exists. Pass -ReplaceConfig to select a different model setup.'
}

function Confirm-PinnedFile([string]$Path, [string]$Sha256, [switch]$AllowWindowsNewlines) {
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Missing model file: $Path" }
    if ((Get-FileHash -LiteralPath $Path).Hash -ieq $Sha256) { return }
    if ($AllowWindowsNewlines -and [IO.Path]::GetExtension($Path) -in @('.py','.yaml')) {
        $utf8 = [Text.UTF8Encoding]::new($false, $true)
        $text = $utf8.GetString([IO.File]::ReadAllBytes($Path)).Replace("`r`n", "`n")
        $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($utf8.GetBytes($text)))
        if ($digest -ieq $Sha256) { return }
    }
    throw "Changed model file: $Path"
}

function Get-PinnedFile([string]$Uri, [string]$Destination, [string]$Sha256) {
    if (!(Test-Path -LiteralPath $Destination)) {
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $Destination) -Force
        $partial = "$Destination.part"
        Invoke-WebRequest -Uri $Uri -OutFile $partial -TimeoutSec 120
        Confirm-PinnedFile $partial $Sha256
        [IO.File]::Move($partial, $Destination)
    }
    Confirm-PinnedFile $Destination $Sha256
}

$cache = (New-Item -ItemType Directory -Path $CacheRoot -Force).FullName
$cacheLock = [IO.File]::Open((Join-Path $cache '.install.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if (!$RhythmOnly) {
        $assetPath = Join-Path $root 'build/btc-assets.json'
        $assets = Get-Content -LiteralPath $assetPath -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
        if ($BtcDirectory) {
            $BtcDirectory = (Resolve-Path -LiteralPath $BtcDirectory).Path
            foreach ($item in $assets.btcSha256.GetEnumerator()) {
                if ($item.Key -eq 'LICENSE') { continue }
                Confirm-PinnedFile (Join-Path $BtcDirectory $item.Key) $item.Value -AllowWindowsNewlines
            }
        } else {
            $BtcDirectory = Join-Path $cache 'btc-ismir19'
            $btcSource = "https://raw.githubusercontent.com/jayg996/BTC-ISMIR19/$($assets.btcRevision)"
            foreach ($item in $assets.btcSha256.GetEnumerator()) {
                Get-PinnedFile "$btcSource/$($item.Key)" (Join-Path $BtcDirectory $item.Key) $item.Value
            }
        }
    }

    $revision = '353065f154b50442b1bddfa5c020a40f0e64c564'
    $upstream = "https://raw.githubusercontent.com/CPJKU/beat_this_live/$revision"
    $source = Join-Path $cache 'beat-this-source'
    $files = [ordered]@{
        'LICENSE' = '222d6d17d8da0d4bce30cda0aefefd971eeb6f11107479f21ab52d9409369f55'
        'beat_this/__init__.py' = 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855'
        'beat_this/utils.py' = '6375cd2086b23d53dbb08bb2e51403fe34d7f4732b3e17c0e1fb0196067f6573'
        'beat_this/model/__init__.py' = 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855'
        'beat_this/model/beat_tracker.py' = '80912c9ff481498d9a8302b3e7fd14f07855c8e689d529239d6eb2b1a0f8fa9f'
        'beat_this/model/roformer.py' = '07d78157ed9a79335af150407b74551e1eceeb3f03c2b59b368e9744007f7c8a'
    }
    $beat = Join-Path $cache 'beat-this-live-zero'
    $checkpoint = 'beat_this_live_zero.ckpt'
    $checkpointSha = 'f95ddc8ce271dee67b1e14a883326017dbee95ef270ffb944a2af02733ab2ccd'
    Get-PinnedFile "https://cloud.cp.jku.at/public.php/dav/files/xe57reQoRJzrw9N/$checkpoint" `
        (Join-Path $beat $checkpoint) $checkpointSha
    foreach ($item in $files.GetEnumerator()) {
        $verified = Join-Path $source $item.Key
        Get-PinnedFile "$upstream/$($item.Key)" $verified $item.Value
        $staged = Join-Path $beat (Join-Path 'source' $item.Key)
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $staged) -Force
        Copy-Item -LiteralPath $verified -Destination $staged -Force
    }
    $roformer = Join-Path $beat 'source/beat_this/model/roformer.py'
    $contents = [IO.File]::ReadAllText($roformer)
    # The worker provides bounded CPU attention through PyTorch SDPA.
    $old = 'flex_attention_compiled = torch.compile(flex_attention)'
    if (!$contents.Contains($old)) { throw 'The pinned Beat This! source is missing the expected attention declaration.' }
    [IO.File]::WriteAllText($roformer, $contents.Replace($old, 'flex_attention_compiled = flex_attention'), [Text.UTF8Encoding]::new($false))
    @{revision=$revision;checkpointSha256=$checkpointSha;cpuAttention='bounded PyTorch SDPA'} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $beat 'assets.json') -Encoding utf8

    $venv = Join-Path $cache 'venv'
    $workerPython = Join-Path $venv $venvExecutable
    if (!(Test-Path -LiteralPath $workerPython)) {
        & $Python -m venv $venv
        if ($LASTEXITCODE -ne 0) { throw "Could not create the local Python environment. Use $pythonDescription." }
    }
    & $workerPython -c 'import platform, struct, sys; sys.exit(0 if sys.version_info[:2] == (3, 13) and struct.calcsize("P") == 8 and sys.argv[1] in ("any64", platform.machine().lower()) else 1)' $expectedMachine
    if ($LASTEXITCODE -ne 0) { throw "The pinned model environment requires $pythonDescription. Use -Python and a fresh -CacheRoot to select it." }
    & $workerPython -m pip --isolated --disable-pip-version-check install --no-deps @torchArguments
    if ($LASTEXITCODE -ne 0) { throw 'Could not install CPU PyTorch into the local Python environment.' }
    $requirements = Join-Path $PSScriptRoot 'model-requirements.txt'
    & $workerPython -m pip --isolated --disable-pip-version-check install --index-url https://pypi.org/simple -r $requirements
    if ($LASTEXITCODE -ne 0) { throw 'Could not install model dependencies into the local Python environment.' }
    & $workerPython -m pip --isolated --disable-pip-version-check check
    if ($LASTEXITCODE -ne 0) { throw 'The model environment has incompatible dependencies.' }

    $settings = [ordered]@{
        PythonExecutable=$workerPython;BeatDirectory=$beat;RhythmDecoder='beat-this-live'
        CacheDirectory=(Join-Path $cache 'numba');StartRhythmEarly=$true;ResetRhythmOnSilence=$true
        RhythmOnly=$RhythmOnly.IsPresent
    }
    if ($BtcDirectory) {
        $settings['BtcDirectory'] = $BtcDirectory
        $settings['PreparedCqt'] = $true
        $settings['ThreePitchViews'] = $true
        $settings['TorchThreads'] = 2
        $settings['PublishChordsFirst'] = $true
    }
    $null = New-Item -ItemType Directory -Path (Split-Path -Parent $config) -Force
    $pending = "$config.$PID.part"
    $settings | ConvertTo-Json | Set-Content -LiteralPath $pending -Encoding utf8
    [IO.File]::Move($pending, $config, $ReplaceConfig.IsPresent)
    "Model configuration installed: $config"
} finally {
    $cacheLock.Dispose()
}
