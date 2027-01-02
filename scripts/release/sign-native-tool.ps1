param(
    [Parameter(Mandatory, Position=0)][string]$Path,
    [switch]$Verify
)
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Path
if ($file.Name -cne 'sunder-native.exe' -or $file.LinkType) { throw 'Expected the standalone package tool.' }
if (!$Verify) {
    if ((Get-FileHash $file.FullName -Algorithm SHA256).Hash -ine $env:SDK_UNSIGNED_SHA256) {
        throw 'The verified signing input changed.'
    }
    $root = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    $signtool = Get-ChildItem -Path "$root\10.*\x64\signtool.exe" -File |
        Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
    if (!$signtool) { throw 'Missing Windows SDK signing tool.' }
    & $signtool.FullName sign /fd SHA256 /td SHA256 /tr http://timestamp.acs.microsoft.com `
        /dlib $env:DLIB_PATH /dmdf $env:METADATA_PATH $file.FullName
    if ($LASTEXITCODE -ne 0) { throw 'Windows signing failed.' }
    & $signtool.FullName verify /pa /all /tw $file.FullName
    if ($LASTEXITCODE -ne 0) { throw 'Windows signature or timestamp verification failed.' }
}
$signature = Get-AuthenticodeSignature -LiteralPath $file.FullName
if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or !$signature.TimeStamperCertificate) {
    throw 'Expected a trusted, timestamped Authenticode signature.'
}
# The signing service rotates short-lived certificates. Verify the publisher's
# encoded subject in both jobs, independently of locale and certificate serial.
$policy = Get-Content "$PSScriptRoot/../../eng/release/tooling.json" -Raw | ConvertFrom-Json
$subject = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($signature.SignerCertificate.SubjectName.RawData))
if ($subject -ine $policy.windowsPublisherSubjectSha256 -or
    ($env:WINDOWS_PUBLISHER_SUBJECT -and $signature.SignerCertificate.Subject -cne $env:WINDOWS_PUBLISHER_SUBJECT)) {
    throw 'Unexpected Windows publisher.'
}
if (!$Verify) {
    $digest = (Get-FileHash $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "signed=$digest" >> $env:GITHUB_OUTPUT
}
