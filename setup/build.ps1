# Builds dist\VoxDeck-Setup-<version>.exe. Needs only the .NET 10 SDK.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$version = ([xml](Get-Content "$root\VoxDeck.csproj")).Project.PropertyGroup.Version
if (Test-Path "$root\dist\app") { Remove-Item "$root\dist\app" -Recurse }
dotnet publish "$root\VoxDeck.csproj" -c Release --self-contained true -p:DebugType=none -o "$root\dist\app" -v q --nologo
if ($LASTEXITCODE) { throw 'Publish failed' }
dotnet restore "$PSScriptRoot\tools.csproj" -v q
$inno = (dotnet msbuild "$PSScriptRoot\tools.csproj" -t:InnoPath -nologo | Where-Object { $_.Trim() } | Select-Object -Last 1).Trim()
$iscc = Get-ChildItem $inno -Recurse -Filter ISCC.exe | Select-Object -First 1 -ExpandProperty FullName
& $iscc /Qp "/DVersion=$version" "$PSScriptRoot\voxdeck.iss"
if ($LASTEXITCODE) { throw 'Installer build failed' }
Get-Item "$root\dist\VoxDeck-Setup-$version.exe" | Select-Object Name, Length
