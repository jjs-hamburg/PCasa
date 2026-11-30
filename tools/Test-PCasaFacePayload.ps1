param([Parameter(Mandatory=$true)][string]$PublishDir)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = (Resolve-Path -LiteralPath $PublishDir).Path
$source = Join-Path $PSScriptRoot '../assets/face-models'
$native = Get-Content -LiteralPath (Join-Path $source 'openvino-win-x64-candidate.json') -Raw | ConvertFrom-Json
$models = Get-Content -LiteralPath (Join-Path $source 'manifest.json') -Raw | ConvertFrom-Json
if ($native.status -ne 'approved-exact-payload-for-pcasa-alpha86') { throw 'Face runtime not reviewed for distribution' }
$expected = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
function Assert-FaceFile([string]$Relative,[string]$Algorithm,[string]$Hash,[long]$Length=-1) {
    $path = Join-Path $root $Relative
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing face payload: $Relative" }
    if ($Length -ge 0 -and (Get-Item -LiteralPath $path).Length -ne $Length) { throw "Incorrect face file length: $Relative" }
    if ((Get-FileHash -LiteralPath $path -Algorithm $Algorithm).Hash -ne $Hash) { throw "Incorrect face file hash: $Relative" }
    [void]$expected.Add($Relative.Replace('\','/'))
}
if (@($native.files).Count -ne 8 -or @($models.files).Count -ne 6 -or @($native.notices).Count -ne 4) {
    throw 'Face runtime/model set differs from reviewed distribution'
}
foreach ($file in $native.files) {
    Assert-FaceFile "face-runtime/$($file.name)" SHA256 $file.sha256 $file.size
}
foreach ($file in $models.files) {
    Assert-FaceFile "face-models/$($file.name)" SHA384 $file.sha384 $file.size
}
foreach ($name in $native.notices) {
    $hash = $native.noticeSha256.PSObject.Properties[$name].Value
    Assert-FaceFile "face-runtime/licenses/$name" SHA256 $hash
}
$modelLicense = (Get-FileHash -LiteralPath (Join-Path $source 'intel-models-LICENSE.txt') -Algorithm SHA256).Hash
Assert-FaceFile 'face-models/LICENSE.txt' SHA256 $modelLicense
foreach ($name in @('openvino-win-x64-candidate.json','manifest.json','intel-models-LICENSE.txt','REDISTRIBUTION.md')) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $source $name) -Algorithm SHA256).Hash
    Assert-FaceFile "Licenses/Native/OpenVINO-2025.4.0/$name" SHA256 $hash
}
foreach ($dir in @('face-runtime','face-models','Licenses/Native/OpenVINO-2025.4.0')) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root $dir) -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($root,$file.FullName).Replace('\','/')
        if (-not $expected.Contains($relative)) { throw "Unreviewed face payload file: $relative" }
    }
}
foreach ($file in Get-ChildItem -LiteralPath $root -File -Recurse) {
    $relative = [IO.Path]::GetRelativePath($root,$file.FullName).Replace('\','/')
    if ($relative -match '(^|/)(openvino[^/]*\.dll|tbb(?:12|bind_2_5|malloc|malloc_proxy)\.dll|(?:face-detection-retail-0004|landmarks-regression-retail-0009|face-reidentification-retail-0095)\.(bin|xml))$' -and
        -not $expected.Contains($relative)) { throw "Unexpected duplicate face payload: $relative" }
}
if (Test-Path -LiteralPath (Join-Path $root 'face-setup')) { throw 'Obsolete manual face setup in shipped payload' }
Write-Host 'PASS: eight exact native DLLs, six Intel model files, original licenses, source references, no manual setup.'
