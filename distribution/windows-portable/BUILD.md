# Windows portable preview

This source flavor is opt-in and does not edit the installed-client manifest. Use .NET SDK **10.0.405** for the 3.2.0 preview (included runtime **10.0.16**), Python 3, and the usual git checkout. Neither a WDK nor signing material is used for this user-mode build.

From the repository root, in a shell with dotnet on PATH:
```sh
dotnet restore windows-native/AirBridge -p:LisTalkPortablePreview=true -p:NuGetAuditMode=all -p:TreatWarningsAsErrors=true
dotnet publish windows-native/AirBridge -c Release -p:LisTalkPortablePreview=true --no-restore -o out/portable-win
python distribution/windows-portable/package.py --exe out/portable-win/AirBridge.exe --deps windows-native/AirBridge/bin/Release/net10.0-windows10.0.19041.0/win-x64/AirBridge.deps.json --packages "$HOME/.nuget/packages" --output LisTalk-Windows-x64-Portable-Preview-v3.2.0.zip
```
Use the actual NuGet global packages directory if overridden. Run ProductChecks and UpdateUiChecks with `-p:LisTalkPortablePreview=true`. The camera harness supports the same flag (net10.0); replay the Kotlin JPEG fixture. The ZIP is built from an explicit allowlist and checked against the **embedded** dependency manifest.

Before public release, on a disposable x64 Windows desktop/runner, extract the actual candidate and launch its noninteractive smoke:
```powershell
$p = Start-Process '.\LisTalk-Portable-Preview.exe' -ArgumentList '--preview-self-check' -Wait -PassThru
if ($p.ExitCode -ne 0) { throw "Portable smoke failed: $($p.ExitCode)" }
```
The smoke starts Avalonia's Windows platform without opening the app or bridge, checks the assembly identity, and exercises the bundled native JPEG codec. It must not be counted as phone pairing, hardware audio or a camera field test. Use two physical devices separately for that. The Windows EXE is unsigned unless a separately authorized publisher signing step is completed; do not suggest overriding organization security policy.

On the clean Windows runner the workflow separately seeds fictional installed settings and pairing records, exercises the packaged EXE’s opt-in profile persistence check and compares the old SHA-256 values before/after. It refuses a non-empty environment; do not point this test at a real user profile.
