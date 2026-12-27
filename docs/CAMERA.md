**English** | [简体中文](CAMERA.zh-CN.md)

# Using the phone as a camera

The phone's picture becomes a virtual camera on the PC. It is called **LisTalkCam**, and meeting, streaming and recording apps list it next to real cameras.

## Switch it on

1. Pair and connect the phone.
2. On the card of the connected PC on the phone, switch on **Camera → PC**. The first time Android asks for the camera permission. The switch of the same name on the PC does it too; then tap **Allow** on the phone.
3. In the meeting app, OBS or the browser, pick **LisTalkCam** as the camera. If it is not in the list, close that app and open it again.

Lens and quality are switched on the phone. Held sideways, the phone fills the picture; held upright, there are black bars at the sides. The picture is never stretched.

## Good to know

- The app has to stay on the phone's screen. Sharing stops when you switch to another app, lock the phone or lose the connection.
- The camera on the phone only ever opens after a tap on the phone.
- On a slow network the picture gets coarser and less fluent by itself, so that the sound keeps going.
- LisTalkCam is a DirectShow camera. The Camera app of Windows, and programs run as administrator, do not see it.
- It needs no driver and no administrator rights. It is registered for your Windows user only; **Use as a camera in other apps** in Settings removes it.
- While the phone's camera is off, LisTalkCam shows a notice instead of a picture.

## No picture?

Check that both ends show the connection. Then look below **Camera → PC** on the phone: a missing permission, another app using the camera, or having left the app are named there.

How it works is described in the [protocol](../PROTOCOL.md#camera) and the [architecture](ARCHITECTURE.md).
