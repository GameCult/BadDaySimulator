[CmdletBinding()]
param(
    [string]$OutDir = "",
    [switch]$Zip,
    [string]$GodotExe = "",
    [string]$LodurRoot = "",
    [string]$YmirRoot = "",
    [string]$CultLibRoot = "",
    [string]$ThingRoot = "",
    [string]$ThingHarfbuzzDir = ""
)

$ErrorActionPreference = "Stop"

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$ClientDir = Join-Path $RepoRoot "client"
$ParentDir = Split-Path $RepoRoot -Parent

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $ParentDir "BadDaySimulator-win64-export"
}

$OutDirFull = [System.IO.Path]::GetFullPath($OutDir).TrimEnd('\', '/')
$RepoRootFull = [System.IO.Path]::GetFullPath($RepoRoot).TrimEnd('\', '/')

if ($OutDirFull.Equals($RepoRootFull, [System.StringComparison]::OrdinalIgnoreCase) -or
    $OutDirFull.StartsWith($RepoRootFull + [System.IO.Path]::DirectorySeparatorChar, [System.StringComparison]::OrdinalIgnoreCase) -or
    $OutDirFull.StartsWith($RepoRootFull + '/', [System.StringComparison]::OrdinalIgnoreCase)) {
    $rel = $OutDirFull.Substring($RepoRootFull.Length).TrimStart('\', '/')
    $firstSeg = ($rel -split '[\\/]', 2)[0]
    if ($firstSeg -notin @("dist", "export")) {
        throw "Refusing in-tree -OutDir '$OutDirFull': must be out-of-tree or under dist/ or export/."
    }
}

function Resolve-GodotExe([string]$Explicit) {
    if (-not [string]::IsNullOrWhiteSpace($Explicit)) {
        if (-not (Test-Path $Explicit)) { throw "Godot executable not found: $Explicit" }
        return (Resolve-Path $Explicit).Path
    }
    if (-not [string]::IsNullOrWhiteSpace($env:GODOT_EXE) -and (Test-Path $env:GODOT_EXE)) {
        return (Resolve-Path $env:GODOT_EXE).Path
    }
    $defaultGodot = "F:\Applications\Godot_v4.7.2-stable_mono_win64\Godot_v4.7.2-stable_mono_win64_console.exe"
    if (Test-Path $defaultGodot) { return $defaultGodot }
    foreach ($candidate in @("Godot_v4.7.2-stable_mono_win64_console.exe", "godot")) {
        $cmd = Get-Command $candidate -ErrorAction SilentlyContinue
        if ($cmd) { return $cmd.Source }
    }
    throw "Godot 4.7.2 mono console executable not found. Pass -GodotExe or set GODOT_EXE."
}

$GodotPath = Resolve-GodotExe $GodotExe

$TemplateDir = Join-Path $env:APPDATA "Godot\export_templates\4.7.2.stable.mono"
if (-not (Test-Path (Join-Path $TemplateDir "windows_release_x86_64.exe"))) {
    throw "Godot 4.7.2.stable.mono Windows release export template not found at: $TemplateDir"
}

function Resolve-DepRoot([string]$Explicit, [string]$EnvValue, [string]$DefaultSibling) {
    if (-not [string]::IsNullOrWhiteSpace($Explicit)) { return $Explicit }
    if (-not [string]::IsNullOrWhiteSpace($EnvValue)) { return $EnvValue }
    return (Join-Path $ParentDir $DefaultSibling)
}

$env:LODUR_ROOT = Resolve-DepRoot $LodurRoot $env:LODUR_ROOT "Lodur"
$env:YMIR_ROOT = Resolve-DepRoot $YmirRoot $env:YMIR_ROOT "Ymir"
$resolvedCultLib = Resolve-DepRoot $CultLibRoot $(if ($env:CultLibRoot) { $env:CultLibRoot } else { $env:CULTLIB_ROOT }) "CultLib"
$env:CULTLIB_ROOT = $resolvedCultLib
$env:CultLibRoot = $resolvedCultLib
$env:THING_ROOT = Resolve-DepRoot $ThingRoot $env:THING_ROOT "Thing"
if (-not [string]::IsNullOrWhiteSpace($ThingHarfbuzzDir)) {
    $env:THING_HARFBUZZ_DIR = $ThingHarfbuzzDir
}

$env:YmirNativeConfiguration = "Release"
$env:MSBUILDDISABLENODEREUSE = "1"
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = "1"
$env:UseSharedCompilation = "false"

function Invoke-GodotWithRetry([string]$Exe, [string[]]$GodotArgs) {
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        & $Exe @GodotArgs
        $code = $LASTEXITCODE
        if ($code -eq 0) { return }
        if ($code -eq -1073741819 -and $attempt -eq 1) {
            Write-Warning "Godot exited with -1073741819 (0xC0000005); retrying once..."
            Start-Sleep -Milliseconds 500
            continue
        }
        throw "Godot exited with code $code for args: $($GodotArgs -join ' ')"
    }
}

$SlnPath = Join-Path $ClientDir "BadDay.Client.sln"
$CreatedSln = $false

try {
    if (-not (Test-Path $SlnPath)) {
        & dotnet new sln --format sln -n BadDay.Client -o $ClientDir | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "dotnet new sln failed with exit code $LASTEXITCODE" }
        & dotnet sln $SlnPath add (Join-Path $ClientDir "BadDay.Client.csproj") | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "dotnet sln add failed with exit code $LASTEXITCODE" }
        $CreatedSln = $true
    }

    if (-not (Test-Path (Join-Path $ClientDir ".godot"))) {
        Write-Host "Running Godot --import to populate client/.godot..."
        Invoke-GodotWithRetry $GodotPath @("--headless", "--audio-driver", "Dummy", "--path", $ClientDir, "--import", "--quit")
    }

    New-Item -ItemType Directory -Force -Path $OutDirFull | Out-Null
    foreach ($stale in @("BadDaySimulator.exe", "BadDaySimulator.pck", "BadDaySimulator.console.exe", "FELLA_ATTRIBUTION.md", "data_BadDay.Client_windows_x86_64")) {
        $p = Join-Path $OutDirFull $stale
        if (Test-Path $p) { Remove-Item -Recurse -Force $p }
    }

    $ExePath = Join-Path $OutDirFull "BadDaySimulator.exe"
    Write-Host "Exporting Windows Desktop Release -> $ExePath"
    Invoke-GodotWithRetry $GodotPath @("--headless", "--audio-driver", "Dummy", "--path", $ClientDir, "--export-release", "Windows Desktop", $ExePath)
}
finally {
    if ($CreatedSln -and (Test-Path $SlnPath)) {
        Remove-Item -Force $SlnPath
    }
}

# Remove any leaked PDBs
Get-ChildItem -Path $OutDirFull -Recurse -Filter "*.pdb" | Remove-Item -Force

$AttributionSrc = Join-Path $ClientDir "fella\ATTRIBUTION.md"
if (-not (Test-Path $AttributionSrc)) { throw "Missing attribution file: $AttributionSrc" }
Copy-Item -Force $AttributionSrc (Join-Path $OutDirFull "FELLA_ATTRIBUTION.md")

# Verify layout and sizes
$leakedPdbs = @(Get-ChildItem -Path $OutDirFull -Recurse -Filter "*.pdb")
if ($leakedPdbs.Count -gt 0) {
    throw "Leaked PDB files found in export: $($leakedPdbs.FullName -join ', ')"
}

foreach ($forbiddenRootDll in @("ymir_box3d.dll", "thing_ffi.dll")) {
    if (Test-Path (Join-Path $OutDirFull $forbiddenRootDll)) {
        throw "Duplicate native DLL found at staging root: $forbiddenRootDll"
    }
}

$DataDir = Join-Path $OutDirFull "data_BadDay.Client_windows_x86_64"
$RequiredFiles = @(
    (Join-Path $OutDirFull "BadDaySimulator.exe"),
    (Join-Path $OutDirFull "BadDaySimulator.pck"),
    (Join-Path $OutDirFull "FELLA_ATTRIBUTION.md"),
    (Join-Path $DataDir "BadDay.Client.dll"),
    (Join-Path $DataDir "ymir_box3d.dll"),
    (Join-Path $DataDir "thing_ffi.dll"),
    (Join-Path $DataDir "fonts\UbuntuSans[wdth,wght].ttf"),
    (Join-Path $DataDir "fonts\UbuntuSansMono.ttf")
)
foreach ($req in $RequiredFiles) {
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Missing required export artifact: $req"
    }
}

$ymirSize = (Get-Item -LiteralPath (Join-Path $DataDir "ymir_box3d.dll")).Length
if ($ymirSize -lt 409600 -or $ymirSize -gt 2097152) {
    throw "ymir_box3d.dll size $ymirSize bytes outside Release guard [409600..2097152]"
}

$thingSize = (Get-Item -LiteralPath (Join-Path $DataDir "thing_ffi.dll")).Length
if ($thingSize -lt 1048576 -or $thingSize -gt 26214400) {
    throw "thing_ffi.dll size $thingSize bytes outside expected guard [1048576..26214400]"
}

Write-Host "EXPORT VERIFIED: $OutDirFull (ymir_box3d.dll=$ymirSize B, thing_ffi.dll=$thingSize B)"

if ($Zip) {
    $ZipPath = "$OutDirFull.zip"
    if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
    Compress-Archive -Path (Join-Path $OutDirFull "*") -DestinationPath $ZipPath -Force
    $hash = (Get-FileHash -Algorithm SHA256 $ZipPath).Hash.ToLowerInvariant()
    $sumsPath = Join-Path (Split-Path $OutDirFull -Parent) "SHA256SUMS.txt"
    $zipName = Split-Path $ZipPath -Leaf
    [System.IO.File]::WriteAllText($sumsPath, "$hash  $zipName`n", [System.Text.UTF8Encoding]::new($false))
    Write-Host "ZIP WRITTEN: $ZipPath (sha256=$hash)"
}
