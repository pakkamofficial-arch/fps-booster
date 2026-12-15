$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dotnet = if (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe") { "$env:USERPROFILE\.dotnet\dotnet.exe" } else { "dotnet" }
$releaseDir = Join-Path $root "release"
$customerReleaseDir = Join-Path $releaseDir "APZZUltimate"
$artifactsDir = Join-Path $root "artifacts"
$publishAdmin = Join-Path $artifactsDir "publish-admin"

if (Test-Path $artifactsDir) { Remove-Item $artifactsDir -Recurse -Force }
if (Test-Path $customerReleaseDir) { Remove-Item $customerReleaseDir -Recurse -Force }

& $dotnet restore (Join-Path $root "APZZUltimate.sln")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& $dotnet build (Join-Path $root "APZZUltimate.sln") --no-restore -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& $dotnet test (Join-Path $root "APZZUltimate.sln") --no-build -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Publish optimized framework-dependent single-file Customer EXE to release/APZZUltimate/
New-Item -ItemType Directory -Force -Path $customerReleaseDir | Out-Null
& $dotnet publish (Join-Path $root "src\APZZ.Desktop\APZZ.Desktop.csproj") `
    -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $customerReleaseDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Remove any stray PDBs if generated
Get-ChildItem $customerReleaseDir -Filter "*.pdb" | Remove-Item -Force -ErrorAction SilentlyContinue

# Copy canonical release docs into release/APZZUltimate/
$releaseDocsDir = Join-Path $PSScriptRoot "release-docs"
foreach ($doc in @("README.txt", "LICENSE.txt", "ReleaseNotes.txt")) {
    $srcDoc = Join-Path $releaseDocsDir $doc
    if (Test-Path $srcDoc) {
        Copy-Item $srcDoc (Join-Path $customerReleaseDir $doc) -Force
    }
    $strayDoc = Join-Path $releaseDir $doc
    if (Test-Path $strayDoc) {
        Remove-Item $strayDoc -Force
    }
}

# Publish isolated Admin Authority Console EXE (framework-dependent single-file)
& $dotnet publish (Join-Path $root "src\APZZ.AdminConsole\APZZ.AdminConsole.csproj") `
    -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $publishAdmin
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$adminReleaseDir = Join-Path $releaseDir "AdminConsole"
New-Item -ItemType Directory -Force -Path $adminReleaseDir | Out-Null
Copy-Item (Join-Path $publishAdmin "APZZAdminConsole.exe") (Join-Path $adminReleaseDir "APZZAdminConsole.exe") -Force
try {
    Copy-Item (Join-Path $publishAdmin "APZZAdminConsole.exe") (Join-Path $releaseDir "APZZAdminConsole.exe") -Force -ErrorAction Stop
}
catch {
    Write-Warning "Could not overwrite release\APZZAdminConsole.exe because another process is currently holding it open. Updated binary written to $adminReleaseDir\APZZAdminConsole.exe."
}

# Clean temporary publish staging artifacts
if (Test-Path $artifactsDir) { Remove-Item $artifactsDir -Recurse -Force }

# Compile Inno Setup 6 bootstrap installer (< 20 MB)
$isccCandidates = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($iscc) {
    & $iscc (Join-Path $PSScriptRoot "APZZUltimate.iss")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
