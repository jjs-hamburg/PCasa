param(
    [string]$Destination = (Split-Path -Parent $PSScriptRoot)
)
# Explicit local acquisition from the original publishers. The PCasa installer
# distributes this script and manifests, never the wheel or model binaries.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$Destination = [IO.Path]::GetFullPath($Destination)
if (-not [Environment]::Is64BitProcess -or $env:OS -ne 'Windows_NT') {
    throw 'PCasa face recognition requires 64-bit Windows PowerShell.'
}
if (-not (Test-Path -LiteralPath $Destination -PathType Container)) {
    throw 'PCasa installation directory does not exist.'
}
if ((Get-Process -Name 'PCasa.App' -ErrorAction SilentlyContinue)) {
    throw 'Close PCasa before installing face recognition.'
}
$manifestDir = $PSScriptRoot
if (-not (Test-Path -LiteralPath (Join-Path $manifestDir 'manifest.json'))) {
    $manifestDir = Join-Path $PSScriptRoot '../assets/face-models'
}
$native = Get-Content -LiteralPath (Join-Path $manifestDir 'openvino-win-x64-candidate.json') -Raw | ConvertFrom-Json
$models = Get-Content -LiteralPath (Join-Path $manifestDir 'manifest.json') -Raw | ConvertFrom-Json
$noticeHashes = @{
    'LICENSE' = 'c71d239df91726fc519c6eb72d318ec65820627232b2f796219e87dcf35d0ab4'
    'licensing/onetbb_third-party-programs.txt' = 'b10997cc50652ba6ab365e3bc43e13057681cd4a56533b46171529bd249749f3'
    'licensing/onednn_third-party-programs.txt' = 'f1b16991dfe8488f3f5f07cccba575c31c91175a9f2c8d9e1569665f86e0b2f6'
    'licensing/runtime-third-party-programs.txt' = '7a8dce1367db91f163881aac0476e6e565dd47a22601ce58f4dc883c78cdb8e5'
}
function Assert-File([string]$Path,[string]$Algorithm,[string]$Hash,[long]$Size=-1) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Missing file: $Path" }
    if ($Size -ge 0 -and (Get-Item -LiteralPath $Path).Length -ne $Size) { throw "Incorrect file size: $Path" }
    if ((Get-FileHash -LiteralPath $Path -Algorithm $Algorithm).Hash -ne $Hash) { throw "Incorrect hash: $Path" }
}
function Assert-Payload([string]$Runtime,[string]$ModelDir) {
    foreach ($f in $native.files) {
        Assert-File (Join-Path $Runtime $f.name) 'SHA256' $f.sha256 $f.size
    }
    foreach ($f in $models.files) {
        Assert-File (Join-Path $ModelDir $f.name) 'SHA384' $f.sha384 $f.size
    }
    foreach ($name in $native.notices) {
        Assert-File (Join-Path (Join-Path $Runtime 'licenses') $name) 'SHA256' $noticeHashes[$name]
    }
    $modelLicenseHash = (Get-FileHash -LiteralPath (Join-Path $manifestDir 'intel-models-LICENSE.txt') -Algorithm SHA256).Hash
    Assert-File (Join-Path $ModelDir 'LICENSE.txt') 'SHA256' $modelLicenseHash
}
$runtimePath = Join-Path $Destination 'face-runtime'
$modelPath = Join-Path $Destination 'face-models'
try {
    Assert-Payload $runtimePath $modelPath
    Write-Host 'PCasa face runtime and models already verified.'
    return
} catch {
    # Never overwrite an existing payload until the replacement is verified.
}
$stage = Join-Path $Destination ('.face-setup-' + [Guid]::NewGuid().ToString('N'))
$backup = Join-Path $stage 'previous'
$runtime = Join-Path $stage 'face-runtime'
$modelDir = Join-Path $stage 'face-models'
$oldRuntime = Join-Path $backup 'face-runtime'
$oldModels = Join-Path $backup 'face-models'
$keepBackup = $false
try {
    New-Item -ItemType Directory -Path $runtime,$modelDir,$backup -Force | Out-Null
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $release = Invoke-RestMethod -Uri 'https://pypi.org/pypi/openvino/2025.4.0/json' -TimeoutSec 60
    $entries = @($release.urls | Where-Object { $_.filename -eq $native.wheel -and $_.digests.sha256 -eq $native.sha256 })
    if ($entries.Count -ne 1) { throw 'Expected pinned upstream OpenVINO wheel is unavailable.' }
    $url = [Uri]$entries[0].url
    if ($url.Scheme -ne 'https' -or $url.Host -ne 'files.pythonhosted.org' -or $url.UserInfo) {
        throw 'Unexpected OpenVINO download location.'
    }
    $wheel = Join-Path $stage $native.wheel
    Write-Host 'Downloading pinned OpenVINO runtime from PyPI...'
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $wheel -TimeoutSec 600
    Assert-File $wheel 'SHA256' $native.sha256
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($wheel)
    try {
        function Copy-Entry([string]$Name,[string]$Target) {
            $entry = $archive.GetEntry($Name)
            if ($null -eq $entry) { throw "Missing wheel entry: $Name" }
            New-Item -ItemType Directory -Path (Split-Path -Parent $Target) -Force | Out-Null
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$Target,$false)
        }
        foreach ($f in $native.files) {
            Copy-Entry ('openvino/libs/' + $f.name) (Join-Path $runtime $f.name)
        }
        foreach ($name in $native.notices) {
            Copy-Entry ('openvino-2025.4.0.dist-info/licenses/' + $name) (Join-Path (Join-Path $runtime 'licenses') $name)
        }
    } finally { $archive.Dispose() }
    Remove-Item -LiteralPath $wheel -Force
    foreach ($f in $models.files) {
        Write-Host "Downloading Intel model $($f.name)..."
        $url = [Uri]$f.url
        if ($url.Scheme -ne 'https' -or $url.Host -ne 'storage.openvinotoolkit.org' -or $url.UserInfo) {
            throw 'Unexpected Intel model download location.'
        }
        Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile (Join-Path $modelDir $f.name) -TimeoutSec 180
    }
    Copy-Item -LiteralPath (Join-Path $manifestDir 'intel-models-LICENSE.txt') -Destination (Join-Path $modelDir 'LICENSE.txt')
    Assert-Payload $runtime $modelDir
    # Activation only after every binary and original notice is checked.
    # Preserve the old directories until the replacement has been committed.
    $movedOldRuntime=$false; $movedOldModels=$false; $movedModels=$false; $movedRuntime=$false
    try {
        if (Test-Path -LiteralPath $runtimePath) {
            Move-Item -LiteralPath $runtimePath -Destination $oldRuntime
            $movedOldRuntime=$true
        }
        if (Test-Path -LiteralPath $modelPath) {
            Move-Item -LiteralPath $modelPath -Destination $oldModels
            $movedOldModels=$true
        }
        Move-Item -LiteralPath $modelDir -Destination $modelPath
        $movedModels=$true
        Move-Item -LiteralPath $runtime -Destination $runtimePath
        $movedRuntime=$true
        Assert-Payload $runtimePath $modelPath
    } catch {
        $keepBackup=$true
        if ($movedRuntime) { Remove-Item -LiteralPath $runtimePath -Recurse -Force }
        if ($movedModels) { Remove-Item -LiteralPath $modelPath -Recurse -Force }
        if ($movedOldModels) { Move-Item -LiteralPath $oldModels -Destination $modelPath }
        if ($movedOldRuntime) { Move-Item -LiteralPath $oldRuntime -Destination $runtimePath }
        $keepBackup=$false
        throw
    }
    Write-Host 'PCasa face recognition installed and verified. Start PCasa.'
} finally {
    if (-not $keepBackup -and (Test-Path -LiteralPath $stage)) {
        Remove-Item -LiteralPath $stage -Recurse -Force
    } elseif ($keepBackup) {
        Write-Warning "Rollback incomplete; prior files preserved at $backup"
    }
}
