# Builds the PSP parts inside WSL (run tools/setup-wsl.ps1 once first):
#   psp/pair    -> build/psp/PSP/GAME/PSPREMOTE_PAIR/EBOOT.PBP        pairing program
#   psp/direct  -> build/psp/seplugins/premo_direct/premo_direct.prx  Remote Play route plugin (PSP Go 6.60)
#   psp/wan     -> build/psp/seplugins/premo_direct/premo_wan.prx     WAN bridge, plus roots.pem
# Each source directory is copied to build/psp-obj/<name> and built there; the sources stay clean.
# Usage: powershell -ExecutionPolicy Bypass -File tools/build-psp.ps1
$ErrorActionPreference = 'Stop'

$Distro   = 'Ubuntu-24.04'
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$ObjRoot  = Join-Path $RepoRoot 'build\psp-obj'
$OutRoot  = Join-Path $RepoRoot 'build\psp'
$Plugins  = Join-Path $OutRoot 'seplugins\premo_direct'

# Convert the Windows path to a WSL path (forward slashes survive argument passing).
# "--exec" bypasses the WSL login shell, which would otherwise expand $PATH too early
# (with the Windows PATH entries, spaces and parentheses included).
$wslRoot = (& wsl.exe -d $Distro -u root --exec wslpath -a ($RepoRoot -replace '\\', '/')).Trim()
if ($LASTEXITCODE -ne 0 -or -not $wslRoot) { throw 'wslpath failed. Is the WSL distro installed? Run tools/setup-wsl.ps1.' }

# Single quotes keep $PATH literal so that bash expands the Linux PATH.
$envSetup = 'export PSPDEV=/opt/pspdev PATH=/opt/pspdev/bin:$PATH; '

function Build-Psp([string]$Name, [string]$Product) {
    $obj = Join-Path $ObjRoot $Name
    if (Test-Path $obj) { Remove-Item -Recurse -Force $obj }
    New-Item -ItemType Directory -Force -Path $obj | Out-Null
    Get-ChildItem -File (Join-Path $RepoRoot "psp\$Name") | Where-Object { $_.Extension -in '.c', '.h', '.S', '.exp' -or $_.Name -eq 'Makefile' } |
        Copy-Item -Destination $obj
    Write-Host "Building psp/$Name"
    & wsl.exe -d $Distro -u root --exec bash -lc ($envSetup + "make -C '$wslRoot/build/psp-obj/$Name'") | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "PSP build of psp/$Name failed (make exit code $LASTEXITCODE)" }
    $out = Join-Path $obj $Product
    if (-not (Test-Path $out)) { throw "Build finished but $out is missing" }
    return $out
}

$eboot = Build-Psp 'pair' 'EBOOT.PBP'
$ebootDir = Join-Path $OutRoot 'PSP\GAME\PSPREMOTE_PAIR'
New-Item -ItemType Directory -Force -Path $ebootDir, $Plugins | Out-Null
Copy-Item -Force $eboot (Join-Path $ebootDir 'EBOOT.PBP')
Copy-Item -Force (Build-Psp 'direct' 'premo_direct.prx') $Plugins
Copy-Item -Force (Build-Psp 'wan' 'premo_wan.prx') $Plugins
Copy-Item -Force (Join-Path $RepoRoot 'psp\wan\roots.pem') $Plugins
Copy-Item -Force (Join-Path $RepoRoot 'psp\direct\host.example.txt') $Plugins
foreach ($f in @(Join-Path $ebootDir 'EBOOT.PBP') + @((Get-ChildItem -File $Plugins).FullName)) {
    $i = Get-Item $f
    Write-Host "OK: $($i.FullName) ($($i.Length) bytes)"
}
