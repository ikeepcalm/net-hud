# Net HUD

A small movable overlay for Windows 11 that watches two internet connections at once, a main Wi-Fi and a wired 4G router, and tells you when to switch.

For each connection it shows:

- which one Windows is using right now
- ping, packet loss and a one-minute graph (amber: over 100 ms, red: lost packet)
- a verdict: Good, Unstable, No data, Down or Not connected
- download speed

When the connection in use has trouble, it says whether the Wi-Fi link or the internet line behind it is at fault.

## Use

Run `build.cmd`, then `NetHud.exe`. The build uses the C# compiler that ships with Windows, so there is nothing to install.

- Drag it anywhere. The position is remembered.
- Right-click for **Always on top** or **Only on desktop**, speed tests, and exit.
- The ✕ hides it to the tray. The tray symbol shows the connection in use (Wi-Fi arcs or `4G`), coloured green, amber or red. Click it to bring the HUD back.

Windows 11 puts new tray icons behind the `^` arrow. Drag the symbol onto the taskbar to keep it in sight.

## Your network

The 4G router is recognised by its address, `192.168.10.1` (the default on Cudy routers). For another router, change `CudyGateway` in `src/Program.cs`. Any other connected Wi-Fi counts as the main connection.

## Data use

- Each connection: one ping per second to `1.1.1.1` and one to its own router.
- The connection in use: a 1 KB web request to `1.1.1.1` every 20 to 60 seconds.
- Main Wi-Fi: an 8 MB speed test from Cloudflare every 15 minutes, skipped while a fullscreen app is running.
- 4G: a 3 MB speed test, only when you ask for it.

## Limits

- It never switches connections by itself.
- The connection not in use is judged by ping only.
- Games in exclusive fullscreen can cover it. Borderless mode works better.
