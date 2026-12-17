# Rebuild a gun pack (kalash_pack.json) end to end: exports -> Unity import -> item data -> Build Mod -> animations -> zip
# -> server. The editor must be closed. The AK-19 comes first (rebuild_ak19.ps1): the others use its animator controller and plan.
param([string]$Pack = "kalash_pack.json", [string]$Version = "", [switch]$NoInstall)
$ErrorActionPreference = "Stop"
$tools = $PSScriptRoot; $sdk = Split-Path (Split-Path $tools)
$py = $(if ($env:RECON_PYTHON) { $env:RECON_PYTHON } else { "python" })
$alpha = $(if ($env:RECON_ALPHA) { $env:RECON_ALPHA } else { throw "set RECON_ALPHA to the folder with Escape from Tarkov Alpha_Data" })
$sa = "$alpha\Escape from Tarkov Alpha_Data\StreamingAssets\Windows"
$cfg = [IO.File]::ReadAllText("$tools\$Pack") | ConvertFrom-Json; $guid = $cfg.guid
$guns = @($cfg.guns.PSObject.Properties | ForEach-Object { $_.Value.name })
function Py { & $py -X utf8 -I @args; if ($LASTEXITCODE) { throw "python failed: $args" } }
function Unity($log) { $o = & "$tools\run_unity_step.ps1" $log @args; $o | Select-Object -Last 1; if ($o[-1] -ne "exit code: 0") { $o; throw "$log failed" } }

if (-not (Test-Path "$sdk\Mods\$guid")) {
    New-Item -ItemType Directory -Force "$sdk\Mods\$guid", "$sdk\Assets\Content\mods\$guid\items", "$sdk\Assets\Content\mods\$guid\icons\items" | Out-Null
    Copy-Item -Recurse "$sdk\VanillaData" "$sdk\Mods\$guid\Workspace"; Copy-Item -Recurse "$sdk\VanillaData" "$sdk\Mods\$guid\Base"
    $m = [ordered]@{ guid = $guid; name = $cfg.mod.name; version = "1.0.0"; author = $cfg.mod.author; description = $cfg.mod.description; side = "both"; required = $true; restart = $false; apiVersion = 2; loadOrder = 10; dependencies = @() }
    [IO.File]::WriteAllText("$sdk\Mods\$guid\mod.json", ($m | ConvertTo-Json), (New-Object Text.UTF8Encoding $false))
}
if ($Version) { $mj = "$sdk\Mods\$guid\mod.json"; [IO.File]::WriteAllText($mj, ([IO.File]::ReadAllText($mj) -replace '"version":\s*"[^"]*"', ('"version": "' + $Version + '"')), (New-Object Text.UTF8Encoding $false)) }
& "$tools\rebuild_ak19.ps1" -Guid $guid
Py "$tools\gun_port.py" "$tools\$Pack" exports
$list = "$sdk\PortWork\_import_pack.txt"; $guns | ForEach-Object { Get-Content "$sdk\PortWork\$_\import_all.txt" } | Set-Content -Encoding ascii $list
Unity p1_import '-executeMethod' 'Reconstruction.EditorTools.BundleImporterWindow.BatchBuild' '-bundleExportList' $list
foreach ($n in $guns) { Py "$tools\fix_prefab_hideflags.py" "$sdk\Assets\Content\mods\$guid\items" "$sdk\Assets\Content\port\$n" --apply | Out-Null }
Py "$tools\gun_items.py" "$sdk\Mods" "$tools\$Pack"
Unity p2_build '-executeMethod' 'Reconstruction.EditorTools.WeaponPortTool.BuildModBatch' '-guid' $guid
foreach ($n in @("weapon_ak19_545x39") + $guns) {
    $b = "$sdk\Build\Mods\$guid\client\bundles\assets\content\mods\$guid\items\${n}_container.bundle"
    if (-not (Test-Path $b)) { throw "no bundle $b" }
    Py "$tools\with_alpha_deps.py" $sa "$tools\anim_transplant.py" $b "$sdk\PortWork\$n\plan.json" | Select-Object -Last 1
    Move-Item -Force "$b.placeholders" "$sdk\PortWork\$n\"
    Py "$tools\anim_tune.py" apply $b "$sdk\PortWork\$n\plan.json" "$sdk\Assets\Content\port\$n\$n.tuning.json"
    if (Test-Path "$b.nooffsets") { Move-Item -Force "$b.nooffsets" "$sdk\PortWork\$n\" }
}
Unity p3_zip '-executeMethod' 'Reconstruction.EditorTools.WeaponPortTool.ZipModBatch' '-guid' $guid
if ($NoInstall) { return }
& robocopy "$sdk\Build\Mods\$guid" "$alpha\Escape from Tarkov Alpha Server\Mods\$guid" /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "install failed" }
"installed $guid"; exit 0
