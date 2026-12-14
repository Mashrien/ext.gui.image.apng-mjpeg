param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../MNX_Builds/ext.gui.image.apng-mjpeg/win-x64')
)

$ErrorActionPreference = 'Stop'
$publishDirectory = Join-Path $PSScriptRoot 'bin/publish/win-x64'
$project = Join-Path $PSScriptRoot 'ext.gui.image.apng-mjpeg.csproj'
dotnet publish $project -c Release -r win-x64 -o $publishDirectory -p:UseSharedCompilation=false
if ($LASTEXITCODE -ne 0) {
    throw 'NativeAOT publish failed.'
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
Copy-Item (Join-Path $publishDirectory 'ext.gui.image.apng-mjpeg.mnxp') $OutputDirectory -Force
Write-Output "Built $(Join-Path $OutputDirectory 'ext.gui.image.apng-mjpeg.mnxp')"
