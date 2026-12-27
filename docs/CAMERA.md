**English** | [简体中文](CAMERA.zh-CN.md)

# Using the phone as a camera

The phone's picture becomes a virtual camera on the PC. It is called **LisTalkCam**, and the Camera app of Windows, Teams, OBS, browsers and all other apps list it next to real cameras.

## Switch it on

1. Pair and connect the phone.
2. **The first time, press Install below the picture on the PC.** Windows asks for an administrator once, and it takes a few seconds.
3. On the card of the connected PC on the phone, switch on **Camera → PC**. The first time Android asks for the camera permission. The switch of the same name on the PC does it too; then tap **Allow** on the phone.
4. In the app that needs the picture, pick **LisTalkCam** as the camera. Windows adds “(Windows Virtual Camera)” to the name. If it is not in the list, close that app and open it again.

Lens and quality are switched on the phone. Held sideways, the phone fills the picture; held upright, there are black bars at the sides. The picture is never stretched.

## Good to know

- **Leave the app and the picture goes on in a small window** above your other apps. Close that window to switch the camera off. With the screen locked, or on a phone without such windows, the camera goes on as well, and the notification of LisTalkCam says so and can switch it off. Some phones take the camera away from every app once the screen is off.
- Sharing stops when the connection is lost.
- The camera on the phone only ever opens after a tap on the phone.
- On a slow network the picture gets coarser and less fluent by itself, so that the sound keeps going.
- LisTalkCam is on the list while the app is running on the PC. While the phone's camera is off, it shows a notice instead of a picture.
- One app at a time can use it, as with any webcam.
- It belongs to your Windows user. Other accounts on the PC do not get the picture.

## Several phones

Each phone has a camera of its own: **LisTalkCam**, **LisTalkCam 2** and so on, up to four. The card of the phone says which one, on both ends, and a phone keeps its place. Only while the phone of the first camera is not connected does another one take over LisTalkCam, so a meeting that has chosen it keeps its picture.

This needs the virtual camera from step 2, and with it Windows 11. Otherwise the picture of one phone reaches other apps, and the others are only shown in LisTalkCam.

## What Install does

It puts one small file into `C:\Program Files\LisTalkCam` and registers it with the camera service of Windows. There is no driver, and later versions of the app normally do not need it again. **Settings → Camera → Virtual camera → Remove** takes it away.

Without it, LisTalkCam still appears in many meeting and streaming apps. The Camera app of Windows, and programs run as administrator, do not see it then.

## No picture?

Check that both ends show the connection. Then look below **Camera → PC** on the phone, where a missing permission or another app using the camera is named. If the PC says that desktop apps may not use the camera, allow it in Windows under **Settings → Privacy & security → Camera**.

Windows can let several apps use a camera at the same time (Advanced camera options). With that switched on, other apps may stop getting a picture. Restart LisTalkCam on the PC to get it back.

How it works is described in the [protocol](../PROTOCOL.md#camera) and the [architecture](ARCHITECTURE.md).
