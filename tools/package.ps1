# Builds the release packages:
#   dist/PSPRemoteSteamPlay-v<version>.zip      ready-to-run host + PSP pairing program + PSP Go plugins + docs
#   dist/PSPRemoteSteamPlay-v<version>-src.zip  sources + docs
# Also leaves a runnable copy in build/publish (exe + ffmpeg/ + drivers/ + psp/).
# Usage: powershell -ExecutionPolicy Bypass -File tools/package.ps1
# This file is ASCII only on purpose: Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
param([string]$Version = '0.3.2')
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Root    = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Build   = Join-Path $Root 'build'
$Cache   = Join-Path $Build 'cache'
$Publish = Join-Path $Build 'publish'
$Dist    = Join-Path $Root 'dist'
$Name    = "PSPRemoteSteamPlay-v$Version"

$FfmpegUrl       = 'https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip'
$FfmpegFallback  = $env:PSPREMOTE_FFMPEG   # used when the download fails
$ViGEmName       = 'ViGEmBus_1.22.0_x64_x86_arm64.exe'
$ViGEmUrl        = "https://github.com/nefarius/ViGEmBus/releases/download/v1.22.0/$ViGEmName"
# SudoVDA (MIT/CC0) and nefconc (MIT) have no standalone release; Apollo's installer carries the signed build.
$ApolloName      = 'Apollo-0.4.6.exe'
$ApolloUrl       = "https://github.com/ClassicOldSong/Apollo/releases/download/v0.4.6/$ApolloName"
$SevenZip        = 'C:\Program Files\7-Zip\7z.exe'
$SudoVdaSha256   = @{
    'SudoVDA.dll' = '47ee263cb5de9382c6630a2d7f3dafec4a49419f953beec869ca5dd0c460ff63'
    'SudoVDA.inf' = 'ad69ac682756f0cf339b081fac7e6e8159fdf2ca01ca69df8945c7246c286925'
    'sudovda.cat' = '2f9189de5604bec9d86f51640cc540639e394d9ad0f8e689129375e95f2d22f8'
    'sudovda.cer' = '6accdcd519f6179d967db4eaa20ecf25a732ba30e87f4cffebc768b2c13c9007'
    'nefconc.exe' = '9dba1f1a9e2b21843c4a0ca6c6ffa9e747250dd6e42c8c14325ca069ad43ea8f'
}
$EbootRel        = 'PSP\GAME\PSPREMOTE_PAIR\EBOOT.PBP'
$PluginRel       = 'seplugins\premo_direct'
$PluginFiles     = 'premo_direct.prx', 'premo_wan.prx', 'roots.pem', 'host.example.txt'
# "shi yong shuo ming" (user guide) + .md
$GuideName       = (-join [char[]](0x4F7F, 0x7528, 0x8BF4, 0x660E)) + '.md'

function Reset-Dir([string]$Path) {
    if (Test-Path $Path) { Remove-Item -Recurse -Force $Path }
    New-Item -ItemType Directory -Force -Path $Path | Out-Null
}

# Zips the content of a directory with forward-slash entry names. ZipFile.CreateFromDirectory
# under Windows PowerShell 5.1 writes backslashes, which other unzip tools mishandle.
function New-Zip([string]$SourceDir, [string]$ZipPath) {
    if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
    $base = (Resolve-Path $SourceDir).Path.TrimEnd('\') + '\'
    $zip = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -Recurse -File -Force $SourceDir) {
            $entry = $file.FullName.Substring($base.Length).Replace('\', '/')
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, $entry, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        }
    } finally { $zip.Dispose() }
}

function Test-Ffmpeg([string]$Exe) {
    # The host needs the ddagrab and gdigrab inputs and the libx264 and aac encoders.
    $filters  = (& $Exe -hide_banner -filters 2>&1 | Out-String)
    $encoders = (& $Exe -hide_banner -encoders 2>&1 | Out-String)
    $devices  = (& $Exe -hide_banner -devices 2>&1 | Out-String)
    return ($filters -match 'ddagrab') -and ($encoders -match 'libx264') -and ($encoders -match '\saac\s') -and ($devices -match 'gdigrab')
}

New-Item -ItemType Directory -Force -Path $Cache, $Dist | Out-Null

# 1. Host program ---------------------------------------------------------------------------
Write-Host '== dotnet publish'
Reset-Dir $Publish
& dotnet publish (Join-Path $Root 'host\src\PspRemote.Host') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -nologo -v q -o $Publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
if (-not (Test-Path (Join-Path $Publish 'PspRemoteHost.exe'))) { throw 'PspRemoteHost.exe was not produced' }

# 2. ffmpeg ---------------------------------------------------------------------------------
Write-Host '== ffmpeg'
$ffDir = Join-Path $Publish 'ffmpeg'
New-Item -ItemType Directory -Force -Path $ffDir | Out-Null
$ffSource = $null
try {
    $ffZip = Join-Path $Cache 'ffmpeg-release-essentials.zip'
    if (-not (Test-Path $ffZip)) {
        Invoke-WebRequest -Uri $FfmpegUrl -OutFile "$ffZip.part" -UseBasicParsing
        Move-Item -Force "$ffZip.part" $ffZip
    }
    $zip = [System.IO.Compression.ZipFile]::OpenRead($ffZip)
    try {
        $exe = $zip.Entries | Where-Object { $_.FullName -match '/bin/ffmpeg\.exe$' } | Select-Object -First 1
        $lic = $zip.Entries | Where-Object { $_.FullName -match '^[^/]+/LICENSE$' } | Select-Object -First 1
        if (-not $exe -or -not $lic) { throw 'ffmpeg.exe or LICENSE not found in the downloaded archive' }
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($exe, (Join-Path $ffDir 'ffmpeg.exe'), $true)
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($lic, (Join-Path $ffDir 'LICENSE'), $true)
    } finally { $zip.Dispose() }
    if (-not (Test-Ffmpeg (Join-Path $ffDir 'ffmpeg.exe'))) { throw 'downloaded ffmpeg lacks ddagrab, gdigrab, libx264 or aac' }
    $ffSource = $FfmpegUrl
} catch {
    Write-Warning "ffmpeg download not usable ($($_.Exception.Message)); falling back to PSPREMOTE_FFMPEG ($FfmpegFallback)"
    if (-not $FfmpegFallback -or -not (Test-Path $FfmpegFallback)) { throw "No ffmpeg available: download failed and PSPREMOTE_FFMPEG does not name an existing ffmpeg.exe" }
    Copy-Item -Force $FfmpegFallback (Join-Path $ffDir 'ffmpeg.exe')
    if (-not (Test-Ffmpeg (Join-Path $ffDir 'ffmpeg.exe'))) { throw "$FfmpegFallback lacks ddagrab, gdigrab, libx264 or aac" }
    $localLicense = Join-Path (Split-Path (Split-Path $FfmpegFallback)) 'LICENSE'
    if (Test-Path $localLicense) { Copy-Item -Force $localLicense (Join-Path $ffDir 'LICENSE') }
    else { Set-Content -Encoding ASCII (Join-Path $ffDir 'LICENSE') 'FFmpeg is licensed under the GNU GPL version 3 (this build enables libx264). Source: https://ffmpeg.org/download.html' }
    $ffSource = $FfmpegFallback
}
Write-Host "   ffmpeg from $ffSource"

# 3. ViGEmBus installer ---------------------------------------------------------------------
Write-Host '== ViGEmBus installer'
$haveViGEm = $false
try {
    $vigem = Join-Path $Cache $ViGEmName
    if (-not (Test-Path $vigem)) {
        Invoke-WebRequest -Uri $ViGEmUrl -OutFile "$vigem.part" -UseBasicParsing
        Move-Item -Force "$vigem.part" $vigem
    }
    New-Item -ItemType Directory -Force -Path (Join-Path $Publish 'drivers') | Out-Null
    Copy-Item -Force $vigem (Join-Path $Publish "drivers\$ViGEmName")
    $haveViGEm = $true
} catch {
    Write-Warning "ViGEmBus installer not bundled ($($_.Exception.Message)); the host will point users to the nefarius/ViGEmBus releases page"
}

# 3b. SudoVDA virtual display driver --------------------------------------------------------
Write-Host '== SudoVDA virtual display driver'
$haveVdd = $false
try {
    $apollo = Join-Path $Cache $ApolloName
    if (-not (Test-Path $apollo)) {
        Invoke-WebRequest -Uri $ApolloUrl -OutFile "$apollo.part" -UseBasicParsing
        Move-Item -Force "$apollo.part" $apollo
    }
    if (-not (Test-Path $SevenZip)) { throw "7-Zip not found at $SevenZip (needed to unpack $ApolloName)" }
    $unpack = Join-Path $Cache 'apollo-unpacked'
    Reset-Dir $unpack
    & $SevenZip x -y "-o$unpack" $apollo 'drivers\sudovda\*' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7-Zip failed ($LASTEXITCODE)" }
    $vddDir = Join-Path $Publish 'drivers\sudovda'
    New-Item -ItemType Directory -Force -Path $vddDir | Out-Null
    foreach ($file in $SudoVdaSha256.Keys) {
        $path = Join-Path $unpack "drivers\sudovda\$file"
        $hash = (Get-FileHash -Algorithm SHA256 $path).Hash.ToLowerInvariant()
        if ($hash -ne $SudoVdaSha256[$file]) { throw "$file has SHA-256 $hash, expected $($SudoVdaSha256[$file])" }
        Copy-Item -Force $path (Join-Path $vddDir $file)
    }
    Set-Content -Encoding ASCII (Join-Path $vddDir 'LICENSE.txt') @(
        'SudoVDA.dll, SudoVDA.inf, sudovda.cat, sudovda.cer: SudoMaker Virtual Display Adapter 1.10.9.289,',
        'https://github.com/SudoMaker/SudoVDA - "MIT and CC0 or Public Domain, choose the least restrictive option".',
        'nefconc.exe: nefcon by Nefarius Software Solutions e.U., MIT License, https://github.com/nefarius/nefcon',
        "Both taken unchanged from the Apollo 0.4.6 installer ($ApolloUrl).")
    $haveVdd = $true
} catch {
    Write-Warning "SudoVDA driver not bundled ($($_.Exception.Message)); the tray cannot install the virtual display driver"
}

# 4. PSP pairing program and PSP Go plugins ---------------------------------------------------
Write-Host '== PSP pairing program and plugins'
$eboot = Join-Path $Build "psp\$EbootRel"
$pluginSrc = Join-Path $Build "psp\$PluginRel"
$havePlugins = { ($PluginFiles | Where-Object { -not (Test-Path (Join-Path $pluginSrc $_)) }).Count -eq 0 }
if (-not (Test-Path $eboot) -or -not (& $havePlugins)) {
    try { & (Join-Path $PSScriptRoot 'build-psp.ps1') } catch { Write-Warning "PSP build failed: $($_.Exception.Message)" }
}
$haveEboot = Test-Path $eboot
if ($haveEboot) {
    $dest = Join-Path $Publish "psp\$EbootRel"
    New-Item -ItemType Directory -Force -Path (Split-Path $dest) | Out-Null
    Copy-Item -Force $eboot $dest
} else {
    Write-Warning 'EBOOT.PBP is missing: the package gets the -noeboot suffix and ships the PSP sources only'
    $Name = "$Name-noeboot"
}
if (& $havePlugins) {
    $dest = Join-Path $Publish "psp\$PluginRel"
    New-Item -ItemType Directory -Force -Path $dest | Out-Null
    foreach ($f in $PluginFiles) { Copy-Item -Force (Join-Path $pluginSrc $f) $dest }
} else {
    Write-Warning "PSP Go plugins are missing from build\psp\$PluginRel; the package ships without them"
}

# 5. Release zip ----------------------------------------------------------------------------
Write-Host '== release zip'
$stageRoot = Join-Path $Build 'stage'
$stage = Join-Path $stageRoot $Name
Reset-Dir $stageRoot
Copy-Item -Recurse -Force $Publish $stage
# Only the user-facing docs go into the release; design and reverse-engineering notes stay out.
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'docs') | Out-Null
foreach ($doc in '07-user-guide.md', '10-self-hosted.md', 'CHANGELOG.md') { Copy-Item -Force (Join-Path $Root "docs\$doc") (Join-Path $stage 'docs') }
Copy-Item -Force (Join-Path $Root 'docs\07-user-guide.md') (Join-Path $stage $GuideName)
Copy-Item -Force (Join-Path $Root 'README.md') (Join-Path $stage 'README.md')
Copy-Item -Force (Join-Path $Root 'LICENSE') (Join-Path $stage 'LICENSE')
if (-not $haveEboot) {
    New-Item -ItemType Directory -Force -Path (Join-Path $stage 'psp') | Out-Null
    Copy-Item -Recurse -Force (Join-Path $Root 'psp\pair') (Join-Path $stage 'psp\pair')
}
$releaseZip = Join-Path $Dist "$Name.zip"
New-Zip $stageRoot $releaseZip

# 6. Source zip -----------------------------------------------------------------------------
Write-Host '== source zip'
$srcRoot = Join-Path $Build 'stage-src'
$src = $srcRoot   # docs/ host/ psp/ tools/ LICENSE sit at the zip root
Reset-Dir $srcRoot
foreach ($dir in 'docs', 'host', 'psp', 'tools') {
    & robocopy (Join-Path $Root $dir) (Join-Path $src $dir) /E /XD bin obj .vs TestResults /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed for $dir ($LASTEXITCODE)" }
}
Copy-Item -Force (Join-Path $Root 'LICENSE') (Join-Path $src 'LICENSE')
Copy-Item -Force (Join-Path $Root 'README.md') (Join-Path $src 'README.md')
$srcZip = Join-Path $Dist "$Name-src.zip"
New-Zip $srcRoot $srcZip

Remove-Item -Recurse -Force $stageRoot, $srcRoot
$global:LASTEXITCODE = 0
foreach ($f in $releaseZip, $srcZip) { $i = Get-Item $f; Write-Host ("OK: {0} ({1:N1} MB)" -f $i.FullName, ($i.Length / 1MB)) }
if (-not $haveViGEm) { Write-Host 'NOTE: drivers/ is missing from the release zip' }
if (-not $haveVdd) { Write-Host 'NOTE: drivers/sudovda is missing from the release zip' }
