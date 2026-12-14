# Sets up the PSP build environment: WSL2 Ubuntu 24.04 + pspdev toolchain in /opt/pspdev.
# Idempotent: every step is skipped when already done.
# Usage: powershell -ExecutionPolicy Bypass -File tools/setup-wsl.ps1
$ErrorActionPreference = 'Stop'

$Distro      = 'Ubuntu-24.04'
$PspdevUrl   = 'https://github.com/pspdev/pspdev/releases/download/v20261203/pspdev-ubuntu-latest-x86_64.tar.gz'
$AptPackages = 'build-essential cmake pkgconf libreadline8 libusb-0.1-4 libgpgme11 libarchive-tools fakeroot curl zip'

# "--exec" bypasses the WSL login shell so that bash receives the command unmodified.
# Commands must not contain double quotes (Windows PowerShell does not escape them).
function Invoke-Wsl([string]$Command) {
    & wsl.exe -d $Distro -u root --exec bash -lc $Command
    if ($LASTEXITCODE -ne 0) { throw "WSL command failed ($LASTEXITCODE): $Command" }
}

# 1. Distro. WSL_UTF8 makes "wsl -l" print UTF-8 instead of UTF-16.
$env:WSL_UTF8 = '1'
$distros = @(& wsl.exe -l -q 2>$null) | ForEach-Object { ($_ -replace "`0", '').Trim() }
if ($distros -contains $Distro) {
    Write-Host "[skip] WSL distro $Distro is already installed"
} else {
    Write-Host "[run ] wsl --install -d $Distro --no-launch"
    & wsl.exe --install -d $Distro --no-launch
    if ($LASTEXITCODE -ne 0) { throw "wsl --install failed ($LASTEXITCODE). Run this script as administrator, or reboot if WSL was just enabled." }
}

# 2. apt packages (apt-get skips whatever is already installed).
Write-Host '[run ] apt-get install'
Invoke-Wsl "export DEBIAN_FRONTEND=noninteractive; apt-get update && apt-get install -y $AptPackages"

# 3. pspdev toolchain.
& wsl.exe -d $Distro -u root --exec test -x /opt/pspdev/bin/psp-gcc
if ($LASTEXITCODE -eq 0) {
    Write-Host '[skip] /opt/pspdev/bin/psp-gcc already exists'
} else {
    Write-Host '[run ] downloading pspdev toolchain'
    Invoke-Wsl "set -e; curl -fL --retry 3 -o /tmp/pspdev.tar.gz '$PspdevUrl'; tar -xzf /tmp/pspdev.tar.gz -C /opt/; rm -f /tmp/pspdev.tar.gz; test -x /opt/pspdev/bin/psp-gcc"
}

Invoke-Wsl '/opt/pspdev/bin/psp-gcc --version | head -n 1'
Write-Host 'PSP build environment is ready.'
