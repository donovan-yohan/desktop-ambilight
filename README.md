# Desktop Ambilight

Desktop Ambient maps a Windows desktop to RGB lights through a local OpenRGB server. The Windows build uses .NET 8 and WinForms. Hardware support currently targets the controllers listed below.

## Set up

1. Install the .NET 8 SDK on Windows.
2. Download the portable 64-bit Windows archive for [OpenRGB 1.1](https://openrgb.org/releases.html). Extract it so the executable is at `vendor\OpenRGB\OpenRGB Windows 64-bit\OpenRGB.exe`. The app can also connect to an OpenRGB server already running on `127.0.0.1:6743`.
3. For a first run without a saved SignalRGB layout, copy `layout.example.json` to `layout.json`. This example maps the I/O cover of the X870E AORUS PRO ICE. If you already have a SignalRGB layout for that board, start with no `layout.json` to import it.
4. From the repository root, build and start the app.

```powershell
dotnet publish DesktopAmbient.csproj -c Release -o app
.\app\DesktopAmbient.exe
```

Keep the executable inside the checkout. It locates the project file, layout, and optional OpenRGB installation relative to that folder.

## Map your lights

1. Close SignalRGB and Gigabyte Control Center / RGB Fusion.
2. Choose the monitor in the top dropdown. Confirm the live preview shows the desktop you want.
3. Select an item marked `[place me]` and click **Place light**. Drag its rectangle on the preview or edit **X**, **Y**, **Width**, and **Height**.
4. Click **Start lights**. **Stop** stops colour writes and holds the last colour.

To match a fan's mounting direction, select it and click **Rotate 90°**. The preview shows the new LED positions inside its existing rectangle.

Click a mapped rectangle in the preview to select its light in the sidebar. Drag the rectangle to move it.

Uncheck **Use this zone** to turn off all LEDs in that zone while lights are running. The setting is saved. Any fans sharing that zone turn off together. Check it again to restore their screen mapping.

While lights are running, click **Identify Cosmiq** to send a fixed colour pattern to the three Cosmiq fans. Click **End Cosmiq test** to resume screen mapping for those fans. The test ends automatically after three minutes.

Moving, resizing, or rotating a light pauses output. Click **Start lights** after making changes. Minimizing hides the window in the tray. Double-click the tray icon to reopen it. Closing the window exits the app and its OpenRGB process.

The app saves placements and preferences in `layout.json`. The import reads SignalRGB settings without modifying them. Move `layout.json` aside to re-import.

## Tested hardware

- X870E AORUS PRO ICE: three ARGB chains containing 8, 56 and 24 LEDs, the I/O cover, chipset accent and 12V header.
- RTX 5090 AORUS MASTER ICE: five lighting zones, requiring manual placement.
- RAM: install the [official PawnIO driver](https://pawnio.eu/). In Desktop Ambient, click **Enable RAM** and approve the Windows administrator prompt. Then click **Start lights**. The app matches the two saved RAM positions to their detected ENE controller addresses and uses each stick's reported LED count.

An unplaced fan stays dark until you place it. Other lights on the same ARGB chain keep updating in their original wire order. The list shows each missing placement. An enabled GPU zone needs a position to follow the screen.

Only one program should control the lights. This app refuses to start output while SignalRGB or GCC / RGB Fusion is running, and pauses if one starts later.

## Capture and colours

Use **FPS** to set the target capture rate from 1 to 30. The default is 10 FPS. The app samples the 320-by-200 layout in LED wire order. Use **Brightness**, **Contrast**, **Vibrance**, and **Saturation** to adjust live output. Vibrance boosts muted colours more than strong ones. Move **Pixel blocks** right to average larger squares of the captured image. Lights mapped to the same block share its average screen colour. The preview shows the blocks and the colour adjustments. The dots show the outgoing colours after light-specific brightness and smoothing.

Open **Settings** to start Desktop Ambient with Windows, start lights automatically when the app opens, or open in the tray at sign-in. If Windows has a **Desktop Ambient RAM** task for this account, the sign-in launcher uses it for administrator access. Otherwise, use **Enable RAM** to activate RAM lighting for that session.

Enable **Turn off lights when Windows shuts down** to turn off the lights Desktop Ambient controls before a normal shutdown or restart. Leave the app running (the tray is fine). The setting is off by default and doesn't change what **Stop** does. For automatic restoration, also enable **Start with Windows** and **Start lights when the app opens**. Desktop Ambient resumes your saved screen mapping at sign-in, not the last frozen frame.

In **Settings**, use **RAM colour balance** to adjust the red, green and blue output to both RAM sticks. The **White and gray** row applies to neutral pixels and blends into **Colour** as saturation increases. When a white-balance gain would exceed 255, the app lowers all three output channels proportionally. Changes preview on the sticks while the lights are running. **Save** keeps the gains and **Cancel** restores the saved gains.

GDI compatibility capture is intended for the ordinary Windows desktop. HDR colour fidelity, protected video and exclusive fullscreen capture are not established. Monitor selection uses the Windows display name and checks bounds during capture; reconnecting or rearranging displays may require selecting the monitor again.

When Desktop Ambient launches OpenRGB, it binds the SDK server to `127.0.0.1:6743` and stores its configuration under `vendor\openrgb-config`.

The RTX 5090's legacy controller can expose overlapping outputs. The mapper sends one complete GPU frame per update. Independent fan ring and logo colours depend on the controller exposing separate outputs.

## Verify a build

Close the app before rebuilding. Run these commands from the repository root.

```powershell
dotnet publish DesktopAmbient.csproj -c Release -o app
dotnet app\DesktopAmbient.dll --verify
dotnet app\DesktopAmbient.dll --capture-test
```

`--verify` checks layout, wire order, and colour processing without opening OpenRGB or importing SignalRGB settings. `--capture-test` briefly displays a four-colour test window and verifies the live capture. The app writes reports under `verification`.

## Dependencies

- [OpenRGB 1.1 portable Windows release](https://openrgb.org/releases.html), used as a separate hardware-control process.
- [OpenRGB.NET 3.1.1](https://github.com/diogotr7/OpenRGB.NET), MIT, used for the local SDK connection.
