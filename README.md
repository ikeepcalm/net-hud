# Net HUD

A small movable overlay for Windows 11 that watches two internet connections at once, a main Wi-Fi and a wired 4G router, and tells you when to switch.

For each connection it shows:

- which one Windows is using right now
- ping, packet loss and a one-minute graph (amber: over 100 ms, red: lost packet)
- a verdict: Good, Unstable, No data, Down or Not connected
- hiccups: the share of pings in the last five minutes that were lost or 40 ms above the usual
- the ping to the servers of League of Legends (EUW), Destiny 2, Hunt: Showdown (EU) and Counter-Strike 2, marked ● fine, ▲ shaky or ✕ down
- download speed

When the connection in use has trouble, it says whether the Wi-Fi link or the internet line behind it is at fault.

## Use

Run `build.cmd`, then `NetHud.exe`. The build uses the C# compiler that ships with Windows, so there is nothing to install.

- Drag it anywhere. The position is remembered.
- Right-click for **Always on top** or **Only on desktop**, speed tests, and exit.
- The ✕ hides it to the tray. The tray symbol shows the connection in use (Wi-Fi arcs or `4G`), coloured green, amber or red. Click it to bring the HUD back, or right-click it for the same menu as the HUD, including switching and speed tests. Results are shown as a notification while the HUD is hidden.

Windows 11 puts new tray icons behind the `^` arrow. Drag the symbol onto the taskbar to keep it in sight.

## Which connection for games

The "For games" line picks the connection to start a match on. Steady beats fast: a constant 60 ms plays better than 35 ms with spikes in the middle of a fight.

- Up to 5% hiccups counts as steady. If the Wi-Fi is steady it wins, because its ping is usually lower.
- If the Wi-Fi hiccups more than that and 4G is clearly steadier, it recommends 4G.
- It remembers how often the Wi-Fi was choppy at each hour, separately for weekdays and weekends (from Friday 17:00). Once it has seen an hour of data for the time of day, it can warn you even while the Wi-Fi looks fine. This stays on your PC, in `NetHud.history`.

The game servers are listed at the top of `src/Program.cs`. League's servers ignore pings, so its value (≈) is an estimate to Frankfurt. Destiny 2's server is in the US, so 170-200 ms is normal there.

## Switching

The button in the HUD, `Ctrl+F10`, or the tray menu switches everything at once:

- **Switch to 4G** disconnects the Wi-Fi, so Windows moves to the cable. It refuses if 4G is down.
- **Back to Wi-Fi** reconnects it, switching the Wi-Fi radio on first if needed.

It needs no admin rights. Your public address changes, so programs have to reconnect, and a game may drop you.

## Your network

The 4G router is recognised by its address, `192.168.10.1` (the default on Cudy routers). For another router, change `CudyGateway` in `src/Program.cs`. Any other connected Wi-Fi counts as the main connection.

## Data use

- Each connection: one ping per second to `1.1.1.1` and one to its own router.
- Each connection: a 1 KB web request to `1.1.1.1`, every 20 seconds on Wi-Fi and every 60 on 4G.
- Each connection: a ping to three game servers every 5 seconds, and a short connection to the Destiny 2 server every 30.
- Main Wi-Fi: an 8 MB speed test from Cloudflare every 15 minutes. It waits while the HUD is in the tray, a fullscreen app is running, or an app is using the microphone.
- 4G: a 3 MB speed test, only when you ask for it.

## Limits

- It never switches by itself.
- After switching to 4G the Wi-Fi is off, so the HUD cannot tell when it has recovered.
- Games in exclusive fullscreen can cover it. Borderless mode works better.
