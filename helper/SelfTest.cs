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
    sealed class TestForm : Form
    {
        public nint ButtonHandle;
        public int Clicks;
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x111 && message.LParam == ButtonHandle && ((long)message.WParam >> 16) == 0) Clicks++;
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
                using var deadline = new CancellationTokenSource(8000);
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
                    var foreground = Native.GetForegroundWindow();
                    if (foreground != cover.Handle) throw new Exception("Test needs an interactive desktop to verify foreground preservation");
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
