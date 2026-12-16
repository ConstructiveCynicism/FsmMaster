<#
.SYNOPSIS
Builds FsmMaster for one or more targets, launches each game unattended, and checks that the mod
loads a save, opens its overlay and a graph tab, and takes a screenshot.

.DESCRIPTION
Each run: builds (and deploys, via the project's CopyToModsFolder target) the loader, backs up the
game's save data, starts the game with FSMMASTER_SMOKE=1 in its environment, waits for the mod's
smoke runner (FsmSmokeTest.cs in FsmMaster.Core) to write result.json, then restores the save data
exactly as it was and copies the game's own log next to the result. Install paths come from
LocalBuild.props, the same file the build uses to deploy.

The game only ever *reads* a save during the run, but the backup/restore makes that a guarantee
rather than a promise: every save-data file is compared and put back, and any file the run created
in the save folder is removed.

.PARAMETER Platform
silksong, hk1221, hk1315, hk1432, hk1578, hk1512620, or all.

.PARAMETER Slot
Save slot to load (1-4). The slot must already hold a save on that game version.

.PARAMETER TimeoutSec
How long to wait for the game to produce result.json before killing it.

.PARAMETER NoBuild
Launch what's already deployed instead of building first.

.NOTES
Silksong is developed through BepInEx.Debug's ScriptEngine: Debug builds land in BepInEx/scripts and
are hot-reloaded on a hotkey rather than loaded at startup. For the run, ScriptEngine's LoadOnStart
setting is switched on (and put back afterwards) so the mod comes up without a keypress, and the run
has a second half: once the overlay is up, the mod asks ScriptEngine to reload it in place and the
reloaded instance has to bring the overlay back up on the same room before the game quits. That is
the Awake/OnDestroy symmetry the Silksong loader has to keep, checked in a real game.

.EXAMPLE
.\tools\Invoke-SmokeTest.ps1 -Platform hk1578
.\tools\Invoke-SmokeTest.ps1 -Platform all -Slot 1
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('silksong', 'hk1221', 'hk1315', 'hk1432', 'hk1578', 'hk1512620', 'all')]
    [string[]]$Platform,

    [ValidateRange(1, 4)]
    [int]$Slot = 1,

    [int]$TimeoutSec = 300,

    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

# ---- Install paths, from LocalBuild.props ----
$propsPath = Join-Path $repoRoot 'LocalBuild.props'
if (-not (Test-Path $propsPath)) {
    throw "LocalBuild.props not found at $propsPath - copy LocalBuild.example.props and point it at your installs."
}
[xml]$props = Get-Content $propsPath
$pg = $props.Project.PropertyGroup
function Get-Prop([string]$name) {
    $node = $pg.SelectSingleNode($name)
    if ($null -eq $node) { return '' }
    return [string]$node.InnerText
}

$localLow = Join-Path $env:USERPROFILE 'AppData\LocalLow\Team Cherry'

# One row per target: project to build, install root, executable, save folder(s), game log.
$targets = @{
    silksong  = @{ Project = 'src\FsmMaster.Silksong\FsmMaster.Silksong.csproj'; Root = (Get-Prop 'SilksongFolder'); Exe = 'Hollow Knight Silksong.exe'; Saves = @("$localLow\Hollow Knight Silksong"); Log = 'BepInEx\LogOutput.log' }
    hk1221    = @{ Project = 'src\FsmMaster.HK1221\FsmMaster.HK1221.csproj';     Root = (Get-Prop 'HK1221Folder');   Exe = 'hollow_knight.exe'; Saves = @("$localLow\Hollow Knight"); Log = "$localLow\Hollow Knight\ModLog.txt" }
    hk1315    = @{ Project = 'src\FsmMaster.HK1315\FsmMaster.HK1315.csproj';     Root = (Get-Prop 'HK1315Folder');   Exe = 'hollow_knight.exe'; Saves = @("$localLow\Hollow Knight"); Log = "$localLow\Hollow Knight\ModLog.txt" }
    hk1432    = @{ Project = 'src\FsmMaster.HK1432\FsmMaster.HK1432.csproj';     Root = (Get-Prop 'HK1432Folder');   Exe = 'hollow_knight.exe'; Saves = @("$localLow\Hollow Knight"); Log = "$localLow\Hollow Knight\ModLog.txt" }
    hk1578    = @{ Project = 'src\FsmMaster.HK1578\FsmMaster.HK1578.csproj';     Root = (Get-Prop 'HK1578Folder');   Exe = 'hollow_knight.exe'; Saves = @("$localLow\Hollow Knight"); Log = "$localLow\Hollow Knight\ModLog.txt" }
    hk1512620 = @{ Project = 'src\FsmMaster.HK1512620\FsmMaster.HK1512620.csproj'; Root = (Get-Prop 'HK1512620Folder'); Exe = 'hollow_knight.exe'; Saves = @("$localLow\Hollow Knight"); Log = "$localLow\Hollow Knight\ModLog.txt" }
}

$order = @('silksong', 'hk1221', 'hk1315', 'hk1432', 'hk1578', 'hk1512620')
$selected = if ($Platform -contains 'all') { $order } else { $order | Where-Object { $Platform -contains $_ } }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$resultsRoot = Join-Path $repoRoot "smoke-results\$stamp"
New-Item -ItemType Directory -Force $resultsRoot | Out-Null

# ---- Save-data backup/restore ----
# Everything under the save folder except the game's own logs and crash dumps. Small (tens of MB), and
# restoring the whole set is what lets the guarantee hold without knowing which files a given game
# version or mod touches.
$saveExclude = @('*.log', 'output_log.txt', 'Crashes', 'Unity', 'Old ModLogs', '*.zip')

function Backup-Saves([string[]]$folders, [string]$backupDir) {
    $manifest = @()
    foreach ($folder in $folders) {
        if (-not (Test-Path $folder)) { continue }
        $dest = Join-Path $backupDir (Split-Path -Leaf $folder)
        New-Item -ItemType Directory -Force $dest | Out-Null
        robocopy $folder $dest /E /XF $saveExclude /XD 'Crashes' 'Unity' 'Old ModLogs' /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "Backing up $folder failed (robocopy exit $LASTEXITCODE)." }
        Get-ChildItem $folder -Recurse -File | ForEach-Object { $manifest += $_.FullName }
    }
    return $manifest
}

function Restore-Saves([string[]]$folders, [string]$backupDir, [string[]]$manifest) {
    foreach ($folder in $folders) {
        $src = Join-Path $backupDir (Split-Path -Leaf $folder)
        if (-not (Test-Path $src)) { continue }
        # Put every backed-up file back exactly (timestamps included, so the game's own newest-file
        # logic sees what it saw before).
        robocopy $src $folder /E /IS /IT /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "Restoring $folder failed (robocopy exit $LASTEXITCODE)." }
    }
    # Anything the run created that wasn't there before is removed, logs excepted.
    foreach ($folder in $folders) {
        if (-not (Test-Path $folder)) { continue }
        Get-ChildItem $folder -Recurse -File | Where-Object {
            $file = $_
            ($manifest -notcontains $file.FullName) -and
            -not ($saveExclude | Where-Object { $file.Name -like $_ }) -and
            $file.FullName -notmatch '\\(Crashes|Unity|Old ModLogs)\\'
        } | ForEach-Object {
            Write-Host "  removing file created during the run: $($_.FullName)"
            Remove-Item $_.FullName -Force
        }
    }
}

# ---- One run ----
function Invoke-OneSmokeTest([string]$name) {
    $t = $targets[$name]
    $outDir = Join-Path $resultsRoot $name
    New-Item -ItemType Directory -Force $outDir | Out-Null

    Write-Host ""
    Write-Host "=== $name ===" -ForegroundColor Cyan

    if ([string]::IsNullOrWhiteSpace($t.Root) -or -not (Test-Path $t.Root)) {
        Write-Host "  skipped: no install root for $name in LocalBuild.props (or the folder is missing)." -ForegroundColor Yellow
        return [pscustomobject]@{ platform = $name; ok = $false; stage = 'skipped'; error = 'no install root' }
    }

    $exe = Join-Path $t.Root $t.Exe
    if (-not (Test-Path $exe)) {
        return [pscustomobject]@{ platform = $name; ok = $false; stage = 'skipped'; error = "executable not found: $exe" }
    }

    if (-not $NoBuild) {
        Write-Host "  building $($t.Project) ..."
        & dotnet build (Join-Path $repoRoot $t.Project) -c Debug -v q -nologo
        if ($LASTEXITCODE -ne 0) {
            return [pscustomobject]@{ platform = $name; ok = $false; stage = 'build'; error = "dotnet build exited $LASTEXITCODE" }
        }
    }

    $backupDir = Join-Path $resultsRoot "save-backups\$name"
    Write-Host "  backing up save data to $backupDir"
    $manifest = Backup-Saves $t.Saves $backupDir

    $env:FSMMASTER_SMOKE = '1'
    $env:FSMMASTER_SMOKE_OUT = $outDir
    $env:FSMMASTER_SMOKE_SLOT = "$Slot"
    $env:FSMMASTER_SMOKE_TIMEOUT = "$([math]::Max(30, [int]($TimeoutSec / 2)))"

    # Silksong only: ScriptEngine hot reload. The mod is deployed to BepInEx/scripts (see the
    # Silksong csproj's CopyToPluginsFolder), which ScriptEngine only loads on its hotkey unless
    # LoadOnStart is on - so it is switched on for the run and restored afterwards.
    $scriptEngineCfg = $null
    $scriptEngineCfgBackup = $null
    if ($name -eq 'silksong') {
        $scriptsDir = Join-Path $t.Root 'BepInEx\scripts'
        if ((Test-Path (Join-Path $scriptsDir 'FsmMaster.dll'))) {
            $env:FSMMASTER_SMOKE_RELOAD = '1'
            $scriptEngineCfg = Join-Path $t.Root 'BepInEx\config\com.bepis.bepinex.scriptengine.cfg'
            if (Test-Path $scriptEngineCfg) {
                $scriptEngineCfgBackup = Get-Content $scriptEngineCfg -Raw
                $patched = [regex]::Replace($scriptEngineCfgBackup, '(?m)^LoadOnStart\s*=.*$', 'LoadOnStart = true')
                Set-Content -Path $scriptEngineCfg -Value $patched -Encoding utf8 -NoNewline
                Write-Host "  ScriptEngine LoadOnStart switched on for the run; hot reload will be exercised"
            }
        }
    }

    $resultPath = Join-Path $outDir 'result.json'
    foreach ($stale in @('result.json', 'result-before-reload.json', 'reload.marker')) {
        $p = Join-Path $outDir $stale
        if (Test-Path $p) { Remove-Item $p -Force }
    }

    Write-Host "  launching $exe"
    $proc = $null
    try {
        $proc = Start-Process -FilePath $exe -WorkingDirectory $t.Root -PassThru
        $deadline = (Get-Date).AddSeconds($TimeoutSec)
        while (-not (Test-Path $resultPath) -and -not $proc.HasExited -and (Get-Date) -lt $deadline) {
            Start-Sleep -Seconds 2
        }

        # The runner quits the game itself after writing the result; give it a moment, then insist.
        $exitDeadline = (Get-Date).AddSeconds(20)
        while (-not $proc.HasExited -and (Get-Date) -lt $exitDeadline) { Start-Sleep -Seconds 1 }
        if (-not $proc.HasExited) {
            Write-Host "  game still running after the result (or the timeout) - stopping it."
            Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
            Start-Sleep -Seconds 2
        }
    }
    finally {
        Remove-Item Env:\FSMMASTER_SMOKE, Env:\FSMMASTER_SMOKE_OUT, Env:\FSMMASTER_SMOKE_SLOT, Env:\FSMMASTER_SMOKE_TIMEOUT, Env:\FSMMASTER_SMOKE_RELOAD -ErrorAction SilentlyContinue

        if ($scriptEngineCfg -and $null -ne $scriptEngineCfgBackup) {
            Set-Content -Path $scriptEngineCfg -Value $scriptEngineCfgBackup -Encoding utf8 -NoNewline
            Write-Host "  ScriptEngine config restored"
        }

        # Logs first (restore below would otherwise copy an older ModLog back over the one just written
        # - it's excluded from the restore set, but copy it out before touching anything regardless).
        $logPath = if ([IO.Path]::IsPathRooted($t.Log)) { $t.Log } else { Join-Path $t.Root $t.Log }
        if (Test-Path $logPath) { Copy-Item $logPath (Join-Path $outDir 'game.log') -Force }

        Write-Host "  restoring save data"
        Restore-Saves $t.Saves $backupDir $manifest
    }

    $gameLog = Join-Path $outDir 'game.log'
    if (Test-Path $gameLog) {
        $errorLines = @(Select-String -Path $gameLog -Pattern '\[(Error|Fatal)\s*:|\[ERROR\]|Exception' | Where-Object { $_.Line -match 'FsmMaster' })
        if ($errorLines.Count -gt 0) {
            Write-Host "  $($errorLines.Count) FsmMaster error line(s) in the game log (first few):" -ForegroundColor Yellow
            $errorLines | Select-Object -First 5 | ForEach-Object { Write-Host "    $($_.Line)" }
        }
    }

    if (-not (Test-Path $resultPath)) {
        $half = Join-Path $outDir 'result-before-reload.json'
        $why = if (Test-Path $half) { "the first half passed but no result.json arrived after the hot reload" } else { "no result.json within $TimeoutSec s" }
        return [pscustomobject]@{ platform = $name; ok = $false; stage = 'launch'; error = "$why - see $outDir\game.log" }
    }

    $result = Get-Content $resultPath -Raw | ConvertFrom-Json
    if (-not ($result.PSObject.Properties.Name -contains 'platform')) { $result | Add-Member platform $name }
    return $result
}

# ---- Drive ----
$summary = @()
foreach ($name in $selected) {
    $summary += Invoke-OneSmokeTest $name
}

Write-Host ""
Write-Host "=== Summary ($resultsRoot) ===" -ForegroundColor Cyan
$failed = 0
foreach ($r in $summary) {
    $status = if ($r.ok) { 'PASS' } else { $failed++; 'FAIL' }
    $color = if ($r.ok) { 'Green' } else { 'Red' }
    $reloaded = if ($r.PSObject.Properties.Name -contains 'afterHotReload' -and $r.afterHotReload) { ' (after hot reload)' } else { '' }
    $detail = if ($r.ok) { "scene=$($r.scene) tab=$($r.tabFsm) fsms=$($r.liveFsmCount)/$($r.fsmCount)$reloaded" } else { "$($r.stage): $($r.error)" }
    Write-Host ("  {0,-5} {1,-10} {2}" -f $status, $r.platform, $detail) -ForegroundColor $color
}

exit $failed
