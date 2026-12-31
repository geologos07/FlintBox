# SPDX-License-Identifier: MPL-2.0
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet build FlintBox.slnx -c Release
    if ($LASTEXITCODE) { throw 'Build failed' }
    dotnet run --project tests -c Release --no-build
    if ($LASTEXITCODE) { throw 'Offline tests failed' }
    dotnet publish src/FlintBox.csproj -c Release --no-build --no-restore --self-contained false -p:CopyOutputSymbolsToPublishDirectory=false -o releases/win-x64
    if ($LASTEXITCODE) { throw 'Publish failed' }
} finally { Pop-Location }
