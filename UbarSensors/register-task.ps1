# Registers UbarSensors as a logon task that runs with highest privileges,
# so UBAR can show the CPU temperature without itself running as admin.
# Run once from an elevated PowerShell:  .\register-task.ps1 -ExePath <full path to UbarSensors.exe>
# Remove with:  Unregister-ScheduledTask -TaskName 'UBAR Sensors' -Confirm:$false
param([Parameter(Mandatory)][string]$ExePath)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path $ExePath)) { throw "Not found: $ExePath" }
$ExePath = (Resolve-Path $ExePath).Path

$user = "$env:USERDOMAIN\$env:USERNAME"
$action = New-ScheduledTaskAction -Execute $ExePath
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)

Register-ScheduledTask -TaskName 'UBAR Sensors' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName 'UBAR Sensors'
Write-Host "Registered and started 'UBAR Sensors' -> $ExePath"
