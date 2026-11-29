param([Parameter(Mandatory=$true)][string]$Destination)
$ErrorActionPreference = 'Stop'
$manifest = Get-Content -Raw (Join-Path $PSScriptRoot '../assets/face-models/manifest.json') | ConvertFrom-Json
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
foreach ($file in $manifest.files) {
    $target = Join-Path $Destination $file.name
    if ((Test-Path -LiteralPath $target) -and
        (Get-Item -LiteralPath $target).Length -eq $file.size -and
        (Get-FileHash -LiteralPath $target -Algorithm SHA384).Hash -eq $file.sha384) { continue }
    $temp = $target + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        Invoke-WebRequest -Uri $file.url -OutFile $temp
        if ((Get-Item -LiteralPath $temp).Length -ne $file.size -or
            (Get-FileHash -LiteralPath $temp -Algorithm SHA384).Hash -ne $file.sha384) {
            throw "Model integrity check failed: $($file.name)"
        }
        Move-Item -LiteralPath $temp -Destination $target -Force
    } finally {
        if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
    }
}
Write-Output "Verified six Intel Open Model Zoo FP32 files."
