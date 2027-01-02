# Stage the actual Browser check's installed files once. Verify the same files
# before signing, including the bytes inside the target RID's Supervisor.
[CmdletBinding(DefaultParameterSetName = 'Verify')]
param(
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory, ParameterSetName = 'Stage')][string]$PublishRoot,
    [Parameter(ParameterSetName = 'Verify')][string]$Assembly
)
$ErrorActionPreference = 'Stop'
$hostRoot = (Resolve-Path "$PSScriptRoot/../../languages/csharp/dotnet/host").Path
$root = [IO.Path]::GetFullPath($Root)
if ($PublishRoot) {
    # Evaluate the production resource list. The Desktop bootstrap comes from
    # source, while the hosted bootstrap, service worker and site config stay out.
    $site = (Resolve-Path -LiteralPath $PublishRoot).Path
    $project = "$hostRoot/Sunder.Host.Supervisor/Sunder.Host.Supervisor.csproj"
    $result = & dotnet msbuild $project -nologo -p:Configuration=Release "-p:SunderDesktopShellRoot=$site" -getItem:EmbeddedResource
    if ($LASTEXITCODE) { throw 'Could not evaluate the installed Desktop resources.' }
    New-Item -ItemType Directory -Path $root | Out-Null
    foreach ($item in ($result | ConvertFrom-Json).Items.EmbeddedResource) {
        if ($item.LogicalName -cnotlike 'Desktop/*') { continue }
        $relative = $item.LogicalName.Substring(8)
        if ($relative -cnotmatch '^(?:[a-zA-Z0-9_-][a-zA-Z0-9_.-]*/)*[a-zA-Z0-9_-][a-zA-Z0-9_.-]*$') {
            throw 'Invalid Desktop resource name.'
        }
        $target = Join-Path $root $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
        [IO.File]::Copy($item.FullPath, $target)
    }
}

$files = [Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($item in Get-ChildItem -LiteralPath $root -Recurse -Force) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked Desktop resource.' }
    if ($item.PSIsContainer) { continue }
    $name = [IO.Path]::GetRelativePath($root, $item.FullName).Replace('\', '/')
    if (!$item.Length -or $name -match '[\x00-\x20]') { throw 'Invalid Desktop resource.' }
    $files.Add("Desktop/$name", (Get-FileHash -LiteralPath $item.FullName -Algorithm SHA256).Hash)
}
foreach ($name in 'index.html', 'desktop.js') {
    $source = (Get-FileHash -LiteralPath "$hostRoot/Sunder.Browser/Desktop/$name").Hash
    if ($files["Desktop/$name"] -cne $source) { throw "Wrong Desktop bootstrap: $name" }
}
foreach ($pattern in 'Desktop/_framework/Sunder.Browser.*.wasm', 'Desktop/_framework/dotnet.native.*.wasm') {
    if (@($files.Keys -clike $pattern).Count -ne 1) { throw "Expected one Desktop module: $pattern" }
}
$rows = foreach ($entry in $files.GetEnumerator()) { "$($entry.Key)`0$($entry.Value)`n" }
$digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($rows -join ''))).ToLowerInvariant()
if ($PublishRoot -and $env:GITHUB_OUTPUT) {
    "desktop=$env:GITHUB_RUN_ATTEMPT-$digest" >> $env:GITHUB_OUTPUT
} elseif (!$PublishRoot -and ($env:GITHUB_ACTIONS -or $env:SUNDER_DESKTOP_ID) -and
          $env:SUNDER_DESKTOP_ID -cnotmatch "^[1-9][0-9]*-$digest$") {
    throw 'The Desktop input differs from the checked Browser output.'
}
Write-Host "Desktop: $($files.Count) files, SHA-256 $digest"
if (!$Assembly) { return }

# Read metadata without loading or executing a platform-specific assembly.
$stream = [IO.File]::OpenRead($Assembly)
try {
    $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
    $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
    $resources = $pe.GetSectionData($pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress)
    foreach ($handle in $metadata.ManifestResources) {
        $row = $metadata.GetManifestResource($handle)
        $name = $metadata.GetString($row.Name)
        if ($name -cnotlike 'Desktop/*') { continue }
        if (!$row.Implementation.IsNil -or !$files.ContainsKey($name)) { throw "Unexpected Desktop resource: $name" }
        $reader = $resources.GetReader([int]$row.Offset, $resources.Length - $row.Offset)
        $bytes = $reader.ReadBytes($reader.ReadInt32())
        if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -cne $files[$name]) {
            throw "Changed embedded Desktop resource: $name"
        }
        [void]$files.Remove($name)
    }
    if ($files.Count) { throw "Missing embedded Desktop resources: $($files.Keys -join ', ')" }
    Write-Host 'The bundled Supervisor contains the complete verified Desktop client.'
} finally {
    if ($pe) { $pe.Dispose() }
    $stream.Dispose()
}
