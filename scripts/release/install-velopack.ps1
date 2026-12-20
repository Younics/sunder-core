$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$versions = python3 -B "$root/scripts/ci/metadata.py" toolchains --packaging | ConvertFrom-Json
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$temporary = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
$tools = Join-Path $temporary 'sunder-velopack'
# Apply roll-forward only to the tool shim. Product builds retain global.json.
dotnet tool install --tool-path $tools vpk --version $versions.velopack --allow-roll-forward
if ($LASTEXITCODE) { exit $LASTEXITCODE }
if ($env:GITHUB_PATH) { $tools | Out-File -FilePath $env:GITHUB_PATH -Encoding utf8 -Append }
Write-Output "Velopack installed at $tools"
