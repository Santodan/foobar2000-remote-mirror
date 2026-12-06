using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace RemoteMirror;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            if (args.Contains("--self-test")) { SelfTest.Run(); return; }
            string Arg(string key) => args[Array.IndexOf(args, key) + 1];
            int pid = int.Parse(Arg("--pid"));
            nint hwnd = (nint)long.Parse(Arg("--hwnd"));
            using var parent = Process.GetProcessById(pid);
            Native.GetWindowThreadProcessId(hwnd, out uint owner);
            if (owner != pid) throw new Exception("The foobar2000 window does not belong to the requested process.");
            Native.DispatchWindow = (nint)long.Parse(Arg("--dispatch"));
            Native.GetWindowThreadProcessId(Native.DispatchWindow, out uint dispatcherOwner);
            if (dispatcherOwner != pid) throw new Exception("Invalid background input dispatcher.");
            using var map = MemoryMappedFile.OpenExisting(Arg("--map"), MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            var settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "RemoteMirror", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AppContext.BaseDirectory.ToUpperInvariant())))[..16], "connection.json");
            var settings = ConnectionSettings.Load(settingsPath);
            using var server = new MirrorServer(hwnd, view, settings.KeepUrl ? settings : null);
            using var ui = new ShareWindow(server, settings, settingsPath);
            var timer = new System.Windows.Forms.Timer { Interval = 500 };
            timer.Tick += (_, _) => { if (parent.HasExited || view.ReadInt32(4) != 0) Application.Exit(); };
            timer.Start();
            Application.Run(ui);
            timer.Dispose();
        }
        catch (Exception e) { MessageBox.Show(e.Message, "Remote Mirror", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }
}

sealed class ConnectionSettings
{
    public bool KeepUrl { get; set; }
    public int Port { get; set; }
    public string Token { get; set; } = "";
    public static ConnectionSettings Load(string path)
    {
        if (!File.Exists(path)) return new();
        var settings = JsonSerializer.Deserialize<ConnectionSettings>(File.ReadAllText(path))
            ?? throw new Exception("Remote Mirror connection settings are empty.");
        if (settings.KeepUrl && (settings.Port < 1 || settings.Port > 65535 ||
            settings.Token.Length != 48 || !settings.Token.All(Uri.IsHexDigit)))
            throw new Exception("Remote Mirror saved URL is invalid. Check " + path);
        return settings;
    }
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this));
        File.Move(temporary, path, true);
    }
}

sealed class ShareWindow : Form
{
    readonly NotifyIcon tray;
    public ShareWindow(MirrorServer server, ConnectionSettings settings, string settingsPath)
    {
        Text = "foobar2000 Remote Mirror"; Width = 680; Height = 500;
        StartPosition = FormStartPosition.CenterScreen;
        var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, Padding = new Padding(18), WrapContents = false, AutoScroll = true };
        layout.Controls.Add(new Label { Text = "Open one of these URLs on your other device (same network):", AutoSize = true });
        var urls = new TextBox { Multiline = true, ReadOnly = true, Width = 610, Height = 110, Text = string.Join(Environment.NewLine, server.Urls) };
        layout.Controls.Add(urls);
        var copy = new Button { Text = "Copy LAN URL", AutoSize = true };
        copy.Click += (_, _) => Clipboard.SetText(server.Urls.First()); layout.Controls.Add(copy);
        var open = new Button { Text = "Open on this PC", AutoSize = true };
        open.Click += (_, _) => Process.Start(new ProcessStartInfo(server.LocalUrl) { UseShellExecute = true }); layout.Controls.Add(open);
        var keepUrl = new CheckBox { Text = "Keep the same URL between sessions", AutoSize = true, Checked = settings.KeepUrl };
        bool restoringPreference = false;
        keepUrl.CheckedChanged += (_, _) =>
        {
            if (restoringPreference) return;
            bool previous = settings.KeepUrl;
            settings.KeepUrl = keepUrl.Checked;
            settings.Port = server.Port;
            settings.Token = server.LocalUrl.Split('#')[1];
            try { settings.Save(settingsPath); }
            catch (Exception e)
            {
                settings.KeepUrl = previous;
                restoringPreference = true;
                keepUrl.Checked = previous;
                restoringPreference = false;
                MessageBox.Show(this, "Could not save URL preference: " + e.Message, "Remote Mirror", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        layout.Controls.Add(keepUrl);
        layout.Controls.Add(new Label { Text = "Checked: reuse this port and secret link next time.\nUnchecked: generate a new URL each time sharing starts (current URL stays active).\nA router DHCP reservation is needed to keep your PC's LAN IP unchanged.", AutoSize = true });
        layout.Controls.Add(new Label { Text = "Keep foobar2000 restored and Windows unlocked. You can use other apps while sharing.\nThe link grants control: share it only with trusted people on your LAN.\nIf blocked, allow RemoteMirror.exe through Windows Firewall on Private networks.\nNo router port forwarding is needed.", AutoSize = true });
        var stop = new Button { Text = "Stop sharing", AutoSize = true };
        stop.Click += (_, _) => Application.Exit(); layout.Controls.Add(stop); Controls.Add(layout);
        var menu = new ContextMenuStrip(); menu.Items.Add("Show connection URL", null, (_, _) => { Show(); Activate(); });
        menu.Items.Add("Stop sharing", null, (_, _) => Application.Exit());
        tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "foobar2000 Remote Mirror", Visible = true, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => { Show(); Activate(); };
        FormClosing += (_, e) => { if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
    }
    protected override void Dispose(bool disposing) { if (disposing) tray.Dispose(); base.Dispose(disposing); }
}

sealed class Peer : IDisposable
{
    public readonly WebSocket Socket;
    public bool Audio;
    public readonly Channel<byte[]> Queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(48) { FullMode = BoundedChannelFullMode.DropOldest });
    public Peer(WebSocket socket) { Socket = socket; }
    public void Dispose() { Queue.Writer.TryComplete(); Socket.Abort(); Socket.Dispose(); }
}

sealed class MirrorServer : IDisposable
{
    readonly nint window;
    readonly MemoryMappedViewAccessor view;
    readonly TcpListener listener;
    readonly CancellationTokenSource stop = new();
    readonly ConcurrentDictionary<Peer, byte> peers = new();
    readonly SemaphoreSlim connections = new(12);
    readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    readonly byte[] html;
    public string LocalUrl { get; }
    public string[] Urls { get; }
    public int Port { get; }
    public MirrorServer(nint window, MemoryMappedViewAccessor view, ConnectionSettings? saved = null)
    {
        this.window = window; this.view = view;
        using var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("RemoteMirror.index.html")!;
        using var ms = new MemoryStream(); resource.CopyTo(ms); html = ms.ToArray();
        listener = new TcpListener(IPAddress.Any, saved?.Port ?? 0);
        listener.Server.ExclusiveAddressUse = true;
        if (saved != null) token = saved.Token;
        try { listener.Start(16); }
        catch (SocketException e) when (saved != null)
        {
            listener.Stop();
            throw new Exception($"Could not start Remote Mirror on saved port {saved.Port}. It may be occupied by another application. Free the port and try again. The saved URL has not been changed.", e);
        }
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        LocalUrl = $"http://127.0.0.1:{Port}/#{token}";
        Urls = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && Private(a))
            .Select(a => $"http://{a}:{Port}/#{token}").Distinct().ToArray();
        if (Urls.Length == 0) Urls = [LocalUrl];
        _ = Accept(); _ = Capture(); _ = Audio();
    }
    static bool Private(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        return IPAddress.IsLoopback(ip) || (b.Length == 4 && (b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] >= 16 && b[1] <= 31 || b[0] == 169 && b[1] == 254));
    }
    async Task Accept()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stop.Token);
                if (!Private(((IPEndPoint)client.Client.RemoteEndPoint!).Address) || !connections.Wait(0)) { client.Dispose(); continue; }
                _ = Task.Run(async () => { try { await Handle(client); } catch (Exception e) { Debug.WriteLine(e.Message); } finally { client.Dispose(); connections.Release(); } });
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) when (stop.IsCancellationRequested) { }
    }
    static async Task Reply(NetworkStream stream, int code, string type, byte[] body, CancellationToken ct)
    {
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {(code == 200 ? "OK" : "Rejected")}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nX-Content-Type-Options: nosniff\r\nContent-Security-Policy: default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self' blob:; connect-src 'self'; frame-ancestors 'none'\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, ct); await stream.WriteAsync(body, ct);
    }
    async Task Handle(TcpClient client)
    {
        client.NoDelay = true;
        var stream = client.GetStream();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); deadline.CancelAfter(5000);
        var bytes = new List<byte>(); var one = new byte[1];
        while (bytes.Count < 8192)
        {
            if (await stream.ReadAsync(one, deadline.Token) == 0) return;
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == 13 && bytes[^3] == 10 && bytes[^2] == 13 && bytes[^1] == 10) break;
        }
        string[] lines = Encoding.ASCII.GetString(bytes.ToArray()).Split("\r\n");
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "GET" || !request[1].StartsWith('/')) { await Reply(stream, 400, "text/plain", [], deadline.Token); return; }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1)) { int colon = line.IndexOf(':'); if (colon > 0) headers[line[..colon]] = line[(colon + 1)..].Trim(); }
        string host = headers.GetValueOrDefault("Host", "");
        // Literal local IP hosts only: prevents DNS rebinding and cross-site WebSocket control.
        if (!Uri.TryCreate("http://" + host, UriKind.Absolute, out var origin) || origin.Port != Port || !IPAddress.TryParse(origin.Host, out var address) || !Private(address)) { await Reply(stream, 403, "text/plain", [], deadline.Token); return; }
        if (request[1] == "/") { await Reply(stream, 200, "text/html; charset=utf-8", html, deadline.Token); return; }
        if (!request[1].StartsWith("/ws?token=", StringComparison.Ordinal) || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(request[1][10..]), Encoding.ASCII.GetBytes(token)) || headers.GetValueOrDefault("Origin") != $"http://{host}" || !headers.GetValueOrDefault("Upgrade", "").Equals("websocket", StringComparison.OrdinalIgnoreCase) || headers.GetValueOrDefault("Sec-WebSocket-Version") != "13" || !headers.ContainsKey("Sec-WebSocket-Key"))
        { await Reply(stream, 403, "text/plain", Encoding.UTF8.GetBytes("Access denied"), deadline.Token); return; }
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), deadline.Token);
        deadline.CancelAfter(Timeout.Infinite);
        using var peer = new Peer(WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(20)));
        peers.TryAdd(peer, 0);
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var send = Task.Run(async () => { try { await foreach (var packet in peer.Queue.Reader.ReadAllAsync(session.Token)) { using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token); timeout.CancelAfter(3000); await peer.Socket.SendAsync(packet, WebSocketMessageType.Binary, true, timeout.Token); } } finally { session.Cancel(); peer.Socket.Abort(); } });
        try
        {
            byte[] buffer = new byte[4096];
            while (!session.IsCancellationRequested)
            {
                var result = await peer.Socket.ReceiveAsync(buffer, session.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                if (!result.EndOfMessage || result.MessageType != WebSocketMessageType.Text) break;
                using var json = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                var root = json.RootElement;
                string? type = root.GetProperty("type").GetString();
                if (type == "audio") peer.Audio = root.GetProperty("enabled").GetBoolean();
                else Native.Input(window, root);
            }
        }
        finally { Native.CancelMenu(window); Native.ReleaseMouse(); peers.TryRemove(peer, out _); session.Cancel(); peer.Socket.Abort(); try { await send; } catch { } }
    }
    async Task Capture()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (!peers.IsEmpty)
                {
                    try
                    {
                        byte[]? jpg = Native.Snapshot(window);
                        if (jpg != null) { var packet = new byte[jpg.Length + 1]; packet[0] = 1; jpg.CopyTo(packet, 1); Broadcast(packet, false); }
                        else Broadcast(Encoding.UTF8.GetBytes("\x03Keep foobar2000 visible and Windows unlocked."), false);
                        var menu = Native.MenuSnapshot(window);
                        var menuPacket = new byte[menu.Length + 1]; menuPacket[0] = 4;
                        menu.CopyTo(menuPacket, 1); Broadcast(menuPacket, false);
                    }
                    catch (Exception e) { Debug.WriteLine(e.Message); }
                }
                await Task.Delay(160, stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    }
    async Task Audio()
    {
        int last = view.ReadInt32(0);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                int latest = view.ReadInt32(0);
                if (latest - last > 63) last = latest - 63;
                while (last < latest)
                {
                    int next = ++last; long offset = 64L + next % 64 * 65536L;
                    if (view.ReadInt32(offset) != next) continue;
                    int length = view.ReadInt32(offset + 4);
                    if (length < 12 || length > 65528) continue;
                    byte[] packet = new byte[length + 1]; packet[0] = 2;
                    view.ReadArray(offset + 8, packet, 1, length);
                    if (view.ReadInt32(offset) == next) Broadcast(packet, true);
                }
                await Task.Delay(8, stop.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }
    void Broadcast(byte[] packet, bool audio) { foreach (var peer in peers.Keys) if (!audio || peer.Audio) peer.Queue.Writer.TryWrite(packet); }
    public void Dispose() { Native.CancelMenu(window); Native.ReleaseMouse(); stop.Cancel(); listener.Stop(); foreach (var peer in peers.Keys) peer.Dispose(); }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] static extern bool ScreenToClient(nint hwnd, ref Point point);
    [DllImport("user32.dll")] static extern nint ChildWindowFromPointEx(nint hwnd, Point point, uint flags);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] static extern nint GetMenu(nint hwnd);
    [DllImport("user32.dll")] static extern int GetMenuItemCount(nint menu);
    [DllImport("user32.dll")] static extern bool GetMenuItemRect(nint hwnd, nint menu, uint item, out Rect rect);
    [StructLayout(LayoutKind.Sequential)] struct InputPacket { public uint Target, Message, Wparam; public int Lparam; }
    [StructLayout(LayoutKind.Sequential)] struct CopyData { public nuint Protocol; public int Size; public nint Data; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint SendMessageTimeout(nint hwnd, uint message, nuint wparam, ref CopyData data, uint flags, uint timeout, out nuint result);
    public static nint DispatchWindow;
    // The native bridge handles messages on the player's UI thread while denying activation.
    static bool PostMessage(nint target, uint message, nuint wparam, nint lparam)
    {
        var packet = new InputPacket { Target = unchecked((uint)target), Message = message, Wparam = unchecked((uint)wparam), Lparam = unchecked((int)lparam) };
        nint memory = Marshal.AllocHGlobal(Marshal.SizeOf<InputPacket>());
        try
        {
            Marshal.StructureToPtr(packet, memory, false);
            var data = new CopyData { Protocol = 0x524d0002, Size = Marshal.SizeOf<InputPacket>(), Data = memory };
            var sent = SendMessageTimeout(DispatchWindow, 0x4a, 0, ref data, 2, 200, out var result);
            BridgeDiagnostic = $"sent={sent} result={result} error={Marshal.GetLastPInvokeError()} rootOwner={GetAncestor(target, 3)}";
            return sent != 0 && result == 1;
        }
        finally { Marshal.FreeHGlobal(memory); }
    }
    [DllImport("user32.dll")] static extern uint GetDoubleClickTime();
    public static string InputDiagnostic = "No input received";
    static string BridgeDiagnostic = "";
    delegate bool EnumProc(nint hwnd, nint param);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, nint param);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(nint hwnd, EnumProc callback, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint hwnd, StringBuilder name, int count);
    static nint dragTarget, keyboardTarget, lastClickTarget;
    static Point dragPoint, lastClickPoint;
    static long lastClickTime;
    static bool OwnedBy(nint candidate, nint owner)
    {
        for (int i = 0; candidate != 0 && i < 32; i++, candidate = GetWindow(candidate, 4))
            if (candidate == owner) return true;
        return false;
    }
    static readonly object inputLock = new();
    static string WindowClass(nint hwnd)
    {
        var name = new StringBuilder(128); GetClassName(hwnd, name, name.Capacity); return name.ToString();
    }
    internal static byte[] MenuSnapshot(nint hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            using var map = MemoryMappedFile.OpenExisting($"Local\\foobar.RemoteMirror.Menu.v2.{pid}.{unchecked((uint)(int)DispatchWindow)}", MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, 65536, MemoryMappedFileAccess.Read);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int sequence = view.ReadInt32(0);
                if ((sequence & 1) != 0) continue;
                int length = view.ReadInt32(4);
                if (length < 0 || length > 65528) break;
                byte[] json = new byte[length]; view.ReadArray(8, json, 0, length);
                Thread.MemoryBarrier();
                if (sequence == view.ReadInt32(0)) return json;
            }
        }
        catch (FileNotFoundException) { }
        return Encoding.UTF8.GetBytes("{\"open\":false}");
    }
    public static void CancelMenu(nint hwnd) { lock (inputLock) PostMessage(hwnd, 0x8525, 0, 0); }
    static List<(nint Window, Rect Bounds)> Scene(nint hwnd, out Rect bounds)
    {
        GetWindowRect(hwnd, out bounds);
        GetWindowThreadProcessId(hwnd, out uint pid);
        var extra = new List<(nint, Rect)>();
        EnumWindows((other, unused) =>
        {
            if (other != hwnd && OwnedBy(other, hwnd) && IsWindowVisible(other) && !IsIconic(other))
            {
                GetWindowThreadProcessId(other, out uint otherPid);
                if (pid == otherPid && GetWindowRect(other, out var rect) && rect.Right > rect.Left && rect.Bottom > rect.Top) extra.Add((other, rect));
            }
            return true;
        }, 0);
        var windows = new List<(nint, Rect)> { (hwnd, bounds) };
        extra.Reverse(); windows.AddRange(extra);
        foreach (var (_, rect) in extra) { bounds.Left = Math.Min(bounds.Left, rect.Left); bounds.Top = Math.Min(bounds.Top, rect.Top); bounds.Right = Math.Max(bounds.Right, rect.Right); bounds.Bottom = Math.Max(bounds.Bottom, rect.Bottom); }
        return windows;
    }
    internal static Rect SceneBounds(nint hwnd) { Scene(hwnd, out var bounds); return bounds; }
    internal static bool ActiveMenu(nint hwnd) { using var menu = JsonDocument.Parse(MenuSnapshot(hwnd)); return menu.RootElement.GetProperty("open").GetBoolean(); }
    public static byte[]? Snapshot(nint hwnd)
    {
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return null;
        var windows = Scene(hwnd, out var r);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w < 1 || h < 1 || w > 7680 || h > 4320) return null;
        using var bitmap = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.FromArgb(23, 25, 28));
            foreach (var (target, rect) in windows)
            {
                using var part = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top, PixelFormat.Format24bppRgb);
                bool ok;
                using (var pg = Graphics.FromImage(part))
                {
                    nint dc = pg.GetHdc();
                    try { ok = PrintWindow(target, dc, 2); if (!ok) ok = PrintWindow(target, dc, 0); } finally { pg.ReleaseHdc(dc); }
                }
                if (ok) g.DrawImageUnscaled(part, rect.Left - r.Left, rect.Top - r.Top);
                else if (target == hwnd) return null;
            }
        }
        using var result = new MemoryStream();
        var codec = ImageCodecInfo.GetImageEncoders().First(x => x.FormatID == ImageFormat.Jpeg.Guid);
        using var options = new EncoderParameters(1); options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 75L);
        bitmap.Save(result, codec, options); return result.ToArray();
    }
    static nint Position(Point p) => unchecked((nint)((p.X & 0xffff) | ((p.Y & 0xffff) << 16)));
    static bool BelongsTo(nint target, uint pid) => target != 0 && IsWindow(target) && GetWindowThreadProcessId(target, out var owner) != 0 && owner == pid;
    static void Mouse(nint target, uint message, nuint buttons, Point screenPoint)
    {
        var client = screenPoint;
        if (message != 0x20a) ScreenToClient(target, ref client);
        bool posted = PostMessage(target, message, buttons, Position(client));
        InputDiagnostic = $"target={target} message={message:x} posted={posted} error={Marshal.GetLastWin32Error()}";
    }
    public static void ReleaseMouse()
    {
        lock (inputLock)
        {
            if (dragTarget != 0 && IsWindow(dragTarget)) Mouse(dragTarget, 0x202, 0, dragPoint);
            dragTarget = 0;
        }
    }
    public static void Input(nint hwnd, JsonElement input)
    {
        lock (inputLock) InputLocked(hwnd, input);
    }
    static void InputLocked(nint hwnd, JsonElement input)
    {
        string? type = input.GetProperty("type").GetString();
        if (type == "heartbeat") { PostMessage(hwnd, 0x8526, 0, 0); return; }
        if (type == "cancel") { ReleaseMouse(); CancelMenu(hwnd); return; }
        if (type == "menu")
        {
            uint generation = input.GetProperty("generation").GetUInt32();
            int index = input.GetProperty("index").GetInt32();
            PostMessage(hwnd, 0x8528, generation, index); return;
        }
        if (type == "up") { ReleaseMouse(); return; }
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return;
        if (type == "search")
        {
            ReleaseMouse();
            if (!PostMessage(hwnd, 0x8524, 0, 0))
            {
                InputDiagnostic = "Search command failed; update both the component and helper.";
                return;
            }
            // The UI thread processes Search asynchronously. Pick its edit field
            // from the visible scene when subsequent text/keyboard input arrives.
            keyboardTarget = 0;
            return;
        }
        var windows = Scene(hwnd, out var bounds);
        if (type == "closeDialog")
        {
            nint dialog = windows[^1].Window;
            if (dialog != hwnd) { ReleaseMouse(); PostMessage(dialog, 0x10, 0, 0); keyboardTarget = 0; }
            return;
        }
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (type == "key" || type == "text")
        {
            nint top = windows.LastOrDefault(item => WindowClass(item.Window) != "#32768").Window;
            nint target = BelongsTo(keyboardTarget, pid) && GetAncestor(keyboardTarget, 2) == top ? keyboardTarget : top;
            if (target != hwnd && target == top)
            {
                EnumChildWindows(top, (child, _) =>
                {
                    if (IsWindowVisible(child) && WindowClass(child).Contains("EDIT", StringComparison.OrdinalIgnoreCase)) { target = child; return false; }
                    return true;
                }, 0);
                keyboardTarget = target;
            }
            if (ActiveMenu(hwnd)) { if (type == "key" && input.GetProperty("key").GetString() == "Escape") CancelMenu(hwnd); return; }
            if (type == "text")
            {
                var text = input.GetProperty("text").GetString() ?? "";
                if (text.Length > 256) return;
                bool posted = true;
                foreach (char ch in text.Where(c => !char.IsControl(c))) posted &= PostMessage(target, 0x102, ch, 1);
                InputDiagnostic = $"text target={target} class={WindowClass(target)} top={top} posted={posted} windows={windows.Count} bridge={BridgeDiagnostic}";
                return;
            }
            string key = input.GetProperty("key").GetString() ?? "";
            ushort code = key switch { "Enter" => 13, "Escape" => 27, " " => 32, "ArrowLeft" => 37, "ArrowUp" => 38, "ArrowRight" => 39, "ArrowDown" => 40, "PageUp" => 33, "PageDown" => 34, "Home" => 36, "End" => 35, "Delete" => 46, "Backspace" => 8, _ => (ushort)(key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]) ? char.ToUpperInvariant(key[0]) : 0) };
            if (code != 0)
            {
                PostMessage(target, 0x100, code, 1);
                if (key.Length == 1) PostMessage(target, 0x102, key[0], 1);
                else if (code == 8 || code == 13) PostMessage(target, 0x102, code, 1);
                PostMessage(target, 0x101, code, unchecked((nint)0xc0000001));
            }
            return;
        }
        if (type != "click" && type != "double" && type != "wheel" && type != "down" && type != "move") return;
        double x = input.GetProperty("x").GetDouble(), y = input.GetProperty("y").GetDouble();
        if (!double.IsFinite(x) || !double.IsFinite(y) || x < 0 || y < 0 || x >= 1 || y >= 1) return;
        var point = new Point { X = bounds.Left + (int)(x * (bounds.Right - bounds.Left)), Y = bounds.Top + (int)(y * (bounds.Bottom - bounds.Top)) };
        nint hit = 0;
        // Hit-test only the player's own window hierarchy, even when another application covers it.
        foreach (var (candidate, rect) in windows.AsEnumerable().Reverse())
            if (point.X >= rect.Left && point.X < rect.Right && point.Y >= rect.Top && point.Y < rect.Bottom) { hit = candidate; break; }
        if (hit == 0) return;
        for (int depth = 0; depth < 64; depth++)
        {
            var local = point; ScreenToClient(hit, ref local);
            nint child = ChildWindowFromPointEx(hit, local, 7);
            if (child == 0 || child == hit) break;
            hit = child;
        }
        if (!BelongsTo(hit, pid)) return;
        var client = point; ScreenToClient(hit, ref client); GetClientRect(hit, out var area);
        // Permit only an actual menu-bar item, never titlebars, system menus,
        // resizing borders, or other nonclient operations.
        if (client.X < 0 || client.Y < 0 || client.X >= area.Right || client.Y >= area.Bottom)
        {
            nint menu = GetMenu(hit);
            bool onMenu = false;
            for (uint i = 0; i < GetMenuItemCount(menu); i++)
                if (GetMenuItemRect(hit, menu, i, out var item) && point.X >= item.Left && point.X < item.Right && point.Y >= item.Top && point.Y < item.Bottom) { onMenu = true; break; }
            if (onMenu && (type == "click" || type == "down")) { ReleaseMouse(); bool posted = PostMessage(hit, 0xa1, 5, Position(point)); InputDiagnostic = $"menu-bar target={hit} posted={posted} point={point.X},{point.Y}"; }
            else InputDiagnostic = $"nonclient rejected target={hit} menu={menu} point={point.X},{point.Y} client={client.X},{client.Y}";
            return;
        }
        if (type == "move")
        {
            nint target = BelongsTo(dragTarget, pid) ? dragTarget : hit;
            dragPoint = point; Mouse(target, 0x200, dragTarget != 0 ? 1u : 0u, point); return;
        }
        if (type == "wheel")
        {
            int delta = Math.Sign(input.GetProperty("delta").GetDouble()) * -120;
            Mouse(hit, 0x20a, unchecked((nuint)((uint)(ushort)delta << 16)), point); return;
        }
        keyboardTarget = hit;
        if (type == "down") { ReleaseMouse(); dragTarget = hit; dragPoint = point; Mouse(hit, 0x200, 0, point); Mouse(hit, 0x201, 1, point); return; }
        bool right = input.TryGetProperty("button", out var button) && button.GetInt32() == 2;
        bool twice = type == "double";
        long now = Environment.TickCount64;
        bool doubleClick = !right && hit == lastClickTarget && now - lastClickTime <= GetDoubleClickTime() && Math.Abs(point.X - lastClickPoint.X) <= SystemInformation.DoubleClickSize.Width / 2 && Math.Abs(point.Y - lastClickPoint.Y) <= SystemInformation.DoubleClickSize.Height / 2;
        Mouse(hit, 0x200, 0, point);
        Mouse(hit, right ? 0x204u : doubleClick ? 0x203u : 0x201u, right ? 2u : 1u, point);
        Mouse(hit, right ? 0x205u : 0x202u, 0, point);
        if (twice && !right) { Mouse(hit, 0x203, 1, point); Mouse(hit, 0x202, 0, point); }
        lastClickTarget = doubleClick || twice || right ? 0 : hit;
        lastClickTime = now; lastClickPoint = point;
    }
}
