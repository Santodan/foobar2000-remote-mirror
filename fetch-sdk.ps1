$ErrorActionPreference = 'Stop'
$sdkUrl = 'https://www.foobar2000.org/downloads/SDK-2024-12-03.7z'
$expectedHash = 'D1F8BFA5250A1BC33EEFD583991C1149F174ADB8FBB3CF2ADE62DAEBC328DF14'
$vendor = Join-Path $PSScriptRoot 'vendor'
$archive = Join-Path $vendor 'sdk.7z'
New-Item -ItemType Directory -Force -Path $vendor | Out-Null
if (!(Test-Path -LiteralPath $archive)) {
    Invoke-WebRequest -Uri $sdkUrl -OutFile $archive -UseBasicParsing
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $expectedHash) {
    throw 'The downloaded SDK archive does not match the pinned SHA256. Extraction was cancelled.'
}
& tar -xf $archive -C $vendor
if ($LASTEXITCODE) { throw 'SDK extraction failed. Use a Windows tar version with 7z support.' }
if (!(Test-Path -LiteralPath (Join-Path $vendor 'foobar2000\SDK\foobar2000.h'))) {
    throw 'The extracted SDK does not contain the expected headers.'
}
Write-Output 'Official foobar2000 SDK 2024-12-03 is ready under vendor/.'
