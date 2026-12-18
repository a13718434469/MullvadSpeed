param([int[]] $Pages = @(0,1,2,3))
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_HOME = $PSScriptRoot
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:NUGET_PACKAGES = Join-Path $PSScriptRoot 'packages'
$project = Join-Path $PSScriptRoot 'CitySmoke.csproj'
$published = Join-Path $PSScriptRoot '..\publish'
$test = Join-Path $PSScriptRoot 'bin\Release\net6.0-windows'
$dotnetRoot = Split-Path -Parent (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$packs = Join-Path $dotnetRoot 'packs'
if (-not (Test-Path -LiteralPath $packs -PathType Container)) { throw 'Local .NET reference packs not found' }
dotnet build $project -c Release "-p:RestoreSources=$packs" --nologo
if ($LASTEXITCODE -ne 0) { throw 'Offline UI build failed' }
foreach ($name in 'MullvadSpeed.dll','MullvadSpeed.Core.dll') {
    $dll = Join-Path $published $name
    $copy = Join-Path $test $name
    Copy-Item -LiteralPath $dll -Destination $copy -Force
    if ((Get-FileHash -LiteralPath $dll).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) { throw 'Assembly mismatch' }
}
$results = dotnet (Join-Path $test 'CitySmoke.dll') @Pages
$results
if ($LASTEXITCODE -ne 0) { throw 'Offline UI checks failed' }
$results | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'offline-sprint-ui-output.txt') -Encoding utf8
