param([switch]$Test, [switch]$Publish)

$ErrorActionPreference = 'Stop'
$sdk = Join-Path $env:LOCALAPPDATA 'MkvPrepDev\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $sdk)) {
    $sdk = (Get-Command dotnet -ErrorAction Stop).Source
}

Push-Location $PSScriptRoot
try {
    & $sdk build MkvPrep.sln -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Falló la compilación.' }
    if ($Test) {
        & $sdk run --project tests/MkvPrep.Tests -c Release --no-build
        if ($LASTEXITCODE -ne 0) { throw 'Fallaron las pruebas de integración.' }
    }
    if ($Publish) {
        $output = Join-Path $PSScriptRoot 'artifacts\MkvPrep-win-x64'
        & $sdk publish src/MkvPrep.App/MkvPrep.App.csproj -c Release -r win-x64 --self-contained false -o $output
        if ($LASTEXITCODE -ne 0) { throw 'Falló la publicación.' }
        foreach ($tool in @('experimental-eac3', 'experimental-joc')) {
            $experimental = Join-Path $PSScriptRoot "tools\$tool"
            if (Test-Path -LiteralPath $experimental) {
                $toolOutput = Join-Path $output "tools\$tool"
                New-Item -ItemType Directory -Force -Path $toolOutput | Out-Null
                Get-ChildItem -LiteralPath $experimental | Copy-Item -Destination $toolOutput -Recurse -Force
            }
        }
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $output -Force
        $noticeFolder = Join-Path $output 'licenses'
        New-Item -ItemType Directory -Force -Path $noticeFolder | Out-Null
        foreach ($notice in Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'licenses') -File) {
            Copy-Item -LiteralPath $notice.FullName -Destination $noticeFolder -Force
        }
        Write-Host "Ejecutable: $output\MkvPrep.exe"
    }
}
finally {
    Pop-Location
}
