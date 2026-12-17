# The AK-19's part of rebuild_pack.ps1 (which calls this, then builds the mod). The editor must be closed. Steps: exports
# (model, parts, grip pose, container, icon framing) -> Unity import -> hide flags -> item data.
param([Parameter(Mandatory = $true)][string]$Guid)
$ErrorActionPreference = "Stop"
$sdk   = Split-Path (Split-Path $PSScriptRoot)
$tools = $PSScriptRoot
$py    = $(if ($env:RECON_PYTHON) { $env:RECON_PYTHON } else { "python" })
$name  = "weapon_ak19_545x39"
$work  = Join-Path $sdk "PortWork\$name"
$tpl   = Join-Path $sdk "PortWork\templates"          # alpha exports: ak74n_model, ak74n_container, ak74n_event_data, part_*
$dump  = Join-Path $tpl "ak19_tris_tex.json"         # split, unwrapped and baked: ak19_split.json, ak19_bake_textures.py (Blender), ak19_pack_textures.py
function Step($t) { Write-Host "==== $t" }
function Py { & $py -I @args; if ($LASTEXITCODE) { throw "python failed: $args" } }

Step "model export"
Py "$tools\ak19_build_export.py" "$tpl\ak74n_model" $dump "$tpl\ak19_model" "${name}_wo_launcher" "$tools\ak19_map.json"
Step "part exports"
Py "$tools\ak19_build_parts.py" $tpl $dump $work $guid
Step "left-hand grip on the AK-19 handguard"
Py "$tools\fit_grip_pose.py" "$work\parts\handguard_ak19_izhmash_ak19_std" "0.0001,-0.4895,0.0124" 0.022
Step "container and the other exports"
Py "$tools\ak19_prepare_exports.py" $work "$tpl\ak19_model" "$tpl\ak74n_container" "$tpl\ak74n_event_data" $guid $name
Step "icon framing"
$slots = @{ mz = "0.0003,-0.8694,-0.0005"; st = "0.0001,-0.2308,-0.0186"; mag = "-0.0001,-0.4402,-0.0241"; pg = "0,-0.3038,-0.0355"; dc = "0.0001,-0.4710,0.0394"; hg = "0.0001,-0.4895,0.0124" }
$parts19 = @{ mz = "muzzle_ak19_izhmash_std_556x45"; st = "stock_ak19_izhmash_ak19_std"; mag = "mag_ak19_izhmash_std_556x45_30"; pg = "pistolgrip_ak19_izhmash_ak19_std"; dc = "reciever_ak19_izhmash_ak19_std"; hg = "handguard_ak19_izhmash_ak19_std" }
$bj = "$work\assembled_bounds.json"
Py "$tools\assembled_bounds.py" $bj source "$tpl\ak74n_model" @($slots.Keys | ForEach-Object { "$($slots[$_])=$tpl\part_$_" })
Py "$tools\assembled_bounds.py" $bj new "$work\model" @($slots.Keys | ForEach-Object { "$($slots[$_])=$work\parts\$($parts19[$_])" }) "0.0,-0.2470,0.0434=$work\parts\sight_rear_ak19_izhmash_ak19_std"
Py "$tools\fit_weapon_icon.py" "$work\container" $bj

Step "Unity import"
$list = "$work\import_all.txt"
@("$work\model|Assets") + (Get-Content "$work\import_parts.txt") + @("$work\container|Assets") | ForEach-Object { $_ -replace '\\', '/' } | Set-Content -Encoding ascii $list
& "$tools\run_unity_step.ps1" r1_import '-executeMethod' 'Reconstruction.EditorTools.BundleImporterWindow.BatchBuild' '-bundleExportList' $list | Select-Object -Last 1 | ForEach-Object { $_; if ($_ -ne "exit code: 0") { throw "import failed" } }
Py "$tools\fix_prefab_hideflags.py" "$sdk\Assets\Content\mods\$guid\items" "$sdk\Assets\Content\port\$name" --apply | Out-Null

Step "item data"
Py "$tools\ak19_items.py" "$sdk\Mods\$guid\Workspace" $guid
