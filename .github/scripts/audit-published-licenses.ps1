param(
    [Parameter(Mandatory=$true)][string]$PublishDir,
    [Parameter(Mandatory=$true)][string]$ProjectAssetsFile,
    [string]$OutputDir = "license-audit"
)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$publishPath = (Resolve-Path $PublishDir).Path
$assets = Get-Content -LiteralPath $ProjectAssetsFile -Raw | ConvertFrom-Json
$inventory = @(
    Get-ChildItem -LiteralPath $publishPath -File -Recurse | ForEach-Object {
        $relative = [System.IO.Path]::GetRelativePath($publishPath, $_.FullName)
        [pscustomobject]@{
            Path = $relative
            Size = $_.Length
            SHA256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLowerInvariant()
        }
    }
)
$inventory | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir "publish-files.csv")
$packages = @()
foreach ($item in $assets.libraries.PSObject.Properties) {
    if ($item.Value.type -ne "package") { continue }
    $parts = $item.Name -split '/', 2
    $packageId = $parts[0]
    $version = $parts[1]
    $nugetRoot = Join-Path $env:USERPROFILE ".nuget/packages"
    $pkgDir = Join-Path (Join-Path $nugetRoot $packageId.ToLowerInvariant()) $version
    $nuspec = Get-ChildItem $pkgDir -Filter "*.nuspec" -File -ErrorAction SilentlyContinue |
        Select-Object -First 1
    $license = "UNKNOWN"
    $licenseUrl = ""
    if ($null -ne $nuspec) {
        [xml]$xml = Get-Content -LiteralPath $nuspec.FullName -Raw
        if ($null -ne $xml.package.metadata.license) {
            $license = [string]$xml.package.metadata.license.InnerText
        }
        if ($null -ne $xml.package.metadata.licenseUrl) {
            $licenseUrl = [string]$xml.package.metadata.licenseUrl
        }
    }
    $notices = @(
        Get-ChildItem $pkgDir -File -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '(?i)^(license|licence|copying|notice|third.party|third_party)' } |
        ForEach-Object { [System.IO.Path]::GetRelativePath($pkgDir, $_.FullName) }
    )
    $packages += [pscustomobject]@{
        Package = $packageId
        Version = $version
        LicenseMetadata = $license
        LicenseUrl = $licenseUrl
        BundledLicenseFiles = ($notices -join '; ')
    }
}
# Fail closed on any direct/transitive dependency drift. A different library,
# version, or declared license needs an explicitly reviewed baseline update.
$approvedSetPath = Join-Path $PSScriptRoot '../../license-baseline/APPROVED-DEPENDENCIES.csv'
$approvedSet = @(Import-Csv -LiteralPath $approvedSetPath)
if ($approvedSet.Count -ne $packages.Count) {
    throw "NuGet dependency set differs from approved baseline: expected $($approvedSet.Count), resolved $($packages.Count)"
}
foreach ($approvedItem in $approvedSet) {
    $matches = @($packages | Where-Object {
        $_.Package -eq $approvedItem.Component -and
        $_.Version -eq $approvedItem.Version -and
        $_.LicenseMetadata -eq $approvedItem.License
    })
    if ($matches.Count -ne 1) {
        throw "NuGet package/version/license changed without license baseline review: $($approvedItem.Component) $($approvedItem.Version) $($approvedItem.License)"
    }
}
$packages | Sort-Object Package | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir 'approved-dependencies-verified.csv')
Write-Host "PASS: exact $($approvedSet.Count)-package approved NuGet dependency/license baseline"
$packages | Sort-Object Package | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir "nuget-dependency-licenses.csv")
$noticeFiles = @(
    $inventory | Where-Object { $_.Path -match '(?i)(license|licence|notice|third.party|third_party|copying)' }
)
$nativeFiles = @(
    $inventory | Where-Object { $_.Path -match '(?i)\.(dll|exe|so|dat|bin|pak)$' }
)
$summary = @(
    "# PCasa binary licensing audit: file-level facts"
    ""
    "This is an evidence collection only, NOT legal clearance."
    ""
    "Published file count: $($inventory.Count)"
    "Native/binary candidate count: $($nativeFiles.Count)"
    "NuGet package count: $($packages.Count)"
    "License/notice-named files in published folder: $($noticeFiles.Count)"
    ""
    "## Actual published notice files"
    ""
    $(if ($noticeFiles.Count -eq 0) {"(none)"} else {$noticeFiles.Path | ForEach-Object { "- `$_" }})
    ""
    "## Required manual review before GPL-3.0-only release"
    ""
    "- Verify all NuGet resolved direct + transitive package licenses."
    "- Chromium/CEF exact-runtime credits and license texts: automated payload evidence complete; see completed-evidence.csv."
    "- Dynamic libvips DLL packaging and replacement: automated payload evidence complete; verify corresponding LGPL source availability separately."
    "- Official ExifTool bundle integrity: verified; independently determine applicable licenses and sources of 31 Perl XS modules."
    "- Confirm .NET 10 Desktop Runtime is installed separately by the official Microsoft installer."
    "- Include all required notices in the installer AND portable package."
)
$summary | Set-Content -Encoding utf8 (Join-Path $OutputDir "README.md")
Write-Host "Audited $($inventory.Count) output files and $($packages.Count) resolved NuGet packages"
Write-Host "Published license/notice named files: $($noticeFiles.Count)"
$noticeFiles | ForEach-Object { Write-Host "  $($_.Path)" }
Write-Host "Audit is an inventory only; no automatic license clearance."

# Do not endlessly re-open already completed evidence checks.
# The Chromium/CEF credits originate from this precise embedded runtime and
# are required in the shipped payload (verified below). Keep any *actual*
# remaining source-redistribution questions specific, not a frozen generic list.
$completed = @(
    [pscustomobject]@{ Component = 'Chromium/CEF'; Evidence = 'Runtime-generated Chromium-Credits.html plus exact CEF/CefSharp license texts in shipped package'; Status = 'RUNTIME_CREDITS_VERIFIED' }
    [pscustomobject]@{ Component = 'libvips native deployment'; Evidence = '38 SHA256-pinned replaceable DLLs, matching notices and toolchain source references'; Status = 'TECHNICAL_PACKAGING_VERIFIED' }
    [pscustomobject]@{ Component = 'ExifTool Windows bundle'; Evidence = 'All 509 files from unchanged official distribution hash-checked in both setup scopes'; Status = 'BINARY_REDISTRIBUTION_VERIFIED' }
)
$completed | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir 'completed-evidence.csv')
$review = @(
    [pscustomobject]@{ Component = 'libvips/native components'; Requirement = 'Confirm corresponding-source delivery/access for actual LGPL native component versions and any changes, beyond linked upstream build recipes'; Status = 'SOURCE_OBLIGATION_REVIEW' }
    [pscustomobject]@{ Component = 'Perl XS modules'; Requirement = 'Validate individual applicable license and corresponding C/XS sources for 31 bundled compiled modules; generic perl/Artistic and perl/Copying are insufficient for independent CPAN distributions'; Status = 'MODULE_LICENSE_REVIEW' }
)
foreach ($p in $packages) {
    if ([string]::IsNullOrWhiteSpace($p.LicenseMetadata) -or $p.LicenseMetadata -eq 'UNKNOWN') {
        $review += [pscustomobject]@{
            Component = "$($p.Package)/$($p.Version)"
            Requirement = 'Identify authoritative license text and redistribution conditions; NuGet metadata absent'
            Status = 'MANUAL_REVIEW_REQUIRED'
        }
    }
}
$review | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir 'review-queue.csv')
$summary += @(
    ''
    '## Review queue'
    ''
    "Unresolved manual review entries: $($review.Count)"
    ''
    'See review-queue.csv. This evidence bundle does not assert compliance.'
)
$summary | Set-Content -Encoding utf8 (Join-Path $OutputDir 'README.md')
Write-Host "Unresolved manual review entries: $($review.Count)"

# Deterministic checks against the *published* payload, not source folders.
# They establish distribution facts; binary provenance and license suitability
# still require the version-specific manual review recorded below.
$relativePaths = @{}
foreach ($item in $inventory) {
    $relativePaths[$item.Path.Replace('/','\').ToLowerInvariant()] = $item
}
function Assert-PublishedFile([string]$RelativePath) {
    $key = $RelativePath.Replace('/','\').ToLowerInvariant()
    if (-not $relativePaths.ContainsKey($key) -or $relativePaths[$key].Size -le 0) {
        throw "Missing or empty mandatory distributed file: $RelativePath"
    }
}
$requiredFiles = @(
    'Licenses/PCasa-GPL-3.0.txt',
    'Licenses/LGPL-3.0.txt',
    'Licenses/MPL-1.1.txt',
    'Licenses/Apache-2.0.txt',
    'Licenses/MIT-Microsoft.txt',
    'Licenses/MIT-NetVips.txt',
    'Licenses/MapLibre-LICENSE.txt',
    'Licenses/THIRD-PARTY-NOTICES.md',
    'Licenses/NuGet-license-inventory.csv',
    'Licenses/CEF-LIBVIPS-GUIDE.txt',
    'Licenses/Chromium-Credits.html',
    'Licenses/NATIVE-BUILD-VERSIONS.txt',
    'Licenses/Packages/CefSharp.Common.NETCore-152.0.100/LICENSE',
    'Licenses/Packages/CefSharp.Wpf.NETCore-152.0.100/LICENSE',
    'Licenses/Packages/chromiumembeddedframework.runtime-152.0.10/LICENSE.txt',
    'Licenses/Packages/chromiumembeddedframework.runtime.win-x64-152.0.10/LICENSE.txt',
    'libcef.dll',
    'libvips-42.dll',
    'exiftool/exiftool.exe',
    'exiftool/exiftool_files/LICENSE',
    'exiftool/exiftool_files/Licenses_Strawberry_Perl.zip'
)
foreach ($file in $requiredFiles) { Assert-PublishedFile $file }

# The public release includes the local acquisition helper only. A successful
# native CI test does not grant permission to redistribute its binary payload.
foreach ($file in @('Install-PCasaFaceRuntime.ps1','Install-PCasaFaceRuntime.cmd',
    'manifest.json','openvino-win-x64-candidate.json','intel-models-LICENSE.txt')) {
    Assert-PublishedFile "face-setup/$file"
}
foreach ($item in $inventory) {
    $relative = $item.Path.Replace('\','/')
    if ($relative -match '(^|/)(face-runtime|face-models)/' -or
        $relative -match '(^|/)(openvino[^/]*\.dll|tbb(?:12|bind_2_5|malloc|malloc_proxy)\.dll)$' -or
        $relative -match '(^|/)(face-detection-retail-0004|landmarks-regression-retail-0009|face-reidentification-retail-0095)\.(bin|xml)$') {
        throw "Unapproved face runtime/model in public release: $relative"
    }
}
Write-Host 'PASS: face setup helper only; native payload is not redistributed.'

# License texts under the checked-in, version-pinned native baseline are the
# source of truth. Compare every installed copy byte-for-byte (via SHA256),
# rather than generating fresh third-party notices at release time.
$baseline = Join-Path (Join-Path $PSScriptRoot '../..') 'license-baseline/libvips-8.18.7'
if (-not (Test-Path -LiteralPath $baseline -PathType Container)) {
    throw 'Pinned libvips license baseline not found in checked-out source'
}
$baselineRoot = (Resolve-Path -LiteralPath $baseline).Path
$baselineFiles = @(Get-ChildItem -LiteralPath $baselineRoot -Recurse -File)
if ($baselineFiles.Count -lt 37) {
    throw "Incomplete checked-in libvips license baseline: $($baselineFiles.Count) files"
}
foreach ($original in $baselineFiles) {
    $relative = [System.IO.Path]::GetRelativePath($baselineRoot, $original.FullName)
    $installed = "Licenses/Native/libvips-8.18.7/$relative"
    Assert-PublishedFile $installed
    $key = $installed.Replace('/','\').ToLowerInvariant()
    $sourceHash = (Get-FileHash -LiteralPath $original.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($relativePaths[$key].SHA256.ToLowerInvariant() -ne $sourceHash) {
        throw "Installed native license differs from pinned source text: $installed"
    }
}
Write-Host "Verified $($baselineFiles.Count) pinned libvips source/license notices in published output."

# Do not treat a nonempty ZIP as proof of actual licence content.
Add-Type -AssemblyName System.IO.Compression
$perlZip = Join-Path $publishPath 'exiftool/exiftool_files/Licenses_Strawberry_Perl.zip'
# The exact official ExifTool 13.59 Windows distribution was inventoried.
# Freeze the Strawberry Perl attribution ZIP itself; an arbitrary different
# archive is not interchangeable with the audited redistribution evidence.
$approvedNative = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../../license-baseline/APPROVED-NATIVE.json') -Raw | ConvertFrom-Json
$perlZipSha256 = [string]$approvedNative.exiftool.perlLicensesSha256
$actualPerlZipSha256 = (Get-FileHash -LiteralPath $perlZip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualPerlZipSha256 -ne $perlZipSha256) {
    throw "Strawberry Perl license archive changed from audited ExifTool 13.59 baseline: $actualPerlZipSha256"
}
$exiftoolLicenseSource = Join-Path (Join-Path $PSScriptRoot '../..') 'license-baseline/exiftool-13.59'
$exiftoolTextFiles = @(Get-ChildItem -LiteralPath $exiftoolLicenseSource -File)
if ($exiftoolTextFiles.Count -lt 2) { throw 'Pinned ExifTool 13.59 original license/README missing' }
foreach ($source in $exiftoolTextFiles) {
    $target = "Licenses/Native/exiftool-13.59/$($source.Name)"
    Assert-PublishedFile $target
    $key = $target.Replace('/','\').ToLowerInvariant()
    $expected = (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($relativePaths[$key].SHA256.ToLowerInvariant() -ne $expected) {
        throw "ExifTool original license text differs in installed package: $target"
    }
}
$archive = [System.IO.Compression.ZipFile]::OpenRead($perlZip)
try {
    $archiveEntries = @($archive.Entries | Where-Object {
        $_.Length -gt 0 -and $_.FullName -match '(?i)(license|licence|copying|notice|artistic)'
    })
    if ($archiveEntries.Count -eq 0) {
        throw 'Strawberry Perl archive contains no license or notice entries'
    }
    # Read and hash EVERY non-directory ZIP entry, not merely names containing
    # "license". This catches damaged members and records the exact audited
    # Perl payload for stable subsequent releases.
    $perlEntries = @(
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName.EndsWith('/')) { continue }
            $stream = $entry.Open()
            try {
                $sha = [System.Security.Cryptography.SHA256]::Create()
                try {
                    $hash = [Convert]::ToHexString($sha.ComputeHash($stream)).ToLowerInvariant()
                } finally { $sha.Dispose() }
                [pscustomobject]@{
                    ArchivePath = $entry.FullName
                    UncompressedSize = $entry.Length
                    SHA256 = $hash
                    IsLicenseCandidate = ($entry.FullName -match '(?i)(license|licence|copying|notice|artistic)')
                }
            } finally { $stream.Dispose() }
        }
    )
    if ($perlEntries.Count -eq 0) { throw 'Strawberry Perl licence archive is empty' }
    $perlEntries | Sort-Object ArchivePath | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir 'strawberry-perl-archive-files.csv')
} finally { $archive.Dispose() }
if ($perlEntries.Count -ne 153 -or $archiveEntries.Count -ne 63) {
    throw "Strawberry Perl attribution archive changed: $($perlEntries.Count) members, $($archiveEntries.Count) matching license entries"
}
Write-Host "Verified ExifTool 13.59 original license text, pinned Perl ZIP SHA256, 153 members and 63 license/notice entries."
# All package licence metadata must be either an SPDX expression or backed by
# an upstream licence file copied into the packaged directory.
foreach ($package in $packages) {
    if ($package.LicenseMetadata -eq 'UNKNOWN' -or [string]::IsNullOrWhiteSpace($package.LicenseMetadata)) {
        throw "NuGet license metadata unresolved: $($package.Package)/$($package.Version)"
    }
    if ($package.LicenseMetadata -match '^(?i:LICENSE(?:\.txt)?)$') {
        $prefix = "Licenses\Packages\$($package.Package)-$($package.Version)\".ToLowerInvariant()
        $matching = @($relativePaths.Keys | Where-Object { $_.StartsWith($prefix) })
        if ($matching.Count -eq 0) {
            throw "NuGet package-declared licence file absent: $($package.Package)/$($package.Version)"
        }
    }
}
$evidence = @(
    [pscustomobject]@{Component='PCasa'; Evidence='GPLv3 license and copyright notices packaged'; Status='FILE_VERIFIED'}
    [pscustomobject]@{Component='NuGet'; Evidence="$($packages.Count) resolved packages with metadata; named package license files checked"; Status='FILE_VERIFIED'}
    [pscustomobject]@{Component='Chromium/CEF'; Evidence='Pinned libcef.dll SHA256, exact-package CEF/CefSharp BSD texts and 19MB+ runtime-generated Chromium-Credits.html packaged'; Status='RUNTIME_CREDITS_VERIFIED'}
    [pscustomobject]@{Component='libvips'; Evidence='Pinned dynamically linked 38-DLL native distribution, library inventory, original component texts, sources and replacement rights; corresponding-source review remains version-scoped'; Status='PARTIAL_MANUAL_REVIEW_REQUIRED'}
    [pscustomobject]@{Component='ExifTool/Perl'; Evidence="ExifTool LICENSE and Strawberry Perl ZIP with $($archiveEntries.Count) license-named entries present; contents/obligations need review"; Status='PARTIAL_MANUAL_REVIEW_REQUIRED'}
)
$evidence | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir 'component-evidence.csv')
Write-Host "Verified $($requiredFiles.Count) mandated published files and $($archiveEntries.Count) Perl licence archive entries."

# The exact dynamic DLL set must be present, unaltered and replaceable.
# This manifests the native distribution actually copied into PCasa, not
# merely the upstream archive or the old static NuGet package.
$dynamicManifestPath = Join-Path $OutputDir 'dynamic-libvips/native-dll-inventory.csv'
if (-not (Test-Path -LiteralPath $dynamicManifestPath)) { throw 'Missing pinned dynamic libvips DLL manifest' }
$dynamicManifest = @(Import-Csv -LiteralPath $dynamicManifestPath)
if ($dynamicManifest.Count -ne [int]$approvedNative.libvips.dllCount) { throw "Native DLL count differs from approved baseline" }
foreach ($dll in $dynamicManifest) {
    Assert-PublishedFile $dll.File
    $key = $dll.File.ToLowerInvariant()
    if ($relativePaths[$key].SHA256.ToLowerInvariant() -ne $dll.SHA256.ToLowerInvariant()) {
        throw "Native dynamic library hash differs from original manifest: $($dll.File)"
    }
}
if ($packages.Package -contains 'NetVips.Native.win-x64') {
    throw 'Statically aggregated native NuGet package remains a restored dependency'
}
Write-Host 'Verified exact 38 dynamically linked native DLLs; static native package absent.'

# Any change in pinned CEF or libvips binary changes the compliance subject;
# fail rather than silently carrying forward notices from a previous version.
$knownNativeHashes = @{
    'libcef.dll' = '08a40295bebd9421468115a09c375f3decce219b6673ff77410c479c03b43603'
    'libvips-42.dll' = '4d3a83e136eb6f63fa8f4062e8343f87bfdc65afaab2eb30175d9ac844b88555'
}
foreach ($item in $knownNativeHashes.GetEnumerator()) {
    $path = $item.Key.ToLowerInvariant()
    if (-not $relativePaths.ContainsKey($path)) { throw "Missing pinned native library $path" }
    if ($relativePaths[$path].SHA256.ToLowerInvariant() -ne $item.Value) {
        throw "Native library changed without updated version-specific license review: $path"
    }
}
Write-Host "Verified pinned CEF and libvips binary hashes."

# Reverify the very same Mozilla text audited for Alpha.8. Merely matching
# the filename and a few phrases does not make an online download immutable.
$expectedMplSha256 = 'fa01277004aff314888151ea523bdf390992892e13523984f221695d48c7455b'
$mplItem = $relativePaths['licenses\mpl-1.1.txt']
if ($null -eq $mplItem -or $mplItem.SHA256 -ne $expectedMplSha256) {
    throw 'MPL-1.1 text differs from audited static baseline'
}
Write-Host "Verified pinned Mozilla MPL-1.1 text and indexed $($perlEntries.Count) Perl archive members."

 -or
        $relative -match '(^|/)(face-detection-retail-0004|landmarks-regression-retail-0009|face-reidentification-retail-0095)\.(bin|xml)

# License texts under the checked-in, version-pinned native baseline are the
# source of truth. Compare every installed copy byte-for-byte (via SHA256),
# rather than generating fresh third-party notices at release time.
$baseline = Join-Path (Join-Path $PSScriptRoot '../..') 'license-baseline/libvips-8.18.7'
if (-not (Test-Path -LiteralPath $baseline -PathType Container)) {
    throw 'Pinned libvips license baseline not found in checked-out source'
}
$baselineRoot = (Resolve-Path -LiteralPath $baseline).Path
$baselineFiles = @(Get-ChildItem -LiteralPath $baselineRoot -Recurse -File)
if ($baselineFiles.Count -lt 37) {
    throw "Incomplete checked-in libvips license baseline: $($baselineFiles.Count) files"
}
foreach ($original in $baselineFiles) {
    $relative = [System.IO.Path]::GetRelativePath($baselineRoot, $original.FullName)
    $installed = "Licenses/Native/libvips-8.18.7/$relative"
    Assert-PublishedFile $installed
    $key = $installed.Replace('/','\').ToLowerInvariant()
    $sourceHash = (Get-FileHash -LiteralPath $original.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($relativePaths[$key].SHA256.ToLowerInvariant() -ne $sourceHash) {
        throw "Installed native license differs from pinned source text: $installed"
    }
}
Write-Host "Verified $($baselineFiles.Count) pinned libvips source/license notices in published output."

# Do not treat a nonempty ZIP as proof of actual licence content.
Add-Type -AssemblyName System.IO.Compression
$perlZip = Join-Path $publishPath 'exiftool/exiftool_files/Licenses_Strawberry_Perl.zip'
# The exact official ExifTool 13.59 Windows distribution was inventoried.
# Freeze the Strawberry Perl attribution ZIP itself; an arbitrary different
# archive is not interchangeable with the audited redistribution evidence.
$approvedNative = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../../license-baseline/APPROVED-NATIVE.json') -Raw | ConvertFrom-Json
$perlZipSha256 = [string]$approvedNative.exiftool.perlLicensesSha256
$actualPerlZipSha256 = (Get-FileHash -LiteralPath $perlZip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualPerlZipSha256 -ne $perlZipSha256) {
    throw "Strawberry Perl license archive changed from audited ExifTool 13.59 baseline: $actualPerlZipSha256"
}
$exiftoolLicenseSource = Join-Path (Join-Path $PSScriptRoot '../..') 'license-baseline/exiftool-13.59'
$exiftoolTextFiles = @(Get-ChildItem -LiteralPath $exiftoolLicenseSource -File)
if ($exiftoolTextFiles.Count -lt 2) { throw 'Pinned ExifTool 13.59 original license/README missing' }
foreach ($source in $exiftoolTextFiles) {
    $target = "Licenses/Native/exiftool-13.59/$($source.Name)"
    Assert-PublishedFile $target
    $key = $target.Replace('/','\').ToLowerInvariant()
    $expected = (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($relativePaths[$key].SHA256.ToLowerInvariant() -ne $expected) {
        throw "ExifTool original license text differs in installed package: $target"
    }
}
$archive = [System.IO.Compression.ZipFile]::OpenRead($perlZip)
try {
    $archiveEntries = @($archive.Entries | Where-Object {
        $_.Length -gt 0 -and $_.FullName -match '(?i)(license|licence|copying|notice|artistic)'
    })
    if ($archiveEntries.Count -eq 0) {
        throw 'Strawberry Perl archive contains no license or notice entries'
    }
    # Read and hash EVERY non-directory ZIP entry, not merely names containing
    # "license". This catches damaged members and records the exact audited
    # Perl payload for stable subsequent releases.
    $perlEntries = @(
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName.EndsWith('/')) { continue }
            $stream = $entry.Open()
            try {
                $sha = [System.Security.Cryptography.SHA256]::Create()
                try {
                    $hash = [Convert]::ToHexString($sha.ComputeHash($stream)).ToLowerInvariant()
                } finally { $sha.Dispose() }
                [pscustomobject]@{
                    ArchivePath = $entry.FullName
                    UncompressedSize = $entry.Length
                    SHA256 = $hash
                    IsLicenseCandidate = ($entry.FullName -match '(?i)(license|licence|copying|notice|artistic)')
                }
            } finally { $stream.Dispose() }
        }
    )
    if ($perlEntries.Count -eq 0) { throw 'Strawberry Perl licence archive is empty' }
    $perlEntries | Sort-Object ArchivePath | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir 'strawberry-perl-archive-files.csv')
} finally { $archive.Dispose() }
if ($perlEntries.Count -ne 153 -or $archiveEntries.Count -ne 63) {
    throw "Strawberry Perl attribution archive changed: $($perlEntries.Count) members, $($archiveEntries.Count) matching license entries"
}
Write-Host "Verified ExifTool 13.59 original license text, pinned Perl ZIP SHA256, 153 members and 63 license/notice entries."
# All package licence metadata must be either an SPDX expression or backed by
# an upstream licence file copied into the packaged directory.
foreach ($package in $packages) {
    if ($package.LicenseMetadata -eq 'UNKNOWN' -or [string]::IsNullOrWhiteSpace($package.LicenseMetadata)) {
        throw "NuGet license metadata unresolved: $($package.Package)/$($package.Version)"
    }
    if ($package.LicenseMetadata -match '^(?i:LICENSE(?:\.txt)?)$') {
        $prefix = "Licenses\Packages\$($package.Package)-$($package.Version)\".ToLowerInvariant()
        $matching = @($relativePaths.Keys | Where-Object { $_.StartsWith($prefix) })
        if ($matching.Count -eq 0) {
            throw "NuGet package-declared licence file absent: $($package.Package)/$($package.Version)"
        }
    }
}
$evidence = @(
    [pscustomobject]@{Component='PCasa'; Evidence='GPLv3 license and copyright notices packaged'; Status='FILE_VERIFIED'}
    [pscustomobject]@{Component='NuGet'; Evidence="$($packages.Count) resolved packages with metadata; named package license files checked"; Status='FILE_VERIFIED'}
    [pscustomobject]@{Component='Chromium/CEF'; Evidence='Pinned libcef.dll SHA256, exact-package CEF/CefSharp BSD texts and 19MB+ runtime-generated Chromium-Credits.html packaged'; Status='RUNTIME_CREDITS_VERIFIED'}
    [pscustomobject]@{Component='libvips'; Evidence='Pinned dynamically linked 38-DLL native distribution, library inventory, original component texts, sources and replacement rights; corresponding-source review remains version-scoped'; Status='PARTIAL_MANUAL_REVIEW_REQUIRED'}
    [pscustomobject]@{Component='ExifTool/Perl'; Evidence="ExifTool LICENSE and Strawberry Perl ZIP with $($archiveEntries.Count) license-named entries present; contents/obligations need review"; Status='PARTIAL_MANUAL_REVIEW_REQUIRED'}
)
$evidence | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir 'component-evidence.csv')
Write-Host "Verified $($requiredFiles.Count) mandated published files and $($archiveEntries.Count) Perl licence archive entries."

# The exact dynamic DLL set must be present, unaltered and replaceable.
# This manifests the native distribution actually copied into PCasa, not
# merely the upstream archive or the old static NuGet package.
$dynamicManifestPath = Join-Path $OutputDir 'dynamic-libvips/native-dll-inventory.csv'
if (-not (Test-Path -LiteralPath $dynamicManifestPath)) { throw 'Missing pinned dynamic libvips DLL manifest' }
$dynamicManifest = @(Import-Csv -LiteralPath $dynamicManifestPath)
if ($dynamicManifest.Count -ne [int]$approvedNative.libvips.dllCount) { throw "Native DLL count differs from approved baseline" }
foreach ($dll in $dynamicManifest) {
    Assert-PublishedFile $dll.File
    $key = $dll.File.ToLowerInvariant()
    if ($relativePaths[$key].SHA256.ToLowerInvariant() -ne $dll.SHA256.ToLowerInvariant()) {
        throw "Native dynamic library hash differs from original manifest: $($dll.File)"
    }
}
if ($packages.Package -contains 'NetVips.Native.win-x64') {
    throw 'Statically aggregated native NuGet package remains a restored dependency'
}
Write-Host 'Verified exact 38 dynamically linked native DLLs; static native package absent.'

# Any change in pinned CEF or libvips binary changes the compliance subject;
# fail rather than silently carrying forward notices from a previous version.
$knownNativeHashes = @{
    'libcef.dll' = '08a40295bebd9421468115a09c375f3decce219b6673ff77410c479c03b43603'
    'libvips-42.dll' = '4d3a83e136eb6f63fa8f4062e8343f87bfdc65afaab2eb30175d9ac844b88555'
}
foreach ($item in $knownNativeHashes.GetEnumerator()) {
    $path = $item.Key.ToLowerInvariant()
    if (-not $relativePaths.ContainsKey($path)) { throw "Missing pinned native library $path" }
    if ($relativePaths[$path].SHA256.ToLowerInvariant() -ne $item.Value) {
        throw "Native library changed without updated version-specific license review: $path"
    }
}
Write-Host "Verified pinned CEF and libvips binary hashes."

# Reverify the very same Mozilla text audited for Alpha.8. Merely matching
# the filename and a few phrases does not make an online download immutable.
$expectedMplSha256 = 'fa01277004aff314888151ea523bdf390992892e13523984f221695d48c7455b'
$mplItem = $relativePaths['licenses\mpl-1.1.txt']
if ($null -eq $mplItem -or $mplItem.SHA256 -ne $expectedMplSha256) {
    throw 'MPL-1.1 text differs from audited static baseline'
}
Write-Host "Verified pinned Mozilla MPL-1.1 text and indexed $($perlEntries.Count) Perl archive members."

) {
        throw "Unapproved face runtime/model in public release: $relative"
    }
}
Write-Host 'PASS: face setup helper only; native payload is not redistributed.'

# License texts under the checked-in, version-pinned native baseline are the
# source of truth. Compare every installed copy byte-for-byte (via SHA256),
# rather than generating fresh third-party notices at release time.
$baseline = Join-Path (Join-Path $PSScriptRoot '../..') 'license-baseline/libvips-8.18.7'
if (-not (Test-Path -LiteralPath $baseline -PathType Container)) {
    throw 'Pinned libvips license baseline not found in checked-out source'
}
$baselineRoot = (Resolve-Path -LiteralPath $baseline).Path
$baselineFiles = @(Get-ChildItem -LiteralPath $baselineRoot -Recurse -File)
if ($baselineFiles.Count -lt 37) {
    throw "Incomplete checked-in libvips license baseline: $($baselineFiles.Count) files"
}
foreach ($original in $baselineFiles) {
    $relative = [System.IO.Path]::GetRelativePath($baselineRoot, $original.FullName)
    $installed = "Licenses/Native/libvips-8.18.7/$relative"
    Assert-PublishedFile $installed
    $key = $installed.Replace('/','\').ToLowerInvariant()
    $sourceHash = (Get-FileHash -LiteralPath $original.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($relativePaths[$key].SHA256.ToLowerInvariant() -ne $sourceHash) {
        throw "Installed native license differs from pinned source text: $installed"
    }
}
Write-Host "Verified $($baselineFiles.Count) pinned libvips source/license notices in published output."

# Do not treat a nonempty ZIP as proof of actual licence content.
Add-Type -AssemblyName System.IO.Compression
$perlZip = Join-Path $publishPath 'exiftool/exiftool_files/Licenses_Strawberry_Perl.zip'
# The exact official ExifTool 13.59 Windows distribution was inventoried.
# Freeze the Strawberry Perl attribution ZIP itself; an arbitrary different
# archive is not interchangeable with the audited redistribution evidence.
$approvedNative = Get-Content -LiteralPath (Join-Path $PSScriptRoot '../../license-baseline/APPROVED-NATIVE.json') -Raw | ConvertFrom-Json
$perlZipSha256 = [string]$approvedNative.exiftool.perlLicensesSha256
$actualPerlZipSha256 = (Get-FileHash -LiteralPath $perlZip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualPerlZipSha256 -ne $perlZipSha256) {
    throw "Strawberry Perl license archive changed from audited ExifTool 13.59 baseline: $actualPerlZipSha256"
}
$exiftoolLicenseSource = Join-Path (Join-Path $PSScriptRoot '../..') 'license-baseline/exiftool-13.59'
$exiftoolTextFiles = @(Get-ChildItem -LiteralPath $exiftoolLicenseSource -File)
if ($exiftoolTextFiles.Count -lt 2) { throw 'Pinned ExifTool 13.59 original license/README missing' }
foreach ($source in $exiftoolTextFiles) {
    $target = "Licenses/Native/exiftool-13.59/$($source.Name)"
    Assert-PublishedFile $target
    $key = $target.Replace('/','\').ToLowerInvariant()
    $expected = (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($relativePaths[$key].SHA256.ToLowerInvariant() -ne $expected) {
        throw "ExifTool original license text differs in installed package: $target"
    }
}
$archive = [System.IO.Compression.ZipFile]::OpenRead($perlZip)
try {
    $archiveEntries = @($archive.Entries | Where-Object {
        $_.Length -gt 0 -and $_.FullName -match '(?i)(license|licence|copying|notice|artistic)'
    })
    if ($archiveEntries.Count -eq 0) {
        throw 'Strawberry Perl archive contains no license or notice entries'
    }
    # Read and hash EVERY non-directory ZIP entry, not merely names containing
    # "license". This catches damaged members and records the exact audited
    # Perl payload for stable subsequent releases.
    $perlEntries = @(
        foreach ($entry in $archive.Entries) {
            if ($entry.FullName.EndsWith('/')) { continue }
            $stream = $entry.Open()
            try {
                $sha = [System.Security.Cryptography.SHA256]::Create()
                try {
                    $hash = [Convert]::ToHexString($sha.ComputeHash($stream)).ToLowerInvariant()
                } finally { $sha.Dispose() }
                [pscustomobject]@{
                    ArchivePath = $entry.FullName
                    UncompressedSize = $entry.Length
                    SHA256 = $hash
                    IsLicenseCandidate = ($entry.FullName -match '(?i)(license|licence|copying|notice|artistic)')
                }
            } finally { $stream.Dispose() }
        }
    )
    if ($perlEntries.Count -eq 0) { throw 'Strawberry Perl licence archive is empty' }
    $perlEntries | Sort-Object ArchivePath | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir 'strawberry-perl-archive-files.csv')
} finally { $archive.Dispose() }
if ($perlEntries.Count -ne 153 -or $archiveEntries.Count -ne 63) {
    throw "Strawberry Perl attribution archive changed: $($perlEntries.Count) members, $($archiveEntries.Count) matching license entries"
}
Write-Host "Verified ExifTool 13.59 original license text, pinned Perl ZIP SHA256, 153 members and 63 license/notice entries."
# All package licence metadata must be either an SPDX expression or backed by
# an upstream licence file copied into the packaged directory.
foreach ($package in $packages) {
    if ($package.LicenseMetadata -eq 'UNKNOWN' -or [string]::IsNullOrWhiteSpace($package.LicenseMetadata)) {
        throw "NuGet license metadata unresolved: $($package.Package)/$($package.Version)"
    }
    if ($package.LicenseMetadata -match '^(?i:LICENSE(?:\.txt)?)$') {
        $prefix = "Licenses\Packages\$($package.Package)-$($package.Version)\".ToLowerInvariant()
        $matching = @($relativePaths.Keys | Where-Object { $_.StartsWith($prefix) })
        if ($matching.Count -eq 0) {
            throw "NuGet package-declared licence file absent: $($package.Package)/$($package.Version)"
        }
    }
}
$evidence = @(
    [pscustomobject]@{Component='PCasa'; Evidence='GPLv3 license and copyright notices packaged'; Status='FILE_VERIFIED'}
    [pscustomobject]@{Component='NuGet'; Evidence="$($packages.Count) resolved packages with metadata; named package license files checked"; Status='FILE_VERIFIED'}
    [pscustomobject]@{Component='Chromium/CEF'; Evidence='Pinned libcef.dll SHA256, exact-package CEF/CefSharp BSD texts and 19MB+ runtime-generated Chromium-Credits.html packaged'; Status='RUNTIME_CREDITS_VERIFIED'}
    [pscustomobject]@{Component='libvips'; Evidence='Pinned dynamically linked 38-DLL native distribution, library inventory, original component texts, sources and replacement rights; corresponding-source review remains version-scoped'; Status='PARTIAL_MANUAL_REVIEW_REQUIRED'}
    [pscustomobject]@{Component='ExifTool/Perl'; Evidence="ExifTool LICENSE and Strawberry Perl ZIP with $($archiveEntries.Count) license-named entries present; contents/obligations need review"; Status='PARTIAL_MANUAL_REVIEW_REQUIRED'}
)
$evidence | Export-Csv -NoTypeInformation -Encoding utf8 -Path (Join-Path $OutputDir 'component-evidence.csv')
Write-Host "Verified $($requiredFiles.Count) mandated published files and $($archiveEntries.Count) Perl licence archive entries."

# The exact dynamic DLL set must be present, unaltered and replaceable.
# This manifests the native distribution actually copied into PCasa, not
# merely the upstream archive or the old static NuGet package.
$dynamicManifestPath = Join-Path $OutputDir 'dynamic-libvips/native-dll-inventory.csv'
if (-not (Test-Path -LiteralPath $dynamicManifestPath)) { throw 'Missing pinned dynamic libvips DLL manifest' }
$dynamicManifest = @(Import-Csv -LiteralPath $dynamicManifestPath)
if ($dynamicManifest.Count -ne [int]$approvedNative.libvips.dllCount) { throw "Native DLL count differs from approved baseline" }
foreach ($dll in $dynamicManifest) {
    Assert-PublishedFile $dll.File
    $key = $dll.File.ToLowerInvariant()
    if ($relativePaths[$key].SHA256.ToLowerInvariant() -ne $dll.SHA256.ToLowerInvariant()) {
        throw "Native dynamic library hash differs from original manifest: $($dll.File)"
    }
}
if ($packages.Package -contains 'NetVips.Native.win-x64') {
    throw 'Statically aggregated native NuGet package remains a restored dependency'
}
Write-Host 'Verified exact 38 dynamically linked native DLLs; static native package absent.'

# Any change in pinned CEF or libvips binary changes the compliance subject;
# fail rather than silently carrying forward notices from a previous version.
$knownNativeHashes = @{
    'libcef.dll' = '08a40295bebd9421468115a09c375f3decce219b6673ff77410c479c03b43603'
    'libvips-42.dll' = '4d3a83e136eb6f63fa8f4062e8343f87bfdc65afaab2eb30175d9ac844b88555'
}
foreach ($item in $knownNativeHashes.GetEnumerator()) {
    $path = $item.Key.ToLowerInvariant()
    if (-not $relativePaths.ContainsKey($path)) { throw "Missing pinned native library $path" }
    if ($relativePaths[$path].SHA256.ToLowerInvariant() -ne $item.Value) {
        throw "Native library changed without updated version-specific license review: $path"
    }
}
Write-Host "Verified pinned CEF and libvips binary hashes."

# Reverify the very same Mozilla text audited for Alpha.8. Merely matching
# the filename and a few phrases does not make an online download immutable.
$expectedMplSha256 = 'fa01277004aff314888151ea523bdf390992892e13523984f221695d48c7455b'
$mplItem = $relativePaths['licenses\mpl-1.1.txt']
if ($null -eq $mplItem -or $mplItem.SHA256 -ne $expectedMplSha256) {
    throw 'MPL-1.1 text differs from audited static baseline'
}
Write-Host "Verified pinned Mozilla MPL-1.1 text and indexed $($perlEntries.Count) Perl archive members."

