# Publishes a draft release that the GitHub workflow made: downloads its program, checks it, signs its update description
# with the update key (which stays on this machine), uploads that, and publishes the release. Installed helpers then
# update to it by themselves.
#   .\tools\publish-release.ps1 -Tag v0.1.1 -Key C:\callouts-build\work\helper\keys\update-signing.pem [-AllowUnsigned]
# -AllowUnsigned: publish even if the program has no valid Windows signature (only before SignPath is set up).
param([Parameter(Mandatory)] [string] $Tag, [Parameter(Mandatory)] [string] $Key, [switch] $AllowUnsigned)
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $PSScriptRoot
$dir = Join-Path ([IO.Path]::GetTempPath()) ("callouts-helper-" + $Tag)
if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
New-Item -ItemType Directory $dir | Out-Null
Push-Location $here
try {
  gh release download $Tag --pattern CalloutsHelper.exe --dir $dir
  $exe = Join-Path $dir "CalloutsHelper.exe"
  $sig = Get-AuthenticodeSignature $exe
  if ($sig.Status -ne "Valid" -and -not $AllowUnsigned) { throw "The program's Windows signature is $($sig.Status). Not published." }
  "Windows signature: $($sig.Status) $($sig.SignerCertificate.Subject)"
  node tools/sign-release.mjs $dir $Tag.TrimStart("v") $Key
  # (checked by the helper built on this machine, not by the downloaded program)
  $check = Start-Process (Join-Path $here "..\out\CalloutsHelper.exe") -ArgumentList "--verify-release", "`"$dir`"" -Wait -PassThru
  if ($check.ExitCode -ne 0) { throw "The helper does not accept this release (exit $($check.ExitCode))." }
  gh release upload $Tag (Join-Path $dir "CalloutsHelper.json") (Join-Path $dir "CalloutsHelper.json.sig") --clobber
  gh release edit $Tag --draft=false --latest
  # (the site's Helper page shows the newest version, its size and date from this file; it is site data, outside git)
  $site = "C:\callouts\site\data\helper"
  if (Test-Path $site) {
    $o = [ordered]@{ version = $Tag.TrimStart("v"); size = (Get-Item $exe).Length; date = (Get-Date).ToUniversalTime().ToString("yyyy-MM-dd"); url = "https://github.com/estovall/callouts-helper/releases/latest/download/CalloutsHelper.exe" }
    [IO.File]::WriteAllText((Join-Path $site "latest.json"), ($o | ConvertTo-Json -Compress))
  }
  "Published $Tag."
} finally { Pop-Location }
