param([Parameter(Mandatory=$true)][string]$PublishDir)
$ErrorActionPreference = 'Stop'
# Fixed upstream source, not a downloaded opaque decoder binary.
# No optional RawSpeed, DNG SDK, JPEG or LCMS redistributions enabled.
$version = '0.22.3'
$sha = '789f3c33466210a1a0907f747a97c715d21bbf4af712f257fcbbd90111b227e4'
$url = "https://www.libraw.org/data/LibRaw-$version.tar.gz"
$work = Join-Path $env:RUNNER_TEMP ("pcasa-libraw-" + [guid]::NewGuid().ToString('N'))
$dest = Join-Path ([System.IO.Path]::GetFullPath($PublishDir)) 'raw-decoder'
$licenses = Join-Path ([System.IO.Path]::GetFullPath($PublishDir)) "Licenses/Native/libraw-$version"
New-Item -ItemType Directory -Force -Path $work,$dest,$licenses | Out-Null
try {
    $archive = Join-Path $work "LibRaw-$version.tar.gz"
    Invoke-WebRequest -Uri $url -OutFile $archive
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant() -ne $sha) {
        throw 'LibRaw source archive differs from the pinned checksum.'
    }
    & tar.exe -xzf $archive -C $work
    if ($LASTEXITCODE -ne 0) { throw 'LibRaw extraction failed.' }
    $source = Join-Path $work "LibRaw-$version"
    New-Item -ItemType Directory -Force -Path (Join-Path $source 'bin'),(Join-Path $source 'lib'),(Join-Path $source 'object') | Out-Null
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $vs) { throw 'Visual Studio x64 compiler not found.' }
    $env:PCASA_RAW_VS = Join-Path ($vs | Select-Object -First 1) 'Common7/Tools/VsDevCmd.bat'
    $env:PCASA_RAW_BRIDGE = (Resolve-Path (Join-Path $PSScriptRoot '../src/PCasa.App/Native/RawDecode.cpp')).Path
    $env:PCASA_RAW_OUT = Join-Path $dest 'PCasa.RawDecode.exe'
    @'
@echo off
call "%PCASA_RAW_VS%" -no_logo -arch=x64 -host_arch=x64
if errorlevel 1 exit /b %errorlevel%
nmake.exe /nologo /f Makefile.msvc bin\libraw.dll
if errorlevel 1 exit /b %errorlevel%
cl.exe /nologo /EHsc /O2 /MD /I. "%PCASA_RAW_BRIDGE%" lib\libraw.lib /Fe:"%PCASA_RAW_OUT%"
exit /b %errorlevel%
'@ | Set-Content -LiteralPath (Join-Path $source 'pcasa-build.cmd') -Encoding ASCII
    Push-Location $source
    try {
        & $env:ComSpec /d /c pcasa-build.cmd
        if ($LASTEXITCODE -ne 0) { throw 'LibRaw/PCasa RAW bridge compilation failed.' }
    } finally { Pop-Location }
    Copy-Item -LiteralPath (Join-Path $source 'bin/libraw.dll') -Destination $dest
    Copy-Item -LiteralPath $archive -Destination $licenses
    Copy-Item -LiteralPath (Join-Path $source 'LICENSE.LGPL') -Destination $licenses
    Copy-Item -LiteralPath $env:PCASA_RAW_BRIDGE -Destination $licenses
    @"
LibRaw $version, distributed under LGPL-2.1.
Unmodified source: $url
Source SHA256: $sha
The replaceable dynamic library is raw-decoder/libraw.dll.
The exact upstream source archive and PCasa bridge source are included.
Build: nmake /f Makefile.msvc bin\libraw.dll with Visual Studio x64, then compile RawDecode.cpp against lib/libraw.lib.
"@ | Set-Content -LiteralPath (Join-Path $licenses 'README.txt') -Encoding utf8

    # Synthetic reduced-preview DNG; no user photos are included.
    $fixture = Join-Path $work 'fixture.dng'
    $output = Join-Path $work 'decoded.ppm'
    python (Join-Path $PSScriptRoot 'generate-raw-viewer-fixture.py') $fixture
    if ($LASTEXITCODE -ne 0) { throw 'RAW regression fixture generation failed.' }
    $before = (Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash
    & (Join-Path $dest 'PCasa.RawDecode.exe') $fixture $output
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $output)) {
        throw 'Packaged LibRaw failed to decode the synthetic DNG.'
    }
    python -c "import sys; from PIL import Image; im=Image.open(sys.argv[1]); im.load(); assert im.width >= 780 and im.height >= 580, im.size" $output
    if ($LASTEXITCODE -ne 0) { throw 'RAW fallback returned the reduced preview instead of sensor pixels.' }
    if ((Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash -ne $before) {
        throw 'RAW decoder modified the source.'
    }
    Write-Host "PASS: LibRaw viewer bridge decoded full sensor pixels; source unchanged."
    if ($env:GITHUB_ACTIONS -eq 'true') {
        $publish = [System.IO.Path]::GetFullPath($PublishDir)
        $oldPath = $env:PATH
        $oldExif = $env:PCASA_EXIFTOOL_PATH
        $oldDecoder = $env:PCASA_RAW_DECODER_PATH
        try {
            $env:PATH = "$publish;$oldPath"
            $env:PCASA_EXIFTOOL_PATH = Join-Path $publish 'exiftool/exiftool.exe'
            $env:PCASA_RAW_DECODER_PATH = Join-Path $dest 'PCasa.RawDecode.exe'
            dotnet run --project (Join-Path $PSScriptRoot '../tests/PCasa.WindowSmokeTests/PCasa.WindowSmokeTests.csproj') --configuration Release -- --raw-viewer-smoke $fixture
            if ($LASTEXITCODE -ne 0) { throw 'RAW viewer integration regression failed.' }
        } finally {
            $env:PATH = $oldPath
            $env:PCASA_EXIFTOOL_PATH = $oldExif
            $env:PCASA_RAW_DECODER_PATH = $oldDecoder
        }
    }
} finally {
    Remove-Item Env:PCASA_RAW_VS,Env:PCASA_RAW_BRIDGE,Env:PCASA_RAW_OUT -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
