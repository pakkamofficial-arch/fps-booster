$ErrorActionPreference = "Stop"
$dotnet = if (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe") { "$env:USERPROFILE\.dotnet\dotnet.exe" } else { "dotnet" }
& $dotnet run --project "$PSScriptRoot\..\src\APZZ.Desktop\APZZ.Desktop.csproj" -c Release
