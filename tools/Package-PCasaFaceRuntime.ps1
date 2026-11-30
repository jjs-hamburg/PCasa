param([Parameter(Mandatory=$true)][string]$PublishDir)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $PublishDir).Path
$source = Join-Path $PSScriptRoot '../assets/face-models'
# Acquire only at build time. Users receive the verified files inside Setup.
& (Join-Path $PSScriptRoot 'Install-PCasaFaceRuntime.ps1') -Destination $root
$licenses = Join-Path $root 'Licenses/Native/OpenVINO-2025.4.0'
New-Item -ItemType Directory -Force -Path $licenses | Out-Null
foreach ($name in @('openvino-win-x64-candidate.json','manifest.json','intel-models-LICENSE.txt','REDISTRIBUTION.md')) {
    Copy-Item -LiteralPath (Join-Path $source $name) -Destination (Join-Path $licenses $name) -Force
}
& (Join-Path $PSScriptRoot 'Test-PCasaFacePayload.ps1') -PublishDir $root
