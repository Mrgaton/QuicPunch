@echo off
setlocal
if "%~2"=="" (
  echo Usage: %~nx0 HTTPS_RELEASE_URL SHA256 1>&2
  exit /b 2
)
set "QUICNET_TEMPORARY_URL=%~1"
set "QUICNET_TEMPORARY_SHA256=%~2"
powershell.exe -NoLogo -NoProfile -Command ^
  "$ErrorActionPreference = 'Stop';" ^
  "$uri = [uri]$env:QUICNET_TEMPORARY_URL; if (!$uri.IsAbsoluteUri -or $uri.Scheme -ne 'https' -or $env:QUICNET_TEMPORARY_SHA256 -notmatch '^[0-9a-f]{64}$') { throw 'Provide an HTTPS release URL and its trusted SHA-256.' };" ^
  "[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12;" ^
  "$dir = Join-Path ([IO.Path]::GetTempPath()) ('QuicNet-download-' + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory -Path $dir | Out-Null;" ^
  "try { $exe = Join-Path $dir 'QuicNet.exe'; $packed = $uri.AbsolutePath.EndsWith('.zst'); $download = if ($packed) { $exe + '.zst' } else { $exe }; Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $download;" ^
  "  if ($packed) { if (!(Get-Command zstd.exe -ErrorAction SilentlyContinue)) { throw 'Install zstd to open a compressed release.' }; & zstd.exe --quiet --decompress --long=27 -o $exe $download; if ($LASTEXITCODE -ne 0) { throw 'Could not decompress the release.' } };" ^
  "  $sha = [Security.Cryptography.SHA256]::Create(); $file = [IO.File]::OpenRead($exe); try { $digest = [BitConverter]::ToString($sha.ComputeHash($file)).Replace('-', '') } finally { $file.Dispose(); $sha.Dispose() };" ^
  "  if ($digest -ne $env:QUICNET_TEMPORARY_SHA256) { throw 'QuicNet download failed SHA-256 verification.' };" ^
  "  if ((& $exe --version --temporary) -cne 'quicnet-temporary-v1' -or $LASTEXITCODE -ne 0) { throw 'This QuicNet release does not support temporary sessions.' }; & $exe --temporary; $result = $LASTEXITCODE" ^
  "} finally { Remove-Item -LiteralPath $dir -Recurse -Force }; exit $result"
exit /b %errorlevel%
