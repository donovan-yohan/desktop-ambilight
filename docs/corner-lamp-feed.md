# Corner Lamp app-only lighting feed

Desktop Ambient can read a normalized image of Corner Lamp's scene without looking at a monitor. Corner Lamp publishes only the rendered lamp layer. Native controls and other programs' windows or widgets are not in that image. It does not send LED commands. Desktop Ambient owns the layout, colour adjustments, and OpenRGB output.

| Field | Format |
| --- | --- |
| Destination | UDP `127.0.0.1:47973`; IPv4 loopback only |
| Bytes 0–3 | ASCII `CLF2` |
| Bytes 4–11 | Little-endian unsigned Unix time in milliseconds, stamped when the frame is sent |
| Bytes 12–19 | Scene width and height as two little-endian unsigned 32-bit values (1–32768 each) |
| Bytes 20–7699 | `64 × 40` RGB24, rows top to bottom, columns left to right, no padding |

Legacy `CLF1` datagrams are still accepted: they contain the same time and RGB fields, with the RGB bytes at 12–7691 and no scene extent. The legacy source previews in the logical layout shape. The current publisher and receiver can be used together for a native-aspect preview; older receivers do not understand `CLF2`.

Each datagram is a full frame. The grid maps to the whole lamp scene, regardless of display aspect and scaling. Desktop Ambient uses the scene width and height only for drawing the correctly proportioned preview. It still samples the RGB grid through the existing `320 × 200` placement coordinates. The producer should send at most 10 frames per second. The receiver keeps the latest valid frame and discards packets more than 1.5 seconds old or more than 250 milliseconds ahead of its clock. This is same-PC transport, not a network RGB protocol or an authentication boundary for other local processes.

Select **Corner Lamp (app only)** to use it. If no fresh frame arrives, the preview shows that it is waiting and Desktop Ambient holds the last LED frame. It resumes on fresh lamp frames without ever switching to a screen. Selecting a display explicitly restores ordinary desktop capture. No clock or weather provider is required for this feature.
