$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
dotnet restore CleanupAgent.sln --ignore-failed-sources
if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
dotnet build CleanupAgent.sln -c Release --no-restore
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
dotnet publish src/Cleanup.Desktop/Cleanup.Desktop.csproj -c Release -r win-x64 --self-contained false -o artifacts/CleanupAgent --ignore-failed-sources
if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
Copy-Item -LiteralPath README.md -Destination artifacts/CleanupAgent/README.md -Force
Compress-Archive -Path artifacts/CleanupAgent/* -DestinationPath artifacts/CleanupAgent-win-x64.zip -Force
Write-Host 'Ready: artifacts/CleanupAgent/CleanupAgent.exe'
