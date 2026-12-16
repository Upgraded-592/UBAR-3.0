# Builds Installer\bin\Release\UBAR-Setup.msi and Installer\Bundle\bin\Release\UBAR-Setup.exe
# (the .exe also installs the PawnIO driver; use it for new PCs).
#   .\Installer\build-msi.ps1 [-Version 3.0.1]
# Publishes UBAR and UbarSensors self-contained (no .NET or Windows App SDK install needed on the target PC),
# then packs them with WiX v5. Everything it writes stays under Installer\obj and Installer\bin.
param([string]$Version = '3.0.0')
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot
$pub = Join-Path $PSScriptRoot 'obj\publish'
if (Test-Path $pub) { Remove-Item $pub -Recurse -Force } # our own previous output only

dotnet publish "$root\Ubar 3.0\Ubar 3.0.csproj" -c Release -r win-x64 -p:Platform=x64 --self-contained `
    -p:WindowsAppSDKSelfContained=true -p:PublishTrimmed=false -p:PublishReadyToRun=false -o "$pub\app" -nologo -v q
if ($LASTEXITCODE) { throw "UBAR publish failed ($LASTEXITCODE)" }

dotnet publish "$root\UbarSensors\UbarSensors.csproj" -c Release -r win-x64 --self-contained -o "$pub\sensors" -nologo -v q
if ($LASTEXITCODE) { throw "UbarSensors publish failed ($LASTEXITCODE)" }

# schtasks /XML wants UTF-16.
[IO.File]::WriteAllText("$pub\UbarSensorsTask.xml", [IO.File]::ReadAllText("$PSScriptRoot\UbarSensorsTask.xml"), [Text.Encoding]::Unicode)

# The bundle builds the MSI through its project reference.
dotnet build "$PSScriptRoot\Bundle\UbarBundle.wixproj" -c Release "-p:PublishRoot=$pub" "-p:ProductVersion=$Version" -nologo -v q
if ($LASTEXITCODE) { throw "Installer build failed ($LASTEXITCODE)" }

Get-Item "$PSScriptRoot\bin\Release\UBAR-Setup.msi", "$PSScriptRoot\Bundle\bin\Release\UBAR-Setup.exe" |
    Select-Object FullName, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
