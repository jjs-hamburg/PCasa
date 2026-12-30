param(
    [Parameter(Mandatory = $true)]
    [string]$Destination
)

$ErrorActionPreference = 'Stop'
$approved = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../../license-baseline/APPROVED-NATIVE.json') -Raw | ConvertFrom-Json
$version = [string]$approved.exiftool.version
$expectedSha256 = [string]$approved.exiftool.archiveSha256
$url = "https://community.chocolatey.org/api/v2/package/exiftool/$($version).0"
$work = Join-Path $env:RUNNER_TEMP ('pcasa-exiftool-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $work | Out-Null
try {
    $packageArchive = Join-Path $work 'package.zip'
    Invoke-WebRequest -Uri $url -OutFile $packageArchive -MaximumRedirection 10
    Expand-Archive -Path $packageArchive -DestinationPath (Join-Path $work 'package')
    $archive = Join-Path $work "package/tools/exiftool-$($version)_64.zip"
    if (-not (Test-Path -LiteralPath $archive)) {
        throw 'Pinned Chocolatey package did not contain the official 64-bit archive.'
    }
    $actualSha = (Get-FileHash -Path $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    $archiveBytes = (Get-Item -LiteralPath $archive).Length
    if ($archiveBytes -lt 10000000) {
        throw "ExifTool download did not return the expected archive ($archiveBytes bytes)."
    }
    if ($actualSha -ne $expectedSha256) {
        throw "ExifTool archive SHA256 mismatch. Expected $expectedSha256, actual $actualSha"
    }
    Expand-Archive -Path $archive -DestinationPath (Join-Path $work 'unpacked')
    $source = Join-Path $work "unpacked/exiftool-$($version)_64"
    if (-not (Test-Path (Join-Path $source 'exiftool(-k).exe'))) {
        throw 'ExifTool Windows executable was not found in verified archive.'
    }
    # Backport the exact two-line PNG.pm fix from ExifTool 13.60 (github453).
    # Independent eXIf/caBX offsets otherwise collide in the directory cache.
    # The source archive and all native binaries/license files remain pinned.
    $pngModule = Join-Path $source 'exiftool_files/lib/Image/ExifTool/PNG.pm'
    $encoding = [Text.Encoding]::Latin1
    $pngText = [IO.File]::ReadAllText($pngModule, $encoding)
    $newline = if ($pngText.Contains("`r`n")) { "`r`n" } else { "`n" }
    $old = '                } else {' + $newline +
        '                    $processed = $et->ProcessDirectory(\%subdirInfo, $subTable, $processProc);'
    $fixed = '                } else {' + $newline +
        '                    # embedded directories use offsets relative to their own PNG chunk (github453)' + $newline +
        '                    local $$et{PROCESSED} = { };' + $newline +
        '                    $processed = $et->ProcessDirectory(\%subdirInfo, $subTable, $processProc);'
    if ([regex]::Matches($pngText, [regex]::Escape($old)).Count -ne 1) {
        throw 'Verified ExifTool 13.59 PNG module does not match the upstream backport context.'
    }
    [IO.File]::WriteAllText($pngModule, $pngText.Replace($old, $fixed), $encoding)
    Write-Host "ExifTool 13.59 PNG backport SHA256: $((Get-FileHash -LiteralPath $pngModule -Algorithm SHA256).Hash)"
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    Copy-Item -Path (Join-Path $source 'exiftool_files') -Destination (Join-Path $Destination 'exiftool_files') -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $source 'exiftool(-k).exe') -Destination (Join-Path $Destination 'exiftool.exe') -Force
    & (Join-Path $Destination 'exiftool.exe') -ver
    if ($LASTEXITCODE -ne 0) { throw 'Bundled ExifTool failed its smoke test.' }
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
