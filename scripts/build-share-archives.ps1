# Builds the 3.0 share set: one ZIP for the Dalamud plugin, one for the Blender add-on and one for
# each image editor tool. The ZIPs go to dist\share (or -OutputPath) and are not committed.
#Requires -Version 7.2
[CmdletBinding()]
param(
    [string]$OutputPath = ''
)

$ErrorActionPreference = 'Stop'

$scriptRoot = if ($PSScriptRoot) {
    $PSScriptRoot
} else {
    Split-Path -Parent $MyInvocation.MyCommand.Definition
}
$repoRoot = (Resolve-Path (Join-Path $scriptRoot '..')).Path
$distRoot = Join-Path $repoRoot 'dist'
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $distRoot 'share'
}
New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
$shareRoot = (Resolve-Path -LiteralPath $OutputPath).Path
$stagingRoot = Join-Path $distRoot 'share-staging'

function Invoke-Checked {
    param(
        [string]$FilePath,
        [string[]]$ArgumentList
    )

    & $FilePath @ArgumentList
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code $LASTEXITCODE`: $FilePath $($ArgumentList -join ' ')"
    }
}

# Copies a file or folder to a new destination, then drops any Python bytecode cache from the copy.
function Copy-Component {
    param([string]$Source, [string]$Destination)

    New-Item -ItemType Directory -Path (Split-Path -Parent $Destination) -Force | Out-Null
    Copy-Item -LiteralPath $Source -Destination $Destination -Recurse
    if (Test-Path -LiteralPath $Destination -PathType Container) {
        Get-ChildItem -LiteralPath $Destination -Recurse -Directory -Filter '__pycache__' |
            Remove-Item -Recurse -Force
    }
}

function New-ZipFromFolder {
    param([string]$FolderPath, [string]$ZipPath)

    if (Test-Path -LiteralPath $ZipPath) {
        Remove-Item -LiteralPath $ZipPath -Force
    }
    Compress-Archive -Path (Join-Path $FolderPath '*') -DestinationPath $ZipPath
    Write-Host "Created $ZipPath"
}

function Get-CsprojValue {
    param([string]$ProjectPath, [string]$Name)

    $match = Select-String -LiteralPath $ProjectPath -Pattern "<$Name>([^<]+)</$Name>" | Select-Object -First 1
    if ($null -eq $match) {
        throw "No <$Name> found in $ProjectPath"
    }
    return $match.Matches[0].Groups[1].Value.Trim()
}

$pluginProject = Join-Path $repoRoot 'Dalamud-Plugin\InstantEdit.csproj'
$pluginVersion = Get-CsprojValue $pluginProject 'Version'
$addonManifest = Join-Path $repoRoot 'Blender-Addon\blender_manifest.toml'
$addonVersion = [regex]::Match([System.IO.File]::ReadAllText($addonManifest), '(?m)^version\s*=\s*"([^"]+)"').Groups[1].Value
$painterVersion = [regex]::Match([System.IO.File]::ReadAllText((Join-Path $repoRoot 'Tools\SubstancePainter\xiv_instant_edit\__init__.py')), '(?m)^PLUGIN_VERSION\s*=\s*"([^"]+)"').Groups[1].Value
Write-Host "Building share set: plugin $pluginVersion, Blender add-on $addonVersion, Painter plugin $painterVersion."

# 1. Dalamud plugin. Built into dist\plugin-build, not Dalamud-Plugin\bin\Release, because that folder
# is a Dalamud dev-plugin location with automatic reloading.
$pluginBuildOutput = (Join-Path $distRoot 'plugin-build') + '/'
$pluginPackage = Join-Path $distRoot 'InstantEdit\latest.zip'
if (Test-Path -LiteralPath $pluginBuildOutput) {
    Remove-Item -LiteralPath $pluginBuildOutput -Recurse -Force
}
# Removed first, so a failed build cannot pass with an old package.
if (Test-Path -LiteralPath $pluginPackage) {
    Remove-Item -LiteralPath $pluginPackage -Force
}
Invoke-Checked 'dotnet' @('build', $pluginProject, '-c', 'Release', "-p:OutputPath=$pluginBuildOutput")
if (-not (Test-Path -LiteralPath $pluginPackage -PathType Leaf)) {
    throw "Dalamud package not found after the build: $pluginPackage"
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($pluginPackage)
try {
    $entryNames = @($archive.Entries | ForEach-Object FullName)
} finally {
    $archive.Dispose()
}
foreach ($required in @('InstantEdit.dll', 'InstantEdit.json', 'InstantEdit.deps.json', 'Penumbra.Api.dll', 'NVorbis.dll')) {
    if ($required -notin $entryNames) {
        throw "Dalamud package is missing $required."
    }
}
Copy-Item -LiteralPath $pluginPackage -Destination (Join-Path $shareRoot 'XIV-Instant-Edit.zip') -Force

# 2. Blender add-on. The packaging script reads only git-tracked add-on files.
& (Join-Path $scriptRoot 'package-blender-addon.ps1') -OutputPath (Join-Path $shareRoot 'XIV-Instant-Edit-Blender.zip')

# 3. Image editor tools, one ZIP each.
if (Test-Path -LiteralPath $stagingRoot) {
    Remove-Item -LiteralPath $stagingRoot -Recurse -Force
}
$toolsRoot = Join-Path $repoRoot 'Tools'

# Painter: the xiv_instant_edit folder goes into Painter's plugins folder, so it sits at the ZIP root.
$painterStage = Join-Path $stagingRoot 'painter'
Copy-Component (Join-Path $toolsRoot 'SubstancePainter\xiv_instant_edit') (Join-Path $painterStage 'xiv_instant_edit')
Copy-Item -LiteralPath (Join-Path $toolsRoot 'SubstancePainter\README.md') -Destination $painterStage
New-ZipFromFolder $painterStage (Join-Path $shareRoot 'XIV-Instant-Edit-Painter.zip')

# Krita: the contents of Plugin\ go into Krita's pykrita resource folder.
$kritaStage = Join-Path $stagingRoot 'krita'
Copy-Component (Join-Path $toolsRoot 'Krita\Plugin') $kritaStage
Copy-Item -LiteralPath (Join-Path $toolsRoot 'Krita\README.md') -Destination $kritaStage
New-ZipFromFolder $kritaStage (Join-Path $shareRoot 'XIV-Instant-Edit-Krita.zip')

# Photoshop: the scripts go into Photoshop's Presets\Scripts folder.
$photoshopStage = Join-Path $stagingRoot 'photoshop'
Copy-Component (Join-Path $toolsRoot 'Photoshop\SaveFlattenedTGA.jsx') (Join-Path $photoshopStage 'SaveFlattenedTGA.jsx')
Copy-Component (Join-Path $toolsRoot 'Photoshop\SaveFlattenedTGAVariant.jsx') (Join-Path $photoshopStage 'SaveFlattenedTGAVariant.jsx')
Copy-Item -LiteralPath (Join-Path $toolsRoot 'Photoshop\README.md') -Destination $photoshopStage
New-ZipFromFolder $photoshopStage (Join-Path $shareRoot 'XIV-Instant-Edit-Photoshop.zip')

# GIMP: the script goes into GIMP's scripts folder.
$gimpStage = Join-Path $stagingRoot 'gimp'
Copy-Component (Join-Path $toolsRoot 'GIMP\SaveFlattenedTGA.scm') (Join-Path $gimpStage 'SaveFlattenedTGA.scm')
Copy-Item -LiteralPath (Join-Path $toolsRoot 'GIMP\README.md') -Destination $gimpStage
New-ZipFromFolder $gimpStage (Join-Path $shareRoot 'XIV-Instant-Edit-GIMP.zip')

Remove-Item -LiteralPath $stagingRoot -Recurse -Force

Write-Host ''
Write-Host "Share set in ${shareRoot}:"
foreach ($zip in Get-ChildItem -LiteralPath $shareRoot -Filter 'XIV-Instant-Edit*.zip' | Sort-Object Name) {
    $hash = (Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "  $($zip.Name)  $($zip.Length) bytes  sha256:$hash"
}
