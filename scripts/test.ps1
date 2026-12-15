$ErrorActionPreference = "Stop"
$dotnet = if (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe") { "$env:USERPROFILE\.dotnet\dotnet.exe" } else { "dotnet" }
& $dotnet test "$PSScriptRoot\..\APZZUltimate.sln" -c Release
