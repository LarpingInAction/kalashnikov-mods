# One Unity batch step on the Recon SDK project, with the OpenSSL SHA workaround Unity 5.3 needs on this PC.
# Usage: run_unity_step.ps1 <log name> <-executeMethod and its args...>
param([Parameter(Mandatory = $true)][string]$LogName, [Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest)
$ErrorActionPreference = "Stop"
$sdk = Split-Path (Split-Path $PSScriptRoot)
# Unity 5.3's Mono cannot start its C# compiler from a path with an apostrophe
$unity = $(if ($env:RECON_UNITY) { $env:RECON_UNITY } else { throw "set RECON_UNITY to the Unity.exe of 5.3.6p6" })
$logs = Join-Path $sdk "PortWork\_logs"
New-Item -ItemType Directory -Force $logs | Out-Null
$log = Join-Path $logs "$LogName.log"
if (Get-Process Unity -ErrorAction SilentlyContinue) { throw "Unity is running; close the editor first" }
$env:OPENSSL_ia32cap = ":~0x20000000"
# -buildTarget win64: a fresh Library defaults to the Web Player, whose compiler profile cannot load the SDK's NLog.dll
$argList = @("-batchmode", "-quit", "-force-d3d9", "-buildTarget", "win64", "-projectPath", "`"$sdk`"", "-logFile", "`"$log`"") + ($Rest | ForEach-Object { if ($_ -match '\s') { "`"$_`"" } else { $_ } })
$p = Start-Process -FilePath $unity -ArgumentList $argList -Wait -PassThru
Select-String -Path $log -Pattern "\[WeaponPort\]|\[BundleImporter\]|error CS|Exception|Aborting batchmode|Crash" | Select-Object -First 40 | ForEach-Object { $_.Line }
"exit code: $($p.ExitCode)"
