using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace RemoteMirror;

static class SelfTest
{
    [DllImport("user32.dll")] static extern nint CreateMenu();
    [DllImport("user32.dll")] static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenu(nint menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] static extern bool SetMenu(nint hwnd, nint menu);
    [DllImport("user32.dll")] static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] static extern bool GetMenuItemRect(nint hwnd, nint menu, uint item, out Native.Rect rect);
    [DllImport("RemoteInputTest.dll", CallingConvention = CallingConvention.Cdecl)] static extern bool TrackTestMenu(nint menu, uint flags, nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowEx(nint parent, nint after, string? windowClass, string? title);
    [DllImport("user32.dll")] static extern nint SendMessage(nint hwnd, uint message, nuint wparam, nint lparam);
    sealed class TestForm : Form
    {
        public nint ButtonHandle;
        public int Clicks;
        public int MenuCommands;
        public nint Bar, Popup, Nested;
        public Form? Search;
        public TextBox? SearchText;
        public void CreateMenus()
        {
            Bar = CreateMenu(); Popup = CreatePopupMenu(); Nested = CreatePopupMenu();
            AppendMenu(Popup, 0, 0x5001, "&Search");
            AppendMenu(Nested, 0, 0x5002, "&Run nested command");
            AppendMenu(Popup, 0x10, (nuint)Nested, "&More");
            AppendMenu(Bar, 0x10, (nuint)Popup, "&Edit");
            SetMenu(Handle, Bar);
        }
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x111 && message.LParam == ButtonHandle && ((long)message.WParam >> 16) == 0) Clicks++;
            if (message.Msg == 0x7b)
            {
                TrackTestMenu(Popup, 0, Handle);
                message.Result = 0; return;
            }
            if (message.Msg == 0x111 && message.LParam == 0 && ((int)message.WParam == 0x5001 || (int)message.WParam == 0x5002))
            {
                MenuCommands++;
                if ((int)message.WParam == 0x5001)
                {
                    Search = new Form { Text = "Native menu search test", Width = 340, Height = 140, StartPosition = FormStartPosition.Manual, Location = new Point(Right + 20, Top) };
                    SearchText = new TextBox { Left = 15, Top = 15, Width = 260 };
                    Search.Controls.Add(SearchText); Search.Show(this);
                }
                message.Result = 0; return;
            }
            base.WndProc(ref message);
        }
    }
    sealed class NativeButton : NativeWindow, IDisposable
    {
        public NativeButton(TestForm parent)
        {
            CreateHandle(new CreateParams { ClassName = "BUTTON", Caption = "Test remote control", Parent = parent.Handle, X = 100, Y = 70, Width = 180, Height = 24, Style = 0x50010000 });
            parent.ButtonHandle = Handle;
        }
        public void Dispose() => DestroyHandle();
    }
    [DllImport("RemoteInputTest.dll", CallingConvention = CallingConvention.Cdecl)] static extern nint CreateInputBridge(nint main);
    [DllImport("RemoteInputTest.dll", CallingConvention = CallingConvention.Cdecl)] static extern void DestroyInputBridge(nint bridge);
    public static void Run()
    {
        using var form = new TestForm { Text = "Remote Mirror test target", Width = 500, Height = 300 };
        form.Controls.Add(new Label { Text = "Remote Mirror capture test", Dock = DockStyle.Top, Height = 50, BackColor = Color.DarkBlue, ForeColor = Color.White });
        using var button = new NativeButton(form);
        var textBox = new TextBox { Left = 100, Top = 120, Width = 180 };
        form.Controls.Add(textBox); textBox.BringToFront();
        var slider = new TrackBar { Left = 100, Top = 160, Width = 180, Maximum = 100, Value = 0 };
        form.Controls.Add(slider); slider.BringToFront();
        form.Shown += async (_, _) =>
        {
            var log = new List<string>();
            try
            {
                Native.DispatchWindow = CreateInputBridge(form.Handle);
                if (Native.DispatchWindow == 0) throw new Exception("Native test bridge creation failed");
                form.CreateMenus();
                await Task.Delay(300);
                form.Show();
                Native.ShowWindow(form.Handle, 5);
                await Task.Delay(200);
                var jpeg = Native.Snapshot(form.Handle) ?? throw new Exception("Capture returned no image");
                using (var image = Image.FromStream(new MemoryStream(jpeg)))
                    if (image.Width != form.Width || image.Height != form.Height) throw new Exception("Capture dimensions differ");
                log.Add("PASS: native window capture produces a decodable JPEG at window dimensions");
                using var map = MemoryMappedFile.CreateNew("Local\\remote-mirror-test-" + Guid.NewGuid(), 64 + 64 * 65536);
                using var view = map.CreateViewAccessor();
                string settingsPath = Path.Combine(Path.GetTempPath(), "remote-mirror-settings-" + Guid.NewGuid(), "connection.json");
                try
                {
                    if (ConnectionSettings.Load(settingsPath).KeepUrl) throw new Exception("Fresh settings must use new URLs");
                    string originalUrl;
                    var saved = new ConnectionSettings { KeepUrl = true };
                    using (var first = new MirrorServer(form.Handle, view))
                    {
                        originalUrl = first.LocalUrl;
                        saved.Port = first.Port;
                        saved.Token = originalUrl.Split('#')[1];
                        saved.Save(settingsPath);
                    }
                    saved = ConnectionSettings.Load(settingsPath);
                    using (var restarted = new MirrorServer(form.Handle, view, saved))
                    {
                        if (restarted.LocalUrl != originalUrl) throw new Exception("Saved URL changed on restart");
                        bool blocked = false;
                        try { using var duplicate = new MirrorServer(form.Handle, view, saved); }
                        catch (Exception e) when (e.InnerException is SocketException) { blocked = true; }
                        if (!blocked) throw new Exception("Occupied saved port was not rejected");
                    }
                    saved.KeepUrl = false;
                    saved.Save(settingsPath);
                    if (ConnectionSettings.Load(settingsPath).KeepUrl) throw new Exception("New URL preference was not saved");
                    using var fresh = new MirrorServer(form.Handle, view);
                    if (fresh.LocalUrl.Split('#')[1] == saved.Token) throw new Exception("Fresh secret was reused");
                    log.Add("PASS: URL preference persists, saved URL survives restart, occupied port is rejected, and fresh secrets rotate");
                }
                finally
                {
                    if (File.Exists(settingsPath)) File.Delete(settingsPath);
                    Directory.Delete(Path.GetDirectoryName(settingsPath)!);
                }
                using var server = new MirrorServer(form.Handle, view);
                using var http = new HttpClient();
                var response = await http.GetAsync(server.LocalUrl.Split('#')[0]);
                if (!response.IsSuccessStatusCode || !(await response.Content.ReadAsStringAsync()).Contains("Enable sound")) throw new Exception("HTML endpoint failed");
                log.Add("PASS: browser UI served over local TCP HTTP without URL ACL registration");
                using (var bad = new HttpRequestMessage(HttpMethod.Get, server.LocalUrl.Split('#')[0] + "ws?token=wrong"))
                {
                    bad.Headers.Add("Origin", $"http://127.0.0.1:{server.Port}");
                    if ((await http.SendAsync(bad)).StatusCode != HttpStatusCode.Forbidden) throw new Exception("Bad token accepted");
                }
                log.Add("PASS: invalid secret rejected");
                using (var badHost = new HttpRequestMessage(HttpMethod.Get, server.LocalUrl.Split('#')[0]))
                {
                    badHost.Headers.Host = $"attacker.example:{server.Port}";
                    if ((await http.SendAsync(badHost)).StatusCode != HttpStatusCode.Forbidden) throw new Exception("DNS host accepted");
                }
                log.Add("PASS: DNS rebinding host rejected");
                string token = server.LocalUrl.Split('#')[1];
                using (var badOrigin = new ClientWebSocket())
                {
                    badOrigin.Options.SetRequestHeader("Origin", "http://attacker.example");
                    bool rejected = false;
                    try { await badOrigin.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws?token={token}"), CancellationToken.None); } catch (WebSocketException) { rejected = true; }
                    if (!rejected) throw new Exception("Foreign origin accepted");
                }
                log.Add("PASS: cross-origin WebSocket rejected even with a valid token");
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{server.Port}");
                using var deadline = new CancellationTokenSource(60000);
                await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws?token={token}"), deadline.Token);
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"audio\",\"enabled\":true}"), WebSocketMessageType.Text, true, deadline.Token);
                // Wait until a real frame arrives, then publish one known audio chunk through the native ring protocol.
                var buffer = new byte[1024 * 1024];
                async Task<byte[]> Receive()
                {
                    using var bytes = new MemoryStream(); WebSocketReceiveResult part;
                    do { part = await ws.ReceiveAsync(buffer, deadline.Token); bytes.Write(buffer, 0, part.Count); } while (!part.EndOfMessage);
                    return bytes.ToArray();
                }
                byte[] packet;
                do { packet = await Receive(); } while (packet[0] != 1);
                using (var image = Image.FromStream(new MemoryStream(packet, 1, packet.Length - 1))) if (image.Width < 1) throw new Exception("Bad frame");
                log.Add("PASS: authenticated WebSocket delivers a real window JPEG");
                const long slot = 64 + 65536;
                view.Write(slot + 4, 28); view.Write(slot + 8, 48000); view.Write(slot + 12, 2); view.Write(slot + 16, 2);
                view.Write(slot + 20, 0.25f); view.Write(slot + 24, -0.25f); view.Write(slot + 28, 0.5f); view.Write(slot + 32, -0.5f);
                view.Write(slot, 1); view.Write(0, 1);
                do { packet = await Receive(); } while (packet[0] != 2);
                if (packet.Length != 29 || BitConverter.ToInt32(packet, 1) != 48000 || BitConverter.ToSingle(packet, 13) != 0.25f) throw new Exception("Audio protocol corruption");
                log.Add("PASS: shared audio ring delivers exact sample rate, frame count and float samples over WebSocket");
                using (var cover = new Form { Text = "Unrelated foreground application", Bounds = form.Bounds })
                {
                    cover.Show(); cover.Activate();
                    await Task.Delay(100);
                    var originalCursor = Cursor.Position;
                    var drain = Task.Run(async () => { try { var buffer = new byte[65536]; while (ws.State == WebSocketState.Open) await ws.ReceiveAsync(buffer, deadline.Token); } catch { } });
                    var foreground = Native.GetForegroundWindow();
                    if (foreground != cover.Handle) log.Add("NOTE: foreground activation unavailable; comparing actual foreground/cursor, not claiming a covered-window foreground test");
                    async Task Send(object input) { await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(input), WebSocketMessageType.Text, true, deadline.Token); }
                    async Task ClickAt(Point point, int button = 0)
                    {
                        var bounds = Native.SceneBounds(form.Handle);
                        await Send(new { type = "click", x = (point.X - bounds.Left) / (double)(bounds.Right - bounds.Left), y = (point.Y - bounds.Top) / (double)(bounds.Bottom - bounds.Top), button });
                        await Task.Delay(200);
                    }
                    async Task Key(string key) { await Send(new { type = "key", key }); await Task.Delay(150); }
                    async Task MenuChoice(int index)
                    {
                        using var menu = JsonDocument.Parse(Native.MenuSnapshot(form.Handle));
                        await Send(new { type = "menu", generation = menu.RootElement.GetProperty("generation").GetUInt32(), index });
                        await Task.Delay(200);
                    }
                    GetMenuItemRect(form.Handle, form.Bar, 0, out var barItem);
                    await ClickAt(new Point((barItem.Left + barItem.Right) / 2, (barItem.Top + barItem.Bottom) / 2));
                    if (!Native.ActiveMenu(form.Handle)) throw new Exception("Menu-bar click did not open a browser menu: " + Native.InputDiagnostic);
                    var popup = FindWindowEx(0, 0, "#32768", null);
                    if (popup != 0) throw new Exception("Remote menu unexpectedly created a native host popup");
                    using (var menuImage = Image.FromStream(new MemoryStream(Native.Snapshot(form.Handle) ?? throw new Exception("Menu capture failed"))))
                        if (menuImage.Width < form.Width) throw new Exception("Bad menu scene size");
                    await MenuChoice(0);
                    if (form.MenuCommands != 1 || form.SearchText == null) throw new Exception("Menu keyboard selection did not open Search");
                    if (Native.GetForegroundWindow() != foreground || Cursor.Position != originalCursor) throw new Exception($"Opening Search disturbed host: foreground {foreground}->{Native.GetForegroundWindow()} (main={form.Handle}, search={form.Search?.Handle}, cover={cover.Handle}), cursor {originalCursor}->{Cursor.Position}");
                    await Send(new { type = "text", text = "Search \u03a9" }); await Task.Delay(200);
                    if (form.SearchText.Text != "Search \u03a9") throw new Exception("Menu-opened dialog did not receive Unicode text: " + form.SearchText.Text + "; " + Native.InputDiagnostic);
                    var dialogBounds = Native.SceneBounds(form.Handle);
                    if (dialogBounds.Right < form.Search!.Right) throw new Exception("Menu-opened dialog was not included in scene");
                    await Send(new { type = "closeDialog" }); await Task.Delay(200);
                    if (!form.Search.IsDisposed) throw new Exception("Remote dialog close failed");
                    if (Native.GetForegroundWindow() != foreground || Cursor.Position != originalCursor) throw new Exception($"Closing Search disturbed host: foreground {foreground}->{Native.GetForegroundWindow()}, cursor {originalCursor}->{Cursor.Position}");
                    log.Add("PASS: native menu bar commands rendered without a host popup, owned dialog capture and Unicode text routing");
                    var contextPoint = form.PointToScreen(new Point(190, 82));
                    await ClickAt(contextPoint, 2);
                    if (!Native.ActiveMenu(form.Handle)) throw new Exception("Right-click did not open a browser context menu");
                    await MenuChoice(1); await MenuChoice(0);
                    if (form.MenuCommands != 2) throw new Exception("Submenu keyboard command failed");
                    log.Add("PASS: intercepted native context menu and submenu command selection");
                    await ClickAt(contextPoint, 2);
                    await Key("Escape");
                    if (Native.ActiveMenu(form.Handle)) throw new Exception("Escape did not dismiss menu");
                    await ClickAt(contextPoint, 2);
                    await Send(new { type = "cancel" }); await Task.Delay(200);
                    if (Native.ActiveMenu(form.Handle)) throw new Exception("Explicit menu cancellation failed");
                    if (Native.GetForegroundWindow() != foreground || Cursor.Position != originalCursor) throw new Exception("Menu input changed foreground or cursor");
                    log.Add("PASS: Escape and explicit cancellation dismiss native menus without changing foreground/cursor");
                    await ClickAt(contextPoint, 2);
                    await Task.Delay(5500);
                    if (Native.ActiveMenu(form.Handle)) throw new Exception("Menu watchdog did not cancel an abandoned menu");
                    log.Add("PASS: missing browser heartbeat cancels an abandoned context menu");
                    var center = form.PointToScreen(new Point(190, 82));
                    var click = JsonSerializer.SerializeToUtf8Bytes(new { type = "click", x = (center.X - form.Left) / (double)form.Width, y = (center.Y - form.Top) / (double)form.Height, button = 0 });
                    await ws.SendAsync(click, WebSocketMessageType.Text, true, deadline.Token);
                    await Task.Delay(250);
                    if (form.Clicks != 1) throw new Exception("Remote input did not activate the test button " + button.Handle + ": " + Native.InputDiagnostic);
                    if (Native.GetForegroundWindow() != foreground || Cursor.Position != originalCursor) throw new Exception("Background click changed the foreground window or physical cursor");
                    log.Add("PASS: remote click activates a covered background button without changing foreground or cursor");
                    center = textBox.PointToScreen(new Point(textBox.Width / 2, textBox.Height / 2));
                    click = JsonSerializer.SerializeToUtf8Bytes(new { type = "click", x = (center.X - form.Left) / (double)form.Width, y = (center.Y - form.Top) / (double)form.Height, button = 0 });
                    await ws.SendAsync(click, WebSocketMessageType.Text, true, deadline.Token);
                    await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "text", text = "Background \u03a9" }), WebSocketMessageType.Text, true, deadline.Token);
                    await Task.Delay(200);
                    if (textBox.Text != "Background \u03a9") throw new Exception("Background Unicode input failed: " + textBox.Text);
                    await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "key", key = "a" }), WebSocketMessageType.Text, true, deadline.Token);
                    await Task.Delay(100);
                    if (textBox.Text != "Background \u03a9a") throw new Exception("Background key input failed: " + textBox.Text);
                    if (Native.GetForegroundWindow() != foreground || Cursor.Position != originalCursor) throw new Exception("Background text changed the foreground window or physical cursor");
                    log.Add("PASS: Unicode input reaches the selected background field without disturbing the foreground application");
                    var start = slider.PointToScreen(new Point(13, 12));
                    var end = slider.PointToScreen(new Point(slider.Width - 16, 12));
                    foreach (var item in new[] { ("down", start), ("move", end), ("up", end) })
                        await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = item.Item1, x = (item.Item2.X - form.Left) / (double)form.Width, y = (item.Item2.Y - form.Top) / (double)form.Height }), WebSocketMessageType.Text, true, deadline.Token);
                    await Task.Delay(200);
                    if (slider.Value < 80) throw new Exception("Background slider drag failed: " + slider.Value);
                    if (Native.GetForegroundWindow() != foreground || Cursor.Position != originalCursor) throw new Exception("Background drag changed the foreground window or cursor");
                    log.Add("PASS: covered slider drags without moving the local cursor or changing the foreground application");
                }
                ws.Abort();
                log.Add("ALL TESTS PASSED");
                Environment.ExitCode = 0;
            }
            catch (Exception e) { log.Add("FAIL: " + e); Environment.ExitCode = 1; }
            finally { if (Native.DispatchWindow != 0) { DestroyInputBridge(Native.DispatchWindow); Native.DispatchWindow = 0; } File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "self-test-results.txt"), log); form.Close(); }
        };
        Application.Run(form);
    }
}
