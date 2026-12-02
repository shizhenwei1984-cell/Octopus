# Signs Windows binaries or the installer with Authenticode and verifies the signatures.
# The certificate password is read from WINDOWS_CERTIFICATE_PASSWORD so it is not embedded in the workflow definition or logs; signtool itself requires it as a process argument.
[CmdletBinding()]
param(
    [string]$SourceDir,
    [string]$Installer,
    [Parameter(Mandatory = $true)][string]$CertificatePath,
    [string]$TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $CertificatePath)) {
    throw "Authenticode certificate not found: $CertificatePath"
}
if ([string]::IsNullOrWhiteSpace($env:WINDOWS_CERTIFICATE_PASSWORD)) {
    throw 'WINDOWS_CERTIFICATE_PASSWORD is required for Authenticode signing.'
}

$kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
$signtool = Get-ChildItem -LiteralPath $kitsRoot -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
    Sort-Object FullName -Descending |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $signtool) {
    throw "signtool.exe was not found under $kitsRoot"
}

$targets = @()
if ($SourceDir) {
    if (-not (Test-Path -LiteralPath $SourceDir)) { throw "SourceDir not found: $SourceDir" }
    $targets += Get-ChildItem -LiteralPath $SourceDir -Recurse -File |
        Where-Object { $_.Extension -in '.exe', '.dll' } |
        Select-Object -ExpandProperty FullName
}
if ($Installer) {
    if (-not (Test-Path -LiteralPath $Installer)) { throw "Installer not found: $Installer" }
    $targets += (Resolve-Path -LiteralPath $Installer).Path
}
$targets = $targets | Sort-Object -Unique
if ($targets.Count -eq 0) { throw 'No Windows binaries or installer were found to sign.' }

foreach ($target in $targets) {
    & $signtool sign /fd SHA256 /td SHA256 /tr $TimestampUrl /f $CertificatePath /p $env:WINDOWS_CERTIFICATE_PASSWORD /v $target | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "signtool sign failed for $target with exit code $LASTEXITCODE" }
    & $signtool verify /pa /v $target | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "signtool verify failed for $target with exit code $LASTEXITCODE" }
    Write-Host "signed and verified: $target"
}
