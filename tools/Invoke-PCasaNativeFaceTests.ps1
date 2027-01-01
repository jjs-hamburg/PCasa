[CmdletBinding()]
param(
  [string]$RuntimeDirectory = $env:PCASA_FACE_RUNTIME_TEST_DIR,
  [string]$ModelDirectory = $env:PCASA_FACE_MODEL_TEST_DIR
)

$ErrorActionPreference = 'Stop'
# Windows must supply the exact installed runtime; Linux uses the pinned
# wheel loader configured by configure_face_ci_runtime.py (LD_LIBRARY_PATH).
# Match IntelFacePipelineTests.RunNative's platform contract.
if (($IsWindows -or $RuntimeDirectory) -and
    (-not $RuntimeDirectory -or -not (Test-Path -LiteralPath $RuntimeDirectory -PathType Container))) {
  throw 'Missing native face runtime directory.'
}
if (-not $ModelDirectory -or -not (Test-Path -LiteralPath $ModelDirectory -PathType Container)) {
  throw 'Missing native face model directory.'
}

# Keep the hosted Windows runner workaround in one place. Both the acquired
# runtime test and the installed-payload test execute the same three models.
# Scope the environment to this test process; do not modify PCasa's runtime,
# the packaged files or persistent Windows settings.
$settings = @{
  PCASA_FACE_MODEL_TEST_DIR = (Resolve-Path -LiteralPath $ModelDirectory).Path
}
if ($RuntimeDirectory) {
  $settings['PCASA_FACE_RUNTIME_TEST_DIR'] = (Resolve-Path -LiteralPath $RuntimeDirectory).Path
}
if ($IsWindows) {
  Get-CimInstance Win32_Processor | Select-Object Name, Manufacturer, NumberOfLogicalProcessors | Format-List
  # Hosted Windows VMs can advertise AMX with no usable tile palette
  # (actions/runner-images#14483, oneDNN#5689). AVX512_CORE is an ISA ceiling,
  # not a requirement; all real inference and loaded-module checks still run.
  $settings['ONEDNN_MAX_CPU_ISA'] = 'AVX512_CORE'
  $settings['DNNL_MAX_CPU_ISA'] = 'AVX512_CORE'
  $settings['ONEDNN_VERBOSE'] = '1'
  Write-Host 'Windows native CI: oneDNN ISA ceiling AVX512_CORE (no AMX).'
}
$previous = @{}
try {
  foreach ($name in $settings.Keys) {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    [Environment]::SetEnvironmentVariable($name, $settings[$name], 'Process')
  }
  $project = Join-Path $PSScriptRoot '../tests/PCasa.CoreTests/PCasa.CoreTests.csproj'
  $assembly = Join-Path $PSScriptRoot '../tests/PCasa.CoreTests/bin/Release/net10.0/PCasa.CoreTests.dll'
  if ($RuntimeDirectory) {
    Write-Host "Native runtime: $($settings['PCASA_FACE_RUNTIME_TEST_DIR'])"
  } else {
    Write-Host "Native runtime: platform loader (LD_LIBRARY_PATH=$env:LD_LIBRARY_PATH)"
  }
  Write-Host "Native models: $($settings['PCASA_FACE_MODEL_TEST_DIR'])"
  dotnet build $project --configuration Release
  if ($LASTEXITCODE -ne 0) { throw "Native face test build failed (exit code $LASTEXITCODE)." }
  dotnet $assembly --native-face
  if ($LASTEXITCODE -ne 0) { throw "Native face test failed (exit code $LASTEXITCODE)." }
} finally {
  foreach ($name in $previous.Keys) {
    [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process')
  }
}
