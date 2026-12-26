# Builds LisTalkCamera64.dll and LisTalkCamera32.dll into .\bin, where
# LisTalkCam.csproj picks them up, and checks both. Needs Visual Studio (or its
# Build Tools) with the C++ workload. Changes nothing outside this folder.
$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio with the C++ workload is required.' }
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'The C++ workload is missing from Visual Studio.' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvarsall.bat'
$out = Join-Path $PSScriptRoot 'bin'

foreach ($t in @(@{ Arch = 'x64'; Bits = 64 }, @{ Arch = 'x64_x86'; Bits = 32 })) {
    $obj = Join-Path $out "obj$($t.Bits)"
    New-Item -ItemType Directory -Force $obj | Out-Null
    $flags = '/nologo /std:c++17 /utf-8 /EHsc /MT /O2 /W4 /DUNICODE /D_UNICODE'
    $libs = 'strmiids.lib ole32.lib uuid.lib advapi32.lib gdi32.lib user32.lib'
    $steps = @(
        "call `"$vcvars`" $($t.Arch) >nul"
        "cd /d `"$obj`""
        "cl $flags /guard:cf /LD `"$PSScriptRoot\Camera.cpp`" /link /guard:cf `"/DEF:$PSScriptRoot\Camera.def`" `"/OUT:..\LisTalkCamera$($t.Bits).dll`" $libs"
        "cl $flags `"$PSScriptRoot\CameraChecks.cpp`" /link /OUT:CameraChecks.exe $libs"
        "CameraChecks.exe ..\LisTalkCamera$($t.Bits).dll"
    )
    # Through a file: Windows PowerShell mangles quotes inside native arguments.
    $script = Join-Path $obj 'build.cmd'
    Set-Content -LiteralPath $script -Encoding Oem -Value (@('@echo off') + ($steps | ForEach-Object { "$_ || exit /b 1" }))
    cmd /d /c $script
    if ($LASTEXITCODE) { throw "$($t.Bits)-bit build or check failed" }
}
Get-ChildItem -LiteralPath $out -Filter *.dll | Format-Table Name, Length
