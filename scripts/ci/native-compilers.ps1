$ErrorActionPreference = 'Stop'
$architecture = switch ($env:RUNNER_ARCH) {
    'ARM64' { 'arm64' }
    'X64' { 'x64' }
    default { throw 'Expected a native x64 or ARM64 Windows runner.' }
}
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$install = & $vswhere -latest -products '*' -property installationPath
if ($LASTEXITCODE -ne 0 -or !$install) { throw 'Missing Visual Studio C/C++ toolchain.' }
$dev = Join-Path $install 'Common7\Tools\VsDevCmd.bat'
$vars = & $env:ComSpec /d /s /c "`"`"$dev`" -no_logo -arch=$architecture -host_arch=$architecture && set`""
if ($LASTEXITCODE -ne 0) { throw 'Could not select the native C and C++ compilers.' }
foreach ($line in $vars) {
    $name, $value = $line -split '=', 2
    if ($name -in @('Path', 'INCLUDE', 'LIB', 'LIBPATH', 'VCToolsInstallDir', 'VCInstallDir', 'VSInstallDir',
                   'WindowsSdkDir', 'WindowsSDKVersion', 'UniversalCRTSdkDir', 'UCRTVersion')) {
        [Environment]::SetEnvironmentVariable($name, $value)
        "$name=$value" >> $env:GITHUB_ENV
    }
}
$compiler = (Get-Command cl.exe -CommandType Application).Source
if ($compiler -notlike "*\Host$architecture\$architecture\cl.exe") { throw "Unexpected MSVC target: $compiler" }
foreach ($name in 'clang.exe', 'clang++.exe', 'wasm-ld.exe', 'ninja.exe', 'rc.exe', 'cl.exe', 'link.exe') {
    (Get-Command $name -CommandType Application).Source
}
"CC=cl.exe" >> $env:GITHUB_ENV
"CXX=cl.exe" >> $env:GITHUB_ENV
