# Builds both virtual cameras into their bin folders, where LisTalkCam.csproj picks them up, and
# checks them. Needs Visual Studio (or its Build Tools) with the C++ workload. Changes nothing
# outside this folder.
$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) { throw 'Visual Studio with the C++ workload is required.' }
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw 'The C++ workload is missing from Visual Studio.' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvarsall.bat'

$common = 'ole32.lib uuid.lib advapi32.lib gdi32.lib user32.lib'
$directShow = @{ Folder = 'DirectShowCamera'; Source = 'Camera'; Dll = 'LisTalkCamera'; Libs = "strmiids.lib $common"; CheckLibs = '' }
# Windows' camera service is a 64-bit program, whatever the app that uses the camera is.
$system = @{ Folder = 'SystemCamera'; Source = 'Source'; Dll = 'LisTalkCamSystem'
    Libs = "mfplat.lib mfsensorgroup.lib mfuuid.lib $common"; CheckLibs = 'mf.lib mfreadwrite.lib' }

foreach ($t in @(@{ Arch = 'x64'; Bits = 64; What = $directShow }, @{ Arch = 'x64_x86'; Bits = 32; What = $directShow },
        @{ Arch = 'x64'; Bits = 64; What = $system })) {
    $c = $t.What
    $dir = Join-Path $PSScriptRoot $c.Folder
    $obj = Join-Path $dir "bin\obj$($t.Bits)"
    New-Item -ItemType Directory -Force $obj | Out-Null
    $flags = '/nologo /std:c++17 /utf-8 /EHsc /MT /O2 /W4 /DUNICODE /D_UNICODE'
    $dll = "..\$($c.Dll)$($t.Bits).dll"
    $steps = @(
        "call `"$vcvars`" $($t.Arch) >nul"
        "cd /d `"$obj`""
        "cl $flags /guard:cf /LD `"$dir\$($c.Source).cpp`" /link /guard:cf `"/DEF:$dir\$($c.Source).def`" `"/OUT:$dll`" $($c.Libs)"
        "cl $flags `"$dir\$($c.Source)Checks.cpp`" /link /OUT:$($c.Source)Checks.exe $($c.Libs) $($c.CheckLibs)"
        "$($c.Source)Checks.exe $dll"
    )
    # Through a file: Windows PowerShell mangles quotes inside native arguments.
    $script = Join-Path $obj 'build.cmd'
    Set-Content -LiteralPath $script -Encoding Oem -Value (@('@echo off') + ($steps | ForEach-Object { "$_ || exit /b 1" }))
    cmd /d /c $script
    if ($LASTEXITCODE) { throw "$($c.Folder), $($t.Bits)-bit: build or check failed" }
}
Get-ChildItem -Path (Join-Path $PSScriptRoot '*Camera\bin\*.dll') | Format-Table Name, Length
