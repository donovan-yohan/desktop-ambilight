# Desktop Ambilight

Desktop Ambilight matches your PC’s RGB lighting to a Windows display, a single app window, or Corner Lamp’s animation feed.

Drag a fan or LED strip over the part of the preview you want it to follow. The app samples a colour for each LED and sends the colours to a local OpenRGB server.

![Mapping preview with seven fans and a bottom LED strip over pink and gold wax. Front fan 2 is selected with resize handles.](docs/media/mapping-preview.png)

*The Windows editor with a sample layout over a still from Corner Lamp’s Sunset animation. Each dot shows the colour sampled for one LED.*

Desktop Ambilight uses .NET 8 and WinForms. See [tested hardware](#tested-hardware) for supported controllers.

## Set up

1. For a prebuilt Windows x64 ZIP, install the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) and extract the entire archive. To build from source instead, install the .NET 8 SDK and clone this repository.
2. Download the portable 64-bit Windows archive for [OpenRGB 1.1](https://openrgb.org/releases.html). Extract it so the executable is at `vendor\OpenRGB\OpenRGB Windows 64-bit\OpenRGB.exe`. The app can also connect to an OpenRGB server already running on `127.0.0.1:6743`.
3. For a first run without a saved SignalRGB layout, copy `layout.example.json` to `layout.json`. This example maps the I/O cover of the X870E AORUS PRO ICE. If you already have a SignalRGB layout for that board, start with no `layout.json` to import it.
4. In an extracted ZIP, run `app/DesktopAmbient.exe`. In a source checkout, first build it from the repository root:

```powershell
dotnet publish DesktopAmbient.csproj -c Release -o app
.\app\DesktopAmbient.exe
```

Keep `app` inside the extracted folder or source checkout. The executable uses `DesktopAmbient.csproj` to locate that folder and find its layout and optional OpenRGB installation. Corner Lamp and OpenRGB are separate programs and are not included in the ZIP.

## Map your lights

1. Close SignalRGB and Gigabyte Control Center / RGB Fusion.
2. Choose a display, **Choose a window…**, or **Corner Lamp (app only)** in the top-left source dropdown. Confirm the preview shows the intended content and shape.
3. Select an item marked `[place me]` and click **Place light**. Drag a component to move it, drag its side or corner handles to resize it, or edit **X**, **Y**, **Width**, and **Height**. Width and height are independent.
4. Click **Start lights**. **Stop** stops colour writes and holds the last colour.

To match a fan's mounting direction, select it and click **Rotate 90°**. The preview shows the new LED positions inside its existing rectangle.

The preview fits the source’s real shape, including a tall HYTE display. Use the wheel or **−**/**+** to zoom, drag empty space or middle-drag to pan, and use **Fit** to see the whole source again. Navigating does not move components, change LED sampling, or pause light output. Placements stay in the same normalized 320-by-200 coordinates used by older layouts.

Uncheck **Use this zone** to turn off all LEDs in that zone while lights are running. The setting is saved. Any fans sharing that zone turn off together. Check it again to restore their screen mapping.

### Identify a light or test its LEDs

Open **Diagnostics → Identify devices and test LEDs…** and choose a detected controller, zone, or named part of a configured header. **Identify · 3 flashes** turns the other testable controllers and LEDs off and flashes that selection once per second for three seconds. The app then restores the previous colours. Use the **LED #** field (one-based wire order) and **Red**, **Green**, **Blue**, or **White** to light just one position. An LED test restores after ten seconds, on **Stop & restore**, or when you close the dialog.

The list is based on OpenRGB's detected LED counts. It includes addressable controllers already in a per-LED Direct/Custom mode; it does not change modes or resize a header. If necessary, start your mapped lights once to configure their headers and enter Direct mode, then try again. Mirrored hardware outputs cannot be separated if OpenRGB exposes them as one LED. Desktop Ambient suspends normal output while the diagnostics dialog is open. Controllers the dialog cannot safely address are not changed.

**Diagnostics → Identify Cosmiq** is still available while lights are running. It sends the original three-fan colour pattern without blacking out other lights; **End Cosmiq test** ends it early.

Moving, resizing, or rotating a light pauses output. Click **Start lights** after making changes. Minimizing hides the window in the tray. Double-click the tray icon to reopen it. Closing the window exits the app and its OpenRGB process.

The app saves placements and preferences in `layout.json`. The import reads SignalRGB settings without modifying them. Move `layout.json` aside to re-import.

## Turn the lights on and off

Right-click the tray icon and choose **Turn lights off** or **Turn lights on**. Off blacks out the mapped LEDs and explicitly disabled zones bound by this instance, then blocks capture output until you turn it back on. It leaves unmapped LEDs alone; it does not discover or configure hardware just to turn it off. If a lighting diagnostic is open, Off ends the test and attempts to restore its temporary changes before blacking out the mapped LEDs. **Stop (hold last colour)** still stops updates without blacking out. Master Off is for the current app run; it does not change the source, layout, effects, startup, or shutdown preference.

Under **Settings → App settings…**, enable **Use a global shortcut to toggle lights**. The suggested shortcut is **Ctrl+Alt+L**, disabled by default. Pick a different combination if Windows reports that it is taken. The shortcut works with the app in the tray and is saved for your Windows account, separately from layout profiles. Toggle turns an armed or running session off; from Off or Stop it starts the saved mapping, waiting for the selected source.

For scripts, use the DLL from PowerShell. These commands only contact a running Desktop Ambient in your Windows account and sign-in session; they do not launch it or connect directly to OpenRGB. A normal terminal is sufficient when the app is running elevated under the same account.

```powershell
dotnet .\app\DesktopAmbient.dll --lights status
dotnet .\app\DesktopAmbient.dll --lights off
dotnet .\app\DesktopAmbient.dll --lights on
dotnet .\app\DesktopAmbient.dll --lights toggle
```

| Exit | Result |
| --- | --- |
| `0` | `on` (armed, possibly still waiting for a source frame), `off` (output blocked and any bound blackout confirmed by OpenRGB), or `stopped` (not armed; last colours held). |
| `2` | Bad command syntax. |
| `3` | Unavailable or no acknowledgement. If the request may have reached the app, query `status`; don't blindly retry a `toggle`. |
| `4` | `off-unconfirmed`: output is blocked, but OpenRGB blackout or diagnostic restoration could not be confirmed. |

OpenRGB readback is not a physical LED acknowledgement. Mirrored outputs that OpenRGB exposes as the same LED cannot be controlled independently. Turning the mapping back on does not resolve an unknown previous binding or a failed diagnostic restore; a later Off still reports `off-unconfirmed` for that run.

## Layout profiles

Use **Profiles** to save the working layout as a named preset or load one. A preset includes the source, positions, independent sizes, zone switches, and colour and capture settings. Loading a preset in the editor stops live output until you choose **Start lights** again. Editing the working layout does not overwrite the saved preset.

Use the DLL from PowerShell for JSON output and exit codes:

```powershell
dotnet .\app\DesktopAmbient.dll --profiles list
dotnet .\app\DesktopAmbient.dll --profiles save HYTE
dotnet .\app\DesktopAmbient.dll --profiles show HYTE
dotnet .\app\DesktopAmbient.dll --profiles put HYTE .\hyte-layout.json --replace
dotnet .\app\DesktopAmbient.dll --profiles patch HYTE .\changes.json
dotnet .\app\DesktopAmbient.dll --profiles activate HYTE
```

`save` snapshots the saved working layout. `put` imports an entire layout; an existing profile is replaced only with `--replace`. `patch` edits a saved profile without applying it to the running app. `activate` updates the working layout for next launch and requires the editor to be closed. You can also launch `DesktopAmbient.exe --profile HYTE --start` to load a profile and arm lights directly. Applying a named layout preserves startup, tray, and shutdown options.

For example, `changes.json` can adjust the brightness and only the I/O cover's vertical scale in the example layout, leaving its width and position intact:

```json
{
  "Brightness": 92,
  "Contrast": 20,
  "Groups": [{ "Id": "motherboard-io-cover", "Position": { "ScaleY": 45 } }]
}
```

Use the exact `Id` from `--profiles show` and place the group before editing individual position fields. Use `put` with a full snapshot to replace the saved source or change the component definitions.

## Tested hardware

- X870E AORUS PRO ICE: three ARGB chains containing 8, 56 and 24 LEDs, the I/O cover, chipset accent and 12V header.
- RTX 5090 AORUS MASTER ICE: five lighting zones, requiring manual placement.
- RAM: install the [official PawnIO driver](https://pawnio.eu/). In Desktop Ambient, use **Settings → Enable RAM** and approve the Windows administrator prompt. Then click **Start lights**. The app matches the two saved RAM positions to their detected ENE controller addresses and uses each stick’s reported LED count.

An unplaced fan stays dark until you place it. Other lights on the same ARGB chain keep updating in their original wire order. The list shows each missing placement. An enabled GPU zone needs a position to follow the screen.

Only one program should control the lights. This app refuses to start output while SignalRGB or GCC / RGB Fusion is running, and pauses if one starts later.

## Capture and colours

**Choose a window…** uses Windows Graphics Capture for the selected window, not a screen crop. This path needs Windows 10 version 2004 or newer and a supported Direct3D 11 adapter. A separate clock or weather window is outside that capture; text drawn within the selected window is still part of it. Minimized, protected, or unsupported windows may not deliver frames. When the selected window disappears, the last colour holds; automatic retry looks for a unique match by executable path, window class, and the saved title, with delays growing from half a second up to 15 seconds. If the title changed or two windows match, choose it again instead of having the app guess.

To light the system from the lava lamp without picking up clock/weather text, select **Corner Lamp (app only)** in the source dropdown and enable the lighting feed in the standalone Corner Lamp app. Only the [loopback feed](docs/corner-lamp-feed.md) connects the two apps. The source is the lamp's rendered scene, not the HYTE screen or window capture. Desktop widgets can sit in front of it without affecting the feed. The same placements and colour controls apply. If the feed stops or pauses, the lights hold the last frame. Corner Lamp's **Off** frame is exact black and bypasses colour adjustments and smoothing. Ambilight never switches back to desktop capture on its own; select a display explicitly to use screen capture again.

Use **FPS** to set the target capture rate from 1 to 30. The default is 10 FPS. The app samples the 320-by-200 layout in LED wire order. Use **Brightness**, **Contrast**, **Vibrance**, and **Saturation** to adjust live output. Vibrance boosts muted colours more than strong ones. **Hue shift** rotates colours from −180° to +180°; 0° leaves the existing colours alone. It applies to the mapping preview and the lights, not to the source window or the Corner Lamp itself. The working layout and named profiles save it as `HueShiftDegrees`. Move **Pixel blocks** right to average larger squares of the captured image. Lights mapped to the same block share its average screen colour. The preview shows the blocks and the colour adjustments. The dots show the outgoing colours after light-specific brightness and smoothing.

Open **Settings → App settings…** to start Desktop Ambient with Windows, start lights automatically when the app opens, or open in the tray at sign-in. If Windows has a **Desktop Ambient RAM** task for this account, the sign-in launcher uses it for administrator access. Otherwise, use **Settings → Enable RAM** to activate RAM lighting for that session. When lighting is armed, the app waits for a valid frame before binding the lighting controller. Corner Lamp can be started independently with `--feed --fullscreen --display N`; choose the correct display number for that machine. You do not need to coordinate which app starts first. This does not register Corner Lamp at sign-in or promise that a given display number will be unchanged after rearranging displays.

Enable **Turn off lights when Windows shuts down** to turn off the lights Desktop Ambient controls before a normal shutdown or restart. Leave the app running (the tray is fine). The setting is off by default and doesn't change what **Stop** does. For automatic restoration, also enable **Start with Windows** and **Start lights when the app opens**. Desktop Ambient resumes your saved screen mapping at sign-in, not the last frozen frame.

In **Settings**, use **RAM colour balance** to adjust the red, green and blue output to both RAM sticks. The **White and gray** row applies to neutral pixels and blends into **Colour** as saturation increases. When a white-balance gain would exceed 255, the app lowers all three output channels proportionally. Changes preview on the sticks while the lights are running. **Save** keeps the gains and **Cancel** restores the saved gains.

GDI compatibility capture is intended for the ordinary Windows desktop. HDR colour fidelity, protected video and exclusive fullscreen capture are not established. A selected display is remembered by its monitor interface when one is available; an older layout with just a Windows display number can be pinned by selecting the display again.

When Desktop Ambient launches OpenRGB, it binds the SDK server to `127.0.0.1:6743` and stores its configuration under `vendor\openrgb-config`.

The RTX 5090's legacy controller can expose overlapping outputs. The mapper sends one complete GPU frame per update. Independent fan ring and logo colours depend on the controller exposing separate outputs.

## Verify a build

Close the app before rebuilding. Run these commands from the repository root.

```powershell
dotnet publish DesktopAmbient.csproj -c Release -o app
dotnet app\DesktopAmbient.dll --verify
dotnet app\DesktopAmbient.dll --window-capture-test
dotnet app\DesktopAmbient.dll --capture-test
dotnet run --project tests/LightingControlTests.csproj -c Release
```

`--verify` checks layout, wire order, colour processing, diagnostics, portrait editing, profiles, source identity and retry policy, and the loopback app-frame decoder without opening OpenRGB or importing SignalRGB settings. `--lamp-feed-test <absolute path to corner-lamp.exe>` tests the Rust publisher on an isolated loopback port without touching LEDs. `--window-capture-test` uses a disposable window and a separate bright overlay to check native window capture. Run that check and the separate `--capture-test` from a signed-in Windows desktop, not SSH. Reports are written under `verification`.

`LightingControlTests` uses the pinned OpenRGB SDK and an in-process fake server on an ephemeral loopback port. It checks scoped SDK write/readback order, refused and stale output, re-arming, and shortcut/CLI parsing without touching real hardware. On macOS, run the compiled test DLL in Linux if the host's `ControlCenter` trips the app's competing-writer check. For Windows acceptance, check tray and shortcut (including a held key, a conflicting binding, disable, and restart/profile switch), then use an ordinary PowerShell against the elevated app: run `status`, `off`, `status`, `on`, and `toggle`. Check `status` again after exiting the app; it must fail without launching another instance. Verify physical blackout/resume separately with a known unmanaged LED.

`--backend-probe` and `--gpu-test` can change controller state, and `--inventory` can start OpenRGB. They require the application's writer and working-layout leases; close the running app before using them, even if its lights are off. `--diagnostic-inventory` reads an existing OpenRGB server without starting it or claiming the writer lease.

## Dependencies

- [OpenRGB 1.1 portable Windows release](https://openrgb.org/releases.html), used as a separate hardware-control process.
- [OpenRGB.NET 3.1.1](https://github.com/diogotr7/OpenRGB.NET), MIT, used for the local SDK connection.
