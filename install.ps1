# Installs the bbx binary from a GitHub release, checked against the release's SHA256SUMS.
#   irm https://raw.githubusercontent.com/sayinbrahim/agent-blackbox/main/install.ps1 | iex
# $env:BBX_VERSION = '0.4.1' picks a release (default: latest, 0.4.0 or later).
# $env:BBX_INSTALL_DIR picks the target folder (default: %LOCALAPPDATA%\Programs\bbx), which is added to the user PATH
# unless $env:BBX_NO_MODIFY_PATH is set.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$repo = 'sayinbrahim/agent-blackbox'
$dir = if ($env:BBX_INSTALL_DIR) { $env:BBX_INSTALL_DIR } else { Join-Path $env:LOCALAPPDATA 'Programs\bbx' }

$version = $env:BBX_VERSION
if (-not $version) {
    # The latest-release page redirects to .../tag/vX.Y.Z; this avoids the rate-limited API.
    $resp = Invoke-WebRequest -UseBasicParsing -Method Head "https://github.com/$repo/releases/latest"
    $version = ($resp.BaseResponse.ResponseUri, $resp.BaseResponse.RequestMessage.RequestUri | Where-Object { $_ })[0].AbsoluteUri.Split('/')[-1]
}
$version = $version.TrimStart('v')
if ($version -notmatch '^\d+\.\d+\.\d+') { throw "bbx install: unexpected version '$version'." }

$file = "bbx-$version-win-x64.zip"
$base = "https://github.com/$repo/releases/download/v$version"
$tmp = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid())
New-Item -ItemType Directory $tmp | Out-Null
try {
    Write-Host "Downloading bbx $version (win-x64)..."
    Invoke-WebRequest -UseBasicParsing "$base/$file" -OutFile (Join-Path $tmp $file)
    try { Invoke-WebRequest -UseBasicParsing "$base/SHA256SUMS" -OutFile (Join-Path $tmp 'SHA256SUMS') }
    catch { throw "bbx install: release v$version has no SHA256SUMS (releases before 0.4.0 have none)." }

    $line = Get-Content (Join-Path $tmp 'SHA256SUMS') | Where-Object { ($_ -split '\s+')[1] -eq $file }
    if (-not $line) { throw "bbx install: $file is not listed in SHA256SUMS." }
    $expected = ($line -split '\s+')[0]
    $actual = (Get-FileHash -Algorithm SHA256 (Join-Path $tmp $file)).Hash
    if ($actual -ne $expected) { throw "bbx install: checksum mismatch for $file; nothing installed." }

    Expand-Archive (Join-Path $tmp $file) -DestinationPath (Join-Path $tmp 'x')
    New-Item -ItemType Directory -Force $dir | Out-Null
    Copy-Item -Force (Join-Path $tmp 'x\bbx.exe') (Join-Path $dir 'bbx.exe')
}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}

$userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
if (-not $env:BBX_NO_MODIFY_PATH -and -not (($userPath -split ';') -contains $dir)) {
    [Environment]::SetEnvironmentVariable('Path', (@($userPath, $dir) | Where-Object { $_ }) -join ';', 'User')
    Write-Host "Added $dir to your user PATH. Open a new terminal to use it."
}
$env:Path = "$dir;$env:Path"
Write-Host "Installed $(& (Join-Path $dir 'bbx.exe') --version) to $dir\bbx.exe"
Write-Host "Next: run 'bbx init' in your project."
