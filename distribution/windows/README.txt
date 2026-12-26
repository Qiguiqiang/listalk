LisTalkCam for Windows
======================

Turns your Android phone into this PC's camera, microphone and speaker.
Windows 11, 64-bit. Nothing to install: no setup, no driver, no .NET.
The phone needs LisTalkCam too, from the same release:
https://github.com/Qiguiqiang/listalk/releases/latest

Start
-----
1. Quit an older version from its tray icon. Unpack this ZIP into a folder of its own and run
   LisTalkCam.exe. It has no publisher signature, so Windows may ask first. If your company's
   policy blocks it, ask your administrator; do not switch protection off.
2. Open LisTalkCam on the phone and tap this PC in the list, scan its QR code or type the pairing
   code. Phones paired with 3.1 or older have to be paired once more.
3. If the app says that Windows Firewall blocks phones, press Allow there.

Camera
------
Switch on "Camera -> PC" on the phone, then pick "LisTalkCam" as the camera in your meeting or
streaming app. If it is not in the list, restart that app. The Camera app of Windows and programs
run as administrator do not see it.

Microphone in other apps
------------------------
Needs a virtual sound card such as VB-CABLE. Without one you still hear the phone on the output
you choose.

Remove
------
In Settings, switch off "Use as a camera in other apps" and "Start on login", quit from the tray
icon, then delete the folder. Settings, pairings and logs are in %LOCALAPPDATA%\LisTalkCam.
