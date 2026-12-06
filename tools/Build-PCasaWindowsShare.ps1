param(
    [Parameter(Mandatory=$true)][string]$Source,
    [Parameter(Mandatory=$true)][string]$Output
)
$ErrorActionPreference = 'Stop'
$sourcePath = (Resolve-Path -LiteralPath $Source).Path
$outputPath = [System.IO.Path]::GetFullPath($Output)
$directory = Split-Path -Parent $outputPath
New-Item -ItemType Directory -Force -Path $directory | Out-Null
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) {
    throw 'Visual Studio C++ Build Tools and the Windows SDK are required to build the Windows share adapter.'
}
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'No x64 Visual C++ build tools found.' }
$developerCommand = Join-Path ($vs | Select-Object -First 1) 'Common7/Tools/VsDevCmd.bat'
if (-not (Test-Path -LiteralPath $developerCommand)) { throw 'Visual Studio developer environment missing.' }
# The helper is application source, not a downloaded native binary. Use the
# installed Windows SDK headers and import libraries. The x64 CRT is linked
# into the helper; no separate SDK projection assemblies are shipped.
$env:PCASA_SHARE_VS = $developerCommand
$env:PCASA_SHARE_SOURCE = $sourcePath
$env:PCASA_SHARE_OUTPUT = $outputPath
$batch = Join-Path $directory 'build-windows-share.cmd'
@'
@echo off
call "%PCASA_SHARE_VS%" -no_logo -arch=x64 -host_arch=x64
if errorlevel 1 exit /b %errorlevel%
cl.exe /nologo /std:c++20 /utf-8 /EHsc /O2 /MT /LD /DWIN32_LEAN_AND_MEAN /DNOMINMAX /I"%WindowsSdkDir%Include\%WindowsSDKVersion%cppwinrt" /Fo:WindowsShare.obj "%PCASA_SHARE_SOURCE%" /link /OUT:"%PCASA_SHARE_OUTPUT%" /IMPLIB:PCasa.WindowsShare.lib windowsapp.lib user32.lib
exit /b %errorlevel%
'@ | Set-Content -LiteralPath $batch -Encoding ASCII
Push-Location $directory
try {
    & $env:ComSpec /d /c build-windows-share.cmd
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $outputPath)) {
        throw 'Windows share adapter compilation failed.'
    }
} finally {
    Pop-Location
    Remove-Item Env:PCASA_SHARE_VS,Env:PCASA_SHARE_SOURCE,Env:PCASA_SHARE_OUTPUT -ErrorAction SilentlyContinue
}
