using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using D = System.Drawing;
using Forms = System.Windows.Forms;

enum State { Off, Checking, Good, Unstable, NoData, Down }

class Game
{
    public string Name, Host, Tip;
    public int Port;      // 0 = ping; otherwise the time to open a connection, for servers that ignore pings
    public int Fine;      // up to this many ms is normal for this game
    public bool Estimate; // measured to a nearby machine, not to the game's own server
    public volatile IPAddress Address;

    public static readonly Game[] All =
    {
        new Game { Name = "LoL", Host = "155.133.226.68", Fine = 80, Estimate = true, Tip = "League of Legends EUW. Riot's servers ignore pings, so this is an estimate: Valve's server in Frankfurt, which has the same ping. It cannot show whether League itself is down." },
        new Game { Name = "D2", Host = "172.97.56.200", Port = 7500, Fine = 230, Tip = "Destiny 2: Bungie's server in the US, so 170-200 ms is normal." },
        new Game { Name = "Hunt", Host = "ded22-lv-lw-eu.huntshowdown.com", Fine = 80, Tip = "Hunt: Showdown, one of the EU servers." },
        new Game { Name = "CS2", Host = "146.66.155.66", Fine = 80, Tip = "Counter-Strike 2: Valve's relay in Vienna." },
    };
}

// One way to the internet: the main Wi-Fi or the Cudy.
class Link
{
    public const int Lost = -1, Keep = 300; // five minutes of pings

    public readonly string Fallback;
    public readonly int SpeedBytes, WebCheckSeconds;
    public readonly bool AutoSpeed;

    readonly object gate = new object();
    readonly List<int> net = new List<int>(), router = new List<int>();
    readonly Dictionary<Game, List<int>> games = Game.All.ToDictionary(g => g, g => new List<int>());
    volatile IPAddress source, gateway;
    volatile string name;
    int webFails;

    public volatile int Index;
    public volatile bool Testing, SpeedRequested;
    public volatile string Speed = "";

    public Link(string fallback, int speedBytes, int webCheckSeconds, bool autoSpeed)
    {
        Fallback = fallback; SpeedBytes = speedBytes; WebCheckSeconds = webCheckSeconds; AutoSpeed = autoSpeed;
    }

    public IPAddress Source { get { return source; } }
    public IPAddress Gateway { get { return gateway; } }
    public string Name { get { return name ?? Fallback; } set { name = value; } }

    public void SetAddress(IPAddress src, IPAddress gw, int index)
    {
        Index = index;
        if (Equals(src, source) && Equals(gw, gateway)) return;
        lock (gate) { net.Clear(); router.Clear(); webFails = 0; foreach (var g in games.Values) g.Clear(); }
        source = src; gateway = gw;
    }

    public void Add(bool toRouter, int ms)
    {
        lock (gate) Append(toRouter ? router : net, ms, Keep);
    }

    public void Add(Game game, int ms) { lock (gate) Append(games[game], ms, 12); }
    public int[] Of(Game game) { lock (gate) return games[game].ToArray(); }

    static void Append(List<int> list, int ms, int keep)
    {
        list.Add(ms);
        if (list.Count > keep) list.RemoveAt(0);
    }

    public void WebResult(bool ok) { lock (gate) webFails = ok ? 0 : webFails + 1; }
    public int WebFails { get { lock (gate) return webFails; } }
    public int[] Net { get { lock (gate) return net.ToArray(); } }
    public int[] Router { get { lock (gate) return router.ToArray(); } }
    public State State { get { return source == null ? State.Off : Health.Judge(Net, WebFails); } }
}

static class Health
{
    const int Window = 30, DeadAfter = 5;

    public static int[] Recent(int[] s) { return s.Skip(Math.Max(0, s.Length - Window)).ToArray(); }

    public static int LossPercent(int[] s)
    {
        var r = Recent(s);
        return r.Length == 0 ? 0 : (int)Math.Round(100.0 * r.Count(x => x == Link.Lost) / r.Length);
    }

    // Percentile of the answered pings; -1 when nothing answered.
    public static int Percentile(int[] s, double p)
    {
        var ok = Recent(s).Where(x => x != Link.Lost).OrderBy(x => x).ToArray();
        return ok.Length == 0 ? -1 : ok[(int)Math.Min(ok.Length - 1, ok.Length * p)];
    }

    static bool Dead(int[] s) { return s.Length >= DeadAfter && s.Skip(s.Length - DeadAfter).All(x => x == Link.Lost); }
    static bool Shaky(int[] s) { return Recent(s).Count(x => x == Link.Lost) >= 2 || Percentile(s, 0.9) > 100; }

    public static State Judge(int[] net, int webFails)
    {
        if (Dead(net)) return State.Down;
        if (webFails >= 2) return State.NoData;
        if (net.Length < 10) return State.Checking;
        return Shaky(net) ? State.Unstable : State.Good;
    }

    // Share of pings that were lost or far above the usual: the stutter that ruins a fight, whatever the average is.
    public static int Hiccups(int[] s)
    {
        var ok = s.Where(x => x != Link.Lost).OrderBy(x => x).ToArray();
        if (ok.Length == 0) return s.Length == 0 ? 0 : 100;
        int usual = ok[ok.Length / 2];
        return (int)Math.Round(100.0 * s.Count(x => x == Link.Lost || x > usual + 40) / s.Length);
    }

    public const int SteadyPercent = 5;

    static bool Usable(State s) { return s == State.Good || s == State.Unstable; }

    // A few seconds of pings are too little to recommend a link for a whole match.
    public static State Settled(State s, int[] net) { return Usable(s) && net.Length < 60 ? State.Checking : s; }

    // Which link to start a match on. Steady beats fast. risk = share of choppy minutes at this hour so far, null = unknown.
    public static string ForGames(string main, State m, int mainHiccups, double? risk, State g4, int g4Hiccups, out bool use4G)
    {
        use4G = false;
        if (m == State.Checking || g4 == State.Checking) return "measuring...";
        bool mainSteady = m == State.Good && mainHiccups <= SteadyPercent, g4Steady = g4 == State.Good && g4Hiccups <= SteadyPercent;
        if (!Usable(m) && !Usable(g4)) return "neither connection works";
        if (!Usable(m))
        {
            use4G = true;
            return m == State.Off && risk < 0.1 ? "4G, though " + main + " is usually steady now" : "4G" + (g4Steady ? ", steady" : ", but it hiccups " + g4Hiccups + "% of the time");
        }
        if (!Usable(g4)) return main + (mainSteady ? ", steady" : ", but expect hiccups; 4G is not ready");
        if (mainSteady)
        {
            use4G = risk >= 0.25 && g4Steady;
            return use4G ? "4G. " + main + " is steady now, but often chokes at this hour (" + Math.Round(risk.Value * 100) + "%)" : main + ", steady with lower ping";
        }
        use4G = g4Steady || g4Hiccups * 2 < mainHiccups;
        return use4G ? "4G. " + main + " hiccups " + mainHiccups + "% of the time" : "neither is steady (" + main + " " + mainHiccups + "%, 4G " + g4Hiccups + "%)";
    }

    public static State OfGame(int[] s, int fine)
    {
        if (s.Length == 0) return State.Checking;
        if (s.Skip(Math.Max(0, s.Length - 3)).All(x => x == Link.Lost)) return s.Length < 2 ? State.Checking : State.Down;
        return Percentile(s, 0.5) > fine || s.Count(x => x == Link.Lost) >= 2 || Hiccups(s) > 20 ? State.Unstable : State.Good;
    }

    // Trouble already on the way to the router means the radio link; otherwise it is the line behind it.
    public static bool RouterAtFault(int[] router) { return Dead(router) || Shaky(router); }

    public static string Advice(string main, State m, bool routerAtFault, State g4, bool usingMain, bool using4G)
    {
        bool bad = m == State.Off || m == State.Down || m == State.NoData || m == State.Unstable;
        string why = m == State.Off ? "not connected"
            : m == State.NoData ? "connected, but no data"
            : m == State.Down ? (routerAtFault ? "Wi-Fi link lost" : "internet is down")
            : routerAtFault ? "Wi-Fi link is unstable" : "internet line is shaky";
        if (usingMain && bad) return g4 == State.Good ? "Switch to 4G: " + why : main + ": " + why + ", 4G not ready";
        if (using4G && m == State.Good) return main + " is fine again";
        if (using4G && g4 != State.Good && g4 != State.Checking) return "4G has problems, " + main + ": " + why;
        if (usingMain) return m == State.Checking ? "Checking..." : main + " is fine";
        return using4G ? "Using 4G" : "Using another connection (VPN?)";
    }
}

// Remembers how often the main Wi-Fi was choppy, per hour, separately for weekends (from Friday 17:00).
class Habits
{
    const int EnoughMinutes = 60, MaxMinutes = 1200;
    readonly string path;
    readonly Dictionary<string, int[]> slots = new Dictionary<string, int[]>(); // minutes seen, choppy minutes

    public Habits(string path)
    {
        this.path = path;
        if (path == null || !File.Exists(path)) return;
        foreach (var line in File.ReadAllLines(path))
        {
            var p = line.Split('\t');
            int seen, bad;
            if (p.Length == 4 && int.TryParse(p[2], out seen) && int.TryParse(p[3], out bad)) slots[p[0] + "\t" + p[1]] = new[] { seen, bad };
        }
    }

    static string Slot(string network, DateTime t)
    {
        bool weekend = t.DayOfWeek == DayOfWeek.Saturday || t.DayOfWeek == DayOfWeek.Sunday || (t.DayOfWeek == DayOfWeek.Friday && t.Hour >= 17);
        return network + "\t" + (weekend ? "weekend" : "weekday") + t.Hour.ToString("00");
    }

    public void Add(string network, DateTime t, bool choppy)
    {
        int[] s;
        if (!slots.TryGetValue(Slot(network, t), out s)) slots[Slot(network, t)] = s = new int[2];
        if (s[0] >= MaxMinutes) { s[0] /= 2; s[1] /= 2; } // so that old weeks fade out
        s[0]++;
        if (choppy) s[1]++;
        if (path == null) return;
        try { File.WriteAllLines(path, slots.Select(x => x.Key + "\t" + x.Value[0] + "\t" + x.Value[1])); }
        catch (Exception e) { Debug.WriteLine(e); } // saved again in a minute
    }

    // Looks at this hour and the one a match started now would end in.
    public double? Risk(string network, DateTime t)
    {
        int seen = 0, bad = 0;
        foreach (var key in new[] { Slot(network, t), Slot(network, t.AddMinutes(40)) }.Distinct())
        {
            int[] s;
            if (!slots.TryGetValue(key, out s)) continue;
            seen += s[0]; bad += s[1];
        }
        return seen < EnoughMinutes ? (double?)null : (double)bad / seen;
    }
}

static class Net
{
    const string CudyGateway = "192.168.10.1", SpeedHost = "speed.cloudflare.com";
    static readonly IPAddress Target = IPAddress.Parse("1.1.1.1");
    public static volatile bool HudVisible;

    [DllImport("iphlpapi.dll")] static extern IntPtr IcmpCreateFile();
    [DllImport("iphlpapi.dll")] static extern uint IcmpSendEcho2Ex(IntPtr h, IntPtr ev, IntPtr apc, IntPtr ctx, uint src, uint dst, byte[] data, ushort size, IntPtr opt, byte[] reply, uint replySize, uint timeout);
    [DllImport("iphlpapi.dll")] static extern int GetBestInterface(uint dst, out int index);

    static uint Raw(IPAddress a) { return BitConverter.ToUInt32(a.GetAddressBytes(), 0); }

    // Which adapter Windows uses for new connections right now.
    public static int ActiveIndex()
    {
        int i;
        return GetBestInterface(Raw(Target), out i) == 0 ? i : -1;
    }

    // .NET's Ping cannot choose the adapter, hence the raw call with a source address.
    static int Ping(IntPtr h, IPAddress src, IPAddress dst)
    {
        var data = new byte[32];
        var reply = new byte[256];
        uint n = IcmpSendEcho2Ex(h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, Raw(src), Raw(dst), data, (ushort)data.Length, IntPtr.Zero, reply, (uint)reply.Length, 1000);
        bool ok = n > 0 && BitConverter.ToUInt32(reply, 4) == 0; // ICMP_ECHO_REPLY: address, status, round trip
        return ok ? BitConverter.ToInt32(reply, 8) : Link.Lost;
    }

    public static void GameLoop(Link link)
    {
        IntPtr h = IcmpCreateFile();
        for (int round = 0; ; round++)
        {
            foreach (var game in Game.All)
            {
                var src = link.Source;
                if (src == null || link.Testing || (game.Port != 0 && round % 6 != 0)) continue; // open connections only every 30 s
                int ms = Link.Lost;
                try
                {
                    if (game.Address == null) game.Address = Dns.GetHostAddresses(game.Host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (game.Port == 0) ms = Ping(h, src, game.Address);
                    else
                    {
                        var clock = Stopwatch.StartNew();
                        using (Connect(src, link.Index, game.Address, game.Port)) ms = (int)clock.ElapsedMilliseconds;
                    }
                }
                catch (Exception e) { Debug.WriteLine(e); }
                if (Equals(src, link.Source) && !link.Testing) link.Add(game, ms);
            }
            Thread.Sleep(5000);
        }
    }

    public static void PingLoop(Link link, bool toRouter)
    {
        IntPtr h = IcmpCreateFile();
        while (true)
        {
            var clock = Stopwatch.StartNew();
            var src = link.Source;
            var dst = toRouter ? link.Gateway : Target;
            if (src != null && dst != null && !link.Testing)
            {
                int ms = Ping(h, src, dst);
                // A speed test that began meanwhile, or a new address, makes this sample meaningless.
                if (!link.Testing && Equals(src, link.Source)) link.Add(toRouter, ms);
            }
            Thread.Sleep((int)Math.Max(50, 1000 - clock.ElapsedMilliseconds));
        }
    }

    public static void FindAdapters(Link main, Link lte)
    {
        var names = new Dictionary<int, string>();
        for (int round = 0; ; round++)
        {
            try
            {
                if (round % 5 == 0) names = ProfileNames();
                NetworkInterface mainNic = null, lteNic = null;
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || Gateway(nic) == null) continue;
                    if (Gateway(nic).ToString() == CudyGateway) lteNic = nic;
                    else if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) mainNic = nic;
                }
                Apply(main, mainNic, names);
                Apply(lte, lteNic, names);
            }
            catch (Exception e) { Debug.WriteLine(e); } // adapters can vanish while being read; the next round retries
            Thread.Sleep(3000);
        }
    }

    static IPAddress Gateway(NetworkInterface nic)
    {
        return nic.GetIPProperties().GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
    }

    static void Apply(Link link, NetworkInterface nic, Dictionary<int, string> names)
    {
        if (nic == null) { link.SetAddress(null, null, 0); return; }
        var p = nic.GetIPProperties();
        var ip = p.UnicastAddresses.Select(u => u.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        int index = p.GetIPv4Properties().Index;
        link.SetAddress(ip, Gateway(nic), index);
        string name;
        if (names.TryGetValue(index, out name)) link.Name = name;
    }

    // The SSID itself needs location permission; the network profile has the same name without it.
    static Dictionary<int, string> ProfileNames()
    {
        var names = new Dictionary<int, string>();
        using (var q = new ManagementObjectSearcher(@"root\StandardCimv2", "SELECT Name, InterfaceIndex FROM MSFT_NetConnectionProfile"))
            foreach (ManagementObject o in q.Get()) names[Convert.ToInt32(o["InterfaceIndex"])] = (string)o["Name"];
        return names;
    }

    // Ping can work while web traffic does not, so fetch a real (about 1 KB) answer too.
    public static void WebLoop(Link link)
    {
        while (true)
        {
            var src = link.Source;
            if (src == null || link.Testing) { Thread.Sleep(1000); continue; }
            bool ok = false;
            try
            {
                using (var tcp = Connect(src, link.Index, Target, 80))
                {
                    var s = tcp.GetStream();
                    Send(s, "/", "1.1.1.1");
                    ok = s.Read(new byte[64], 0, 64) > 0;
                }
            }
            catch (Exception e) { Debug.WriteLine(e); }
            if (Equals(src, link.Source) && !link.Testing) link.WebResult(ok);
            Thread.Sleep((ok ? link.WebCheckSeconds : 5) * 1000);
        }
    }

    public static void SpeedLoop(Link link)
    {
        DateTime next = DateTime.Now.AddSeconds(20);
        while (true)
        {
            Thread.Sleep(500);
            bool auto = link.AutoSpeed && DateTime.Now >= next;
            if (auto && (!HudVisible || Native.FullscreenAppRunning() || Native.MicrophoneInUse()))
            {
                auto = false; // nobody is looking, or a game or call would stutter: ask again shortly
                next = DateTime.Now.AddSeconds(30);
            }
            if (link.Source == null || !(link.SpeedRequested || auto)) continue;
            link.Testing = true;
            link.Speed = "testing...";
            try { link.Speed = Download(link.Source, link.Index, link.SpeedBytes).ToString("0.#", CultureInfo.InvariantCulture) + " Mbps at " + DateTime.Now.ToString("HH:mm"); }
            catch (Exception e) { Debug.WriteLine(e); link.Speed = "speed test failed"; }
            link.SpeedRequested = false;
            link.Testing = false;
            next = DateTime.Now.AddMinutes(15);
        }
    }

    static double Download(IPAddress src, int adapter, int bytes)
    {
        var addr = Dns.GetHostAddresses(SpeedHost).First(a => a.AddressFamily == AddressFamily.InterNetwork);
        using (var tcp = Connect(src, adapter, addr, 443))
        using (var ssl = new SslStream(tcp.GetStream()))
        {
            ssl.AuthenticateAsClient(SpeedHost, null, SslProtocols.Tls12, true);
            Send(ssl, "/__down?bytes=" + bytes, SpeedHost);
            var buf = new byte[65536];
            int n = ssl.Read(buf, 0, buf.Length);
            if (!Encoding.ASCII.GetString(buf, 0, n).StartsWith("HTTP/1.1 200")) throw new IOException("Unexpected answer");
            var clock = Stopwatch.StartNew();
            long total = 0;
            while (clock.Elapsed.TotalSeconds < 10 && (n = ssl.Read(buf, 0, buf.Length)) > 0) total += n;
            if (total < 100000) throw new IOException("Too little data");
            return total * 8 / 1e6 / clock.Elapsed.TotalSeconds;
        }
    }

    static TcpClient Connect(IPAddress src, int adapter, IPAddress dst, int port)
    {
        var tcp = new TcpClient(new IPEndPoint(src, 0)) { ReceiveTimeout = 5000, SendTimeout = 5000 };
        try
        {
            // IP_UNICAST_IF. With only the source address set, no data arrives on a link that Windows is not using.
            tcp.Client.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, IPAddress.HostToNetworkOrder(adapter));
            if (!tcp.ConnectAsync(dst, port).Wait(5000)) throw new TimeoutException();
            return tcp;
        }
        catch { tcp.Close(); throw; }
    }

    static void Send(Stream s, string path, string host)
    {
        var b = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nHost: " + host + "\r\nUser-Agent: net-hud\r\nConnection: close\r\n\r\n");
        s.Write(b, 0, b.Length);
    }
}

static class Native
{
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int max);
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint modifiers, uint key);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);

    public static void NeverTakeFocus(IntPtr h) { SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000000 | 0x80); } // NOACTIVATE | TOOLWINDOW

    public static bool FullscreenAppRunning()
    {
        int s;
        return SHQueryUserNotificationState(out s) == 0 && s >= 2 && s <= 4; // busy, Direct3D full screen, presentation
    }

    // Windows notes for every app when it last started and stopped using the microphone; no stop time means now.
    public static bool MicrophoneInUse()
    {
        using (var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone"))
            return root != null && AnyInUse(root);
    }

    static bool AnyInUse(RegistryKey key)
    {
        object start = key.GetValue("LastUsedTimeStart"), stop = key.GetValue("LastUsedTimeStop");
        if (start is long && (long)start > 0 && stop is long && (long)stop == 0) return true;
        foreach (var name in key.GetSubKeyNames())
            using (var sub = key.OpenSubKey(name))
                if (sub != null && AnyInUse(sub)) return true;
        return false;
    }

    public static void Place(IntPtr h, bool desktopOnly)
    {
        const uint keep = 0x1 | 0x2 | 0x10; // NOSIZE | NOMOVE | NOACTIVATE
        var fg = GetForegroundWindow();
        var cls = new StringBuilder(64);
        GetClassName(fg, cls, 64);
        string c = cls.ToString();
        if (!desktopOnly || c == "Progman" || c == "WorkerW") { SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, keep); return; }
        if (fg == h || c == "Shell_TrayWnd") return;
        SetWindowPos(h, new IntPtr(-2), 0, 0, 0, 0, keep); // leave the topmost band first, then go behind every window
        SetWindowPos(h, new IntPtr(1), 0, 0, 0, 0, keep);
    }
}

// Turns the main Wi-Fi off and on. Needs no admin rights, unlike changing Windows' connection priorities.
static class Wifi
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Request { public int Mode; public string Profile; public IntPtr Ssid, Bssids; public int BssType; public uint Flags; }

    [DllImport("wlanapi.dll")] static extern int WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr h);
    [DllImport("wlanapi.dll")] static extern int WlanCloseHandle(IntPtr h, IntPtr reserved);
    [DllImport("wlanapi.dll")] static extern void WlanFreeMemory(IntPtr p);
    [DllImport("wlanapi.dll")] static extern int WlanEnumInterfaces(IntPtr h, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")] static extern int WlanGetProfileList(IntPtr h, ref Guid nic, IntPtr reserved, out IntPtr list);
    [DllImport("wlanapi.dll")] static extern int WlanConnect(IntPtr h, ref Guid nic, ref Request request, IntPtr reserved);
    [DllImport("wlanapi.dll")] static extern int WlanQueryInterface(IntPtr h, ref Guid nic, int what, IntPtr reserved, out int size, out IntPtr data, IntPtr type);
    [DllImport("wlanapi.dll")] static extern int WlanSetInterface(IntPtr h, ref Guid nic, int what, int size, int[] data, IntPtr reserved);
    [DllImport("wlanapi.dll")] static extern int WlanDisconnect(IntPtr h, ref Guid nic, IntPtr reserved);

    public static void Disconnect() { WithAdapter((h, nic) => Check(WlanDisconnect(h, ref nic, IntPtr.Zero))); }

    // Joins the wanted saved network, or else the most preferred one that is not the 4G router's own Wi-Fi.
    public static void Connect(string wanted, string avoid)
    {
        WithAdapter((h, nic) =>
        {
            bool wasOff = RadioOn(h, nic);
            var saved = Profiles(h, nic);
            string name = saved.Contains(wanted) ? wanted : saved.FirstOrDefault(s => s != avoid);
            if (name == null) throw new InvalidOperationException("no saved Wi-Fi network");
            var request = new Request { Profile = name, BssType = 1 }; // mode 0 = by profile, type 1 = infrastructure
            int code = WlanConnect(h, ref nic, ref request, IntPtr.Zero);
            // A radio that was just switched on needs a few seconds before it accepts this.
            for (int i = 0; wasOff && code != 0 && i < 16; i++)
            {
                Thread.Sleep(500);
                code = WlanConnect(h, ref nic, ref request, IntPtr.Zero);
            }
            Check(code);
        });
    }

    // The taskbar's Wi-Fi button switches the radio off, not just the connection. Returns whether it was off.
    static bool RadioOn(IntPtr h, Guid nic)
    {
        const int RadioState = 4, On = 1, Off = 2;
        int size;
        IntPtr data;
        Check(WlanQueryInterface(h, ref nic, RadioState, IntPtr.Zero, out size, out data, IntPtr.Zero));
        bool wasOff = false;
        try
        {
            // Count, then per radio: index, software switch, hardware switch.
            for (int i = 0; i < Marshal.ReadInt32(data); i++)
            {
                if (Marshal.ReadInt32(data, 8 + i * 12) != Off) continue;
                wasOff = true;
                Check(WlanSetInterface(h, ref nic, RadioState, 12, new[] { Marshal.ReadInt32(data, 4 + i * 12), On, Marshal.ReadInt32(data, 12 + i * 12) }, IntPtr.Zero));
            }
        }
        finally { WlanFreeMemory(data); }
        return wasOff;
    }

    static List<string> Profiles(IntPtr h, Guid nic)
    {
        IntPtr list;
        Check(WlanGetProfileList(h, ref nic, IntPtr.Zero, out list));
        // Header: count, index. Each entry: 256 UTF-16 characters and a flags word.
        try { return Enumerable.Range(0, Marshal.ReadInt32(list)).Select(i => Marshal.PtrToStringUni(list + 8 + i * 516)).ToList(); }
        finally { WlanFreeMemory(list); }
    }

    static void WithAdapter(Action<IntPtr, Guid> work)
    {
        uint version;
        IntPtr h, list;
        Check(WlanOpenHandle(2, IntPtr.Zero, out version, out h));
        try
        {
            Check(WlanEnumInterfaces(h, IntPtr.Zero, out list));
            var id = new byte[16];
            int count = Marshal.ReadInt32(list);
            if (count > 0) Marshal.Copy(list + 8, id, 0, 16);
            WlanFreeMemory(list);
            if (count == 0) throw new InvalidOperationException("no Wi-Fi adapter");
            work(h, new Guid(id));
        }
        finally { WlanCloseHandle(h, IntPtr.Zero); }
    }

    static void Check(int code) { if (code != 0) throw new System.ComponentModel.Win32Exception(code); }
}

// Ping history: one bar per second, a full red bar is a lost packet.
class Bars : FrameworkElement
{
    const double MaxMs = 300;
    const int Shown = 60;
    int[] samples = new int[0];

    public void Show(int[] s) { samples = s.Skip(s.Length - Shown).ToArray(); InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        double step = ActualWidth / Shown, x = ActualWidth - samples.Length * step;
        foreach (int ms in samples)
        {
            double h = ms == Link.Lost ? ActualHeight : Math.Max(2, Math.Min(1, ms / MaxMs) * ActualHeight);
            var brush = ms == Link.Lost ? Theme.Red : ms > 100 ? Theme.Amber : Theme.Green;
            dc.DrawRectangle(brush, null, new Rect(x, ActualHeight - h, Math.Max(1, step - 1), h));
            x += step;
        }
    }
}

static class Theme
{
    public static readonly Brush Green = Make(255, 110, 214, 140), Amber = Make(255, 245, 190, 80), Red = Make(255, 255, 105, 105),
        Grey = Make(255, 165, 170, 182), Text = Make(255, 240, 242, 246), Back = Make(250, 18, 20, 27), Edge = Make(60, 255, 255, 255), Used = Make(26, 255, 255, 255), Alarm = Make(255, 176, 48, 56);

    static Brush Make(byte a, byte r, byte g, byte b)
    {
        var x = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        x.Freeze();
        return x;
    }

    public static Brush For(State s)
    {
        return s == State.Good ? Green : s == State.Unstable ? Amber : s == State.Off || s == State.Checking ? Grey : Red;
    }

    public static string Word(State s)
    {
        return s == State.Off ? "Not connected" : s == State.NoData ? "No data" : s.ToString();
    }

    public static TextBlock Label(double size, Brush brush, bool bold)
    {
        return new TextBlock { FontSize = size, Foreground = brush, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis };
    }
}

class Row : Border
{
    readonly Link link;
    readonly TextBlock name = Theme.Label(13, Theme.Text, true), used = Theme.Label(10, Theme.Text, true),
        status = Theme.Label(12, Theme.Grey, true), numbers = Theme.Label(12, Theme.Text, false), speed = Theme.Label(11, Theme.Grey, false);
    readonly Bars bars = new Bars { Height = 22, Margin = new Thickness(0, 5, 0, 0) };
    readonly UniformGrid gameGrid = new UniformGrid { Columns = Game.All.Length, Margin = new Thickness(0, 6, 0, 0) };
    readonly TextBlock[] gameStates = Game.All.Select(g => Theme.Label(12, Theme.Text, true)).ToArray();

    public Row(Link link)
    {
        this.link = link;
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(9, 6, 9, 7);
        Margin = new Thickness(0, 6, 0, 0);
        var stack = new StackPanel();
        stack.Children.Add(Line(name, used));
        stack.Children.Add(Line(status, numbers));
        stack.Children.Add(bars);
        for (int i = 0; i < Game.All.Length; i++)
        {
            var title = Theme.Label(10, Theme.Grey, true);
            title.Text = Game.All[i].Name;
            var cell = new StackPanel { ToolTip = Game.All[i].Tip, Background = Brushes.Transparent };
            cell.Children.Add(title);
            cell.Children.Add(gameStates[i]);
            gameGrid.Children.Add(cell);
        }
        stack.Children.Add(gameGrid);
        speed.Margin = new Thickness(0, 4, 0, 0);
        stack.Children.Add(speed);
        Child = stack;
    }

    static DockPanel Line(TextBlock left, TextBlock right)
    {
        var d = new DockPanel();
        DockPanel.SetDock(right, Dock.Right);
        right.VerticalAlignment = VerticalAlignment.Center;
        d.Children.Add(right);
        d.Children.Add(left);
        return d;
    }

    public void Refresh(bool active)
    {
        var s = link.State;
        var net = link.Net;
        int typical = Health.Percentile(net, 0.5);
        name.Text = link.Name;
        used.Text = active ? "IN USE" : s == State.Off ? "" : "standby";
        Background = active ? Theme.Used : Brushes.Transparent;
        status.Text = Theme.Word(s);
        status.Foreground = Theme.For(s);
        numbers.Text = net.Length == 0 ? "" : (typical < 0 ? "no reply" : typical + " ms") + "   " + Health.LossPercent(net) + "% loss   " + Health.Hiccups(net) + "% hiccups";
        bars.Show(net);
        bars.Visibility = gameGrid.Visibility = s == State.Off ? Visibility.Collapsed : Visibility.Visible;
        for (int i = 0; i < Game.All.Length; i++)
        {
            var game = Game.All[i];
            var pings = link.Of(game);
            var state = Health.OfGame(pings, game.Fine);
            string symbol = state == State.Good ? "\u25CF " : state == State.Unstable ? "\u25B2 " : "\u2715 "; // a shape as well as a colour
            gameStates[i].Text = state == State.Checking ? "..." : symbol + (state == State.Down ? (game.Estimate ? "?" : "down") : (game.Estimate ? "\u2248" : "") + Health.Percentile(pings, 0.5));
            gameStates[i].Foreground = Theme.For(state);
        }
        speed.Text = link.Speed.Length > 0 ? link.Speed : link.AutoSpeed ? "speed: not tested yet" : "speed: right-click to test";
    }
}

// An entry of the right-click menus. A null entry is a separator.
class Command
{
    public string Text;
    public Action Run;
    public bool Enabled = true, Checked;
}

// The small symbol next to the clock: which link is in use, coloured by how it is doing.
class Tray : IDisposable
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);

    readonly Forms.NotifyIcon icon = new Forms.NotifyIcon();
    string shown;

    public Tray(Action toggle, Func<List<Command>> commands)
    {
        icon.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) toggle(); };
        var menu = icon.ContextMenuStrip = new Forms.ContextMenuStrip();
        menu.Items.Add("-"); // Windows skips Opening for an empty menu
        menu.Opening += delegate
        {
            menu.Items.Clear();
            foreach (var c in commands())
            {
                if (c == null) { menu.Items.Add(new Forms.ToolStripSeparator()); continue; }
                var run = c.Run;
                menu.Items.Add(new Forms.ToolStripMenuItem(c.Text, null, delegate { run(); }) { Enabled = c.Enabled, Checked = c.Checked });
            }
        };
    }

    public void Say(string text) { icon.ShowBalloonTip(4000, "Net HUD", text, Forms.ToolTipIcon.None); }

    public void Update(string symbol, Color color, string tip)
    {
        icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip; // Windows' limit
        string key = symbol + color;
        if (key == shown) return;
        shown = key;
        var old = icon.Icon;
        using (var bmp = Draw(symbol, D.Color.FromArgb(color.R, color.G, color.B))) icon.Icon = D.Icon.FromHandle(bmp.GetHicon());
        icon.Visible = true;
        if (old != null) DestroyIcon(old.Handle);
    }

    public static D.Bitmap Draw(string symbol, D.Color color)
    {
        var bmp = new D.Bitmap(32, 32);
        using (var g = D.Graphics.FromImage(bmp))
        using (var back = new D.SolidBrush(D.Color.FromArgb(18, 20, 27))) // own background: readable on light and dark taskbars
        using (var brush = new D.SolidBrush(color))
        using (var pen = new D.Pen(color, 3.6f) { StartCap = D.Drawing2D.LineCap.Round, EndCap = D.Drawing2D.LineCap.Round })
        {
            g.SmoothingMode = D.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(back, 0, 0, 31, 31);
            if (symbol == "wifi")
            {
                g.DrawArc(pen, 4, 7, 24, 24, 225, 90);
                g.DrawArc(pen, 9.5f, 12.5f, 13, 13, 225, 90);
                g.FillEllipse(brush, 13.2f, 19.5f, 5.6f, 5.6f);
            }
            else
            {
                g.TextRenderingHint = D.Text.TextRenderingHint.AntiAlias;
                using (var font = new D.Font("Segoe UI", 17, D.FontStyle.Bold, D.GraphicsUnit.Pixel))
                using (var mid = new D.StringFormat(D.StringFormat.GenericTypographic) { Alignment = D.StringAlignment.Center, LineAlignment = D.StringAlignment.Center })
                    g.DrawString(symbol, font, brush, new D.RectangleF(0, 0, 32, 32), mid);
            }
        }
        return bmp;
    }

    public void Dispose() { icon.Visible = false; icon.Dispose(); }
}

class Hud : Window
{
    static readonly string ConfigPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NetHud.cfg");

    readonly Link main = new Link("Main Wi-Fi", 8000000, 20, true);
    readonly Link lte = new Link("4G (Cudy)", 3000000, 60, false); // small and only on request: mobile data costs
    readonly TextBlock advice = Theme.Label(13, Theme.Text, true), forGames = Theme.Label(12, Theme.Text, false);
    readonly Habits habits = new Habits(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "NetHud.history"));
    readonly Border card, pill = new Border { CornerRadius = new CornerRadius(7), Padding = new Thickness(0, 5, 0, 6), Margin = new Thickness(0, 8, 0, 0), Cursor = Cursors.Hand };
    readonly TextBlock pillText = Theme.Label(12, Theme.Text, true);
    readonly Row mainRow, lteRow;
    readonly Tray tray;
    bool desktopOnly, exiting, hotkey;
    readonly HashSet<Link> awaited = new HashSet<Link>(); // speed tests asked for by hand
    string notice;
    DateTime noticeUntil;
    IntPtr handle;

    public Hud()
    {
        Title = "Net HUD";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 290;
        FontFamily = new FontFamily("Segoe UI");

        advice.TextWrapping = TextWrapping.Wrap;
        var close = Theme.Label(13, Theme.Grey, true);
        close.Text = "\u2715";
        close.ToolTip = "Hide to the tray";
        close.Cursor = Cursors.Hand;
        close.Padding = new Thickness(8, 0, 2, 0);
        close.Background = Brushes.Transparent; // makes the whole area clickable, not just the glyph
        OnClick(close, Hide);
        DockPanel.SetDock(close, Dock.Right);
        var top = new DockPanel { Margin = new Thickness(9, 0, 7, 0) };
        top.Children.Add(close);
        top.Children.Add(advice);
        var stack = new StackPanel();
        stack.Children.Add(top);
        forGames.TextWrapping = TextWrapping.Wrap;
        forGames.Margin = new Thickness(9, 3, 9, 0);
        stack.Children.Add(forGames);
        pill.Child = pillText;
        pillText.HorizontalAlignment = HorizontalAlignment.Center;
        OnClick(pill, SwitchLink);
        stack.Children.Add(pill);
        stack.Children.Add(mainRow = new Row(main));
        stack.Children.Add(lteRow = new Row(lte));
        Content = card = new Border { CornerRadius = new CornerRadius(12), Background = Theme.Back, BorderThickness = new Thickness(1.5), Padding = new Thickness(7, 9, 7, 7), Child = stack };

        LoadConfig();
        BuildMenu();
        tray = new Tray(Toggle, Commands);
        Closing += (s, e) => { if (!exiting) { e.Cancel = true; Hide(); } };
        Closed += delegate { tray.Dispose(); };
        MouseLeftButtonDown += delegate { DragMove(); SaveConfig(); };
        SourceInitialized += delegate { handle = new WindowInteropHelper(this).Handle; Native.NeverTakeFocus(handle); AddHotkey(); };

        Start(() => Net.FindAdapters(main, lte));
        foreach (var l in new[] { main, lte })
        {
            var link = l;
            Start(() => Net.PingLoop(link, false));
            Start(() => Net.PingLoop(link, true));
            Start(() => Net.WebLoop(link));
            Start(() => Net.GameLoop(link));
            Start(() => Net.SpeedLoop(link));
        }

        Every(1000, Refresh);
        Every(60000, () =>
        {
            var minute = main.Net.Skip(main.Net.Length - 60).ToArray();
            if (main.Source != null && minute.Length == 60) habits.Add(main.Name, DateTime.Now, Health.Hiccups(minute) > Health.SteadyPercent);
        });
        Every(400, () => { if (IsVisible && !ContextMenu.IsOpen) Native.Place(handle, desktopOnly); });
        Refresh();
    }

    static void Start(ThreadStart work) { new Thread(work) { IsBackground = true }.Start(); }

    static void Every(int ms, Action work)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += delegate { work(); };
        t.Start();
    }

    // Ctrl+F10, for games that keep the mouse to themselves.
    void AddHotkey()
    {
        hotkey = Native.RegisterHotKey(handle, 1, 0x4002, 0x79); // NOREPEAT | CONTROL, F10
        HwndSource.FromHwnd(handle).AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
        {
            if (msg == 0x312) { handled = true; SwitchLink(); } // WM_HOTKEY
            return IntPtr.Zero;
        });
    }

    static void OnClick(UIElement e, Action work)
    {
        e.MouseLeftButtonDown += (s, a) => { a.Handled = true; }; // no window drag from here
        e.MouseLeftButtonUp += delegate { work(); };
    }

    void Notice(string text, int seconds)
    {
        notice = text;
        noticeUntil = DateTime.Now.AddSeconds(seconds);
        if (!IsVisible) tray.Say(text);
        Refresh();
    }

    void SwitchLink()
    {
        bool to4G = main.Source != null;
        if (to4G && (lte.Source == null || lte.State == State.Down)) { Notice("4G is not ready, staying on Wi-Fi", 5); return; }
        Notice(to4G ? "Switching to 4G..." : "Going back to " + main.Name + "...", to4G ? 3 : 8);
        string wanted = main.Name, avoid = lte.Name;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try { if (to4G) Wifi.Disconnect(); else Wifi.Connect(wanted, avoid); }
            catch (Exception e) { Dispatcher.BeginInvoke((Action)(() => Notice("Could not switch: " + e.Message, 10))); }
        });
    }

    void Refresh()
    {
        Net.HudVisible = IsVisible;
        foreach (var link in awaited.Where(l => !l.SpeedRequested).ToList())
        {
            awaited.Remove(link);
            if (!IsVisible) tray.Say(link.Name + ": " + link.Speed);
        }
        int active = Net.ActiveIndex();
        bool usingMain = main.Source != null && active == main.Index, using4G = lte.Source != null && active == lte.Index;
        mainRow.Refresh(usingMain);
        lteRow.Refresh(using4G);
        advice.Text = Health.Advice(main.Name, main.State, Health.RouterAtFault(main.Router), lte.State, usingMain, using4G);
        if (DateTime.Now < noticeUntil) advice.Text = notice;
        pill.Visibility = main.Source == null || (usingMain && lte.Source != null) ? Visibility.Visible : Visibility.Collapsed;
        pillText.Text = (main.Source == null ? "Back to " + main.Name : "Switch to 4G") + (hotkey ? "  (Ctrl+F10)" : "");
        var used = usingMain ? main.State : using4G ? lte.State : State.Checking;
        bool trouble = used == State.Down || used == State.NoData || used == State.Unstable;
        bool play4G;
        string pick = Health.ForGames(main.Name, Health.Settled(main.State, main.Net), Health.Hiccups(main.Net), habits.Risk(main.Name, DateTime.Now), Health.Settled(lte.State, lte.Net), Health.Hiccups(lte.Net), out play4G);
        forGames.Text = "For games: " + pick;
        if (usingMain && play4G && main.State == State.Good && DateTime.Now >= noticeUntil) advice.Text = main.Name + " is fine for browsing";
        pill.Background = usingMain && play4G && lte.State == State.Good ? Theme.Alarm : Theme.Used;
        advice.Foreground = trouble ? Theme.For(used) : Theme.Text;
        card.BorderBrush = trouble ? Theme.For(used) : Theme.Edge;
        tray.Update(usingMain ? "wifi" : using4G ? "4G" : "?", ((SolidColorBrush)Theme.For(used)).Color, advice.Text);
    }

    void Exit() { exiting = true; Close(); }

    List<Command> Commands()
    {
        bool wifiOff = main.Source == null;
        return new List<Command>
        {
            new Command { Text = IsVisible ? "Hide to the tray" : "Show", Run = Toggle },
            new Command { Text = wifiOff ? "Back to " + main.Name : "Switch to 4G", Run = SwitchLink, Enabled = wifiOff || lte.Source != null },
            null,
            SpeedCommand("Test " + main.Name + " speed (8 MB)", main),
            SpeedCommand("Test 4G speed (3 MB)", lte),
            null,
            new Command { Text = "Always on top", Run = () => SetMode(false), Checked = !desktopOnly },
            new Command { Text = "Only on desktop", Run = () => SetMode(true), Checked = desktopOnly },
            null,
            new Command { Text = "Exit", Run = Exit },
        };
    }

    Command SpeedCommand(string text, Link link)
    {
        return new Command { Text = text, Enabled = link.Source != null && !link.Testing, Run = () => { link.SpeedRequested = true; awaited.Add(link); } };
    }

    void SetMode(bool onlyOnDesktop)
    {
        desktopOnly = onlyOnDesktop;
        SaveConfig();
        Show();
    }

    void Toggle() { if (IsVisible) Hide(); else Show(); }

    void BuildMenu()
    {
        var menu = ContextMenu = new ContextMenu();
        ContextMenuOpening += delegate
        {
            // Without focus, a click elsewhere does not close the menu. Taking it later would raise the HUD above the menu.
            Native.SetForegroundWindow(handle);
            menu.Items.Clear();
            foreach (var c in Commands())
            {
                if (c == null) { menu.Items.Add(new Separator()); continue; }
                var run = c.Run;
                var item = new MenuItem { Header = c.Text.Replace("_", "__"), IsEnabled = c.Enabled, IsChecked = c.Checked };
                item.Click += delegate { run(); };
                menu.Items.Add(item);
            }
        };
    }

    void LoadConfig()
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = SystemParameters.WorkArea.Right - Width - 16;
        Top = SystemParameters.WorkArea.Top + 16;
        if (!File.Exists(ConfigPath)) return;
        var p = File.ReadAllText(ConfigPath).Split(';');
        double x, y;
        if (p.Length != 3 || !double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x) || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
        desktopOnly = p[2].Trim() == "desktop";
        // A monitor may be gone since last time: only accept a spot that is still on screen.
        var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (screen.Contains(new Point(x + Width / 2, y + 20))) { Left = x; Top = y; }
    }

    void SaveConfig()
    {
        try { File.WriteAllText(ConfigPath, string.Format(CultureInfo.InvariantCulture, "{0};{1};{2}", Left, Top, desktopOnly ? "desktop" : "always")); }
        catch (Exception e) { MessageBox.Show("Could not save the position: " + e.Message, "Net HUD"); }
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--selftest")) return SelfTest();
        bool first;
        using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "NetHud-show", out first))
        {
            if (!first) { show.Set(); return 0; } // already running, maybe hidden in the tray: bring it back
            var hud = new Hud();
            ThreadPool.RegisterWaitForSingleObject(show, delegate { hud.Dispatcher.BeginInvoke((Action)hud.Show); }, null, -1, false);
            new Application().Run(hud);
        }
        return 0;
    }

    // Exit code 0 = passed, otherwise the number of the check that failed.
    static int SelfTest()
    {
        Func<int, int, int[]> rep = (v, n) => Enumerable.Repeat(v, n).ToArray();
        int L = Link.Lost;
        var spiky = rep(12, 24).Concat(rep(250, 6)).ToArray();
        bool to4G;
        Func<State, int, double?, State, int, string> pick = (m, mh, risk, g, gh) => Health.ForGames("Main", m, mh, risk, g, gh, out to4G).Split(',', '.', '(')[0].Trim() + (to4G ? " >4G" : "");
        var habits = new Habits(null);
        var friday = new DateTime(2026, 12, 25, 21, 0, 0);
        for (int i = 0; i < 100; i++) habits.Add("Main", friday, i < 30);
        var checks = new[]
        {
            pick(State.Good, 2, null, State.Good, 2) == "Main",
            pick(State.Good, 12, null, State.Good, 2) == "4G >4G",
            pick(State.Unstable, 3, null, State.Good, 2) == "4G >4G",
            pick(State.Good, 2, 0.3, State.Good, 2) == "4G >4G",
            pick(State.Good, 2, 0.3, State.Good, 9) == "Main",
            pick(State.Good, 12, null, State.Good, 10) == "neither is steady",
            pick(State.Unstable, 30, null, State.Down, 100) == "Main",
            pick(State.Off, 0, null, State.Good, 0) == "4G >4G",
            pick(State.Down, 100, null, State.NoData, 0) == "neither connection works",
            pick(State.Checking, 0, null, State.Good, 0) == "measuring",
            Health.Settled(State.Good, rep(12, 20)) == State.Checking,
            Health.Settled(State.Good, rep(12, 60)) == State.Good,
            Health.Settled(State.Down, rep(L, 20)) == State.Down,
            Health.Hiccups(spiky) == 20,
            Health.Hiccups(rep(75, 30)) == 0,
            habits.Risk("Main", friday) == 0.3,
            habits.Risk("Main", friday.AddDays(1)) == 0.3,
            habits.Risk("Main", friday.AddDays(-1)) == null,
            habits.Risk("Other", friday) == null,
            Health.OfGame(rep(180, 12), 230) == State.Good,
            Health.OfGame(rep(180, 12), 80) == State.Unstable,
            Health.OfGame(rep(40, 9).Concat(rep(L, 3)).ToArray(), 80) == State.Down,
            Health.Judge(rep(12, 30), 0) == State.Good,
            Health.Judge(rep(12, 5), 0) == State.Checking,
            Health.Judge(rep(12, 30).Concat(rep(L, 5)).ToArray(), 0) == State.Down,
            Health.Judge(rep(40, 30), 2) == State.NoData,
            Health.Judge(rep(40, 30), 1) == State.Good,
            Health.Judge(spiky, 0) == State.Unstable,
            Health.Judge(new[] { L }.Concat(rep(12, 29)).ToArray(), 0) == State.Good,
            Health.Judge(new[] { L, L }.Concat(rep(12, 28)).ToArray(), 0) == State.Unstable,
            Health.Judge(new[] { L, L }.Concat(rep(12, 30)).ToArray(), 0) == State.Good,
            Health.LossPercent(rep(L, 3).Concat(rep(12, 27)).ToArray()) == 10,
            Health.Percentile(rep(L, 30), 0.5) == -1,
            Health.Advice("Main", State.Down, true, State.Good, true, false) == "Switch to 4G: Wi-Fi link lost",
            Health.Advice("Main", State.Unstable, false, State.Good, true, false) == "Switch to 4G: internet line is shaky",
            Health.Advice("Main", State.Down, false, State.NoData, true, false) == "Main: internet is down, 4G not ready",
            Health.Advice("Main", State.Good, false, State.Good, true, false) == "Main is fine",
            Health.Advice("Main", State.Good, false, State.Good, false, true) == "Main is fine again",
        };
        return Array.IndexOf(checks, false) + 1;
    }
}
