param(
    [string]$ServerUrl = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PackageDir = Join-Path $RepoRoot "release\Customer"
$RarPath = Join-Path $RepoRoot "release\APZZUltimate.rar"
$RarExe = "C:\Program Files\WinRAR\rar.exe"

if (-not (Test-Path $PackageDir)) {
    throw "Customer package directory does not exist: $PackageDir"
}

if (-not [string]::IsNullOrWhiteSpace($ServerUrl)) {
    $ConfigPath = Join-Path $PackageDir "apzz-client.json"
    @{
        LicensingApiBaseUrl = $ServerUrl.Trim().TrimEnd('/')
        OfflineGraceHours = 72
    } | ConvertTo-Json | Set-Content -Path $ConfigPath -Encoding UTF8
    Write-Host "Updated apzz-client.json -> $($ServerUrl.Trim().TrimEnd('/'))"
}

# Remove any disallowed development/debug/database artifacts at package root
Get-ChildItem -Path $PackageDir -Include *.pdb,*.xml,*.db,*.db-wal,*.db-shm,*AdminConsole*,*private*,*.rar -File -ErrorAction SilentlyContinue | Remove-Item -Force

if (Test-Path $RarPath) {
    Remove-Item $RarPath -Force
}

if (-not (Test-Path $RarExe)) {
    throw "WinRAR CLI not found at $RarExe"
}

$AllowedFiles = @(
    (Join-Path $PackageDir "APZZUltimate.exe"),
    (Join-Path $PackageDir "apzz-client.json"),
    (Join-Path $PackageDir "trusted-authority.pub.pem"),
    (Join-Path $PackageDir "README.txt")
)
foreach ($f in $AllowedFiles) {
    if (-not (Test-Path $f)) {
        throw "Required customer package file missing: $f"
    }
}

& $RarExe a -ep1 -m5 -s $RarPath @AllowedFiles
if ($LASTEXITCODE -ne 0) {
    throw "WinRAR failed with exit code $LASTEXITCODE"
}

$Info = Get-Item $RarPath
Write-Host "Created lightweight portable RAR: $($Info.FullName) ($([Math]::Round($Info.Length / 1MB, 2)) MB / $($Info.Length) bytes)"
