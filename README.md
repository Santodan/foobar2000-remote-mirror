# foobar2000 Remote Mirror

A Windows x86 component targeting foobar2000 **2.24.5**. Open its secret LAN URL in a second device's browser to see the actual foobar2000 interface, control it, and listen to its playback.

The interface is a live image of your existing foobar2000 window, including its current theme and panels. The component captures audio through foobar2000's playback stream API; it does not record other applications or the microphone.

## Version 1.0.0: persistent connection URLs

The connection window now offers **Keep the same URL between sessions**. Enable it to reuse the current port and secret link across restarts, or leave it disabled to generate a fresh URL on each start. Reserve the PC's LAN IP in your router to keep the complete URL stable. An occupied saved port produces an error rather than silently changing the link.

### Background control

Remote clicks, text and slider dragging now go through an in-process input dispatcher. It blocks control-induced focus/activation while handling a remote message. The helper no longer calls `SetForegroundWindow`, `SetCursorPos`, or `SendInput`. foobar2000 can remain behind another application while you control it from the browser.

Install this package through Components and restart foobar2000 to update both the native component and helper. Stop the old sharing session before applying the update. Do not replace only the helper executable: version 0.1.1 requires the new native input bridge.

## Install and connect

Download the `.fb2k-component` installer from [Releases](https://github.com/Santodan/foobar2000-remote-mirror/releases). You do not need to build the source to install it.

1. In foobar2000, open **File → Preferences → Components → Install…**.
2. Select the downloaded `foo_remote_mirror-1.0.0.fb2k-component`, apply the change, and restart foobar2000.
3. Select **File → Start Remote Mirror**.
4. Copy a LAN URL from the connection window. Open the complete URL, including everything after `#`, on the second device connected to the same network.
5. Click **Enable sound** in the browser. Browsers require this user action before playing audio.

If Windows Firewall asks, allow **RemoteMirror.exe** on **Private networks**. Do not configure router port forwarding. Guest Wi-Fi networks with device isolation cannot connect to the main PC. The component accepts loopback and private IPv4 clients. Publicly routed LAN address ranges and IPv6-only networks are not supported in this version.

Closing the connection window hides it in the notification area. Its tray icon can show the connection URL or stop sharing. **File → Stop Remote Mirror** also stops the session. Sharing stops when foobar2000 exits. It does not start automatically with foobar2000.

By default, each start creates a new port and secret link. Enable **Keep the same URL between sessions** in the connection window to save the current port and secret for future starts, including after restarting foobar2000 or Windows. Uncheck it to generate new URLs on subsequent starts; the current session is not interrupted. Preferences are stored under `%LOCALAPPDATA%\RemoteMirror`, separately for each helper installation directory.

For a truly stable LAN URL, reserve your PC's IP address in your router's DHCP settings. The plugin cannot prevent IP address changes. If the saved port is unavailable, starting sharing reports an error instead of silently changing the URL. A saved link continues to grant access: to replace it, uncheck the option, stop and start sharing, then check the option again to save the new link.

The helper includes its own x86 .NET runtime. No Python, FFmpeg, web server, browser extension, or separate .NET installation is needed.

## Browser controls

- Click or tap the mirrored interface to activate its controls. Double-click to open or play items. Click native menu-bar items or right-click for context menus: their native commands, submenus, enabled states and checkmarks are rendered in the browser, without opening a blocking Windows popup on the host. Use arrows, Enter, Escape or **Dismiss menu** to navigate or cancel. Disconnection, a hidden browser page, or five seconds without a browser heartbeat cancels an abandoned menu.
- Dialogs opened by commands appear in the mirror. Click their fields or use **Send text**; **Close dialog** closes the topmost owned dialog, never the main player window.
- Use **Search music** or **Ctrl+F** in the browser to run foobar2000's native playlist Search command directly, without opening the Edit menu. Its owned search window is included in the mirror, and the helper selects its text field for keyboard input and **Send text**. Both the component and helper must be updated. This searches the current playlist, not the entire media library.
- Drag seek and volume sliders with a mouse. Mouse wheel events scroll the panel under the pointer. On a touchscreen, tap a panel and use the browser page's **Scroll up/down** buttons.
- Select a control in the mirrored image to send ordinary letters, numbers, Space, Enter, Escape, arrows, and navigation keys. The remote text field sends Unicode text into the selected foobar2000 field. System shortcuts and Ctrl/Alt/Windows combinations are not forwarded.
- **Fit to screen / Actual size** changes the image size. Fullscreen depends on browser support.
- Browser volume is independent of the PC's speakers. Muting the browser does not stop playback on the PC.

## Conditions and limitations

- Keep the main Windows session unlocked and foobar2000 restored (not minimized). It can remain covered by other applications. Remote input targets its controls directly and does not move the physical mouse. Use one controlling browser at a time.
- The main window and its visible owned dialogs are captured. Native menu-bar items are supported; titlebars, window borders and system menus remain excluded. Menu support intercepts imported Windows `TrackPopupMenu` / `TrackPopupMenuEx` calls during remote input. Custom-drawn/nonstandard menus, dynamically resolved popup APIs, and owner-drawn entries without text may not be represented correctly. Some custom controls or shortcuts that require real foreground focus may not respond to background messages; there is no foreground-input fallback. Some hardware-accelerated/custom panels may not support Windows `PrintWindow` capture and can appear blank; custom themes need testing on the actual installation.
- Images update approximately six times per second. Visualizations will be less fluid than on the PC. Audio has network/browser buffering latency and is not synchronized precisely with the main speakers.
- Audio uses uncompressed 32-bit floating-point stereo PCM at the source sample rate. Mono is duplicated; multichannel playback forwards its first two channels rather than downmixing. Browser playback currently accepts rates from 8–384 kHz, subject to browser support. At 48 kHz, audio alone uses about 3.1 Mbit/s. Images add variable bandwidth.
- Background playback and playback with the second device locked depend on that device's browser and power policies. This version does not promise continuous mobile background playback.
- Use a trusted local network. HTTP/WebSocket traffic is unencrypted. Anyone with the secret URL on that network can operate foobar2000 and its dialogs. The token protects access, but it is not a substitute for network trust.
- The component and helper must run at the same privilege level as foobar2000. Running foobar2000 normally is recommended. The build is unsigned.

## Source and build

`component/main.cpp` is the native foobar2000 component. It registers the File menu commands and copies playback samples into a bounded shared-memory ring without network or pipe writes on the playback callback. `helper/` contains the Windows browser server, image capture, input forwarding, browser UI, and integration checks. The ring drops old chunks when a consumer falls behind; the network queues are bounded as well.

The background dispatcher and its activation guard are shared with a native test bridge in `component/background_input.h`. `RemoteInputTest.dll` is built beside the helper for development tests and is not installed in the component package.

The source uses the official [foobar2000 SDK 2024-12-03](https://www.foobar2000.org/SDK), compatible with the target player. Run `fetch-sdk.ps1` to download the pinned archive, verify its SHA256, and extract the SDK and license under `vendor/`. The SDK, build outputs and local test installations are excluded from Git. The self-contained helper includes Microsoft .NET and Windows Desktop runtime code; their license and notices accompany the package.

Build prerequisites: Windows, Visual Studio C++ Build Tools with a Windows SDK (v143 or v145 toolset), and .NET SDK 10. Run from PowerShell:

```powershell
.\fetch-sdk.ps1
.\build.ps1
```

If PowerShell blocks local scripts, invoke `powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1`; this applies only to that process. For a previously restored build, `-NoRestore` avoids another package restore.

The first build needs Internet access to restore the official .NET runtime packs. The script builds x86, publishes the self-contained helper, and creates the installable package. It never installs into your existing foobar2000 profile.

## Validation

After building the source (including `RemoteInputTest.dll`), run `dist/RemoteMirror.exe --self-test` through PowerShell's `Start-Process -Wait`. Results are saved beside the executable in `self-test-results.txt`. This opens a temporary test window, checks capture and WebSocket audio, rejects invalid tokens/foreign origins/DNS hosts, and controls a covered native button, text field and slider through the same native dispatcher used by foobar2000. The tests assert that the foreground window and cursor remain unchanged. The foreground check requires an interactive, unlocked desktop.

Validation performed during development:

- Native Release Win32 build and self-contained win-x86 helper publication passed.
- All fifteen integration checks passed, including browser-rendered menu-bar commands, context submenus, owned Search dialog capture and Unicode input, remote dialog closing, cancellation and heartbeat expiry, covered-window clicking, ordinary keyboard text, slider dragging, unchanged foreground window and unchanged local cursor. Menu coverage uses a native regression fixture; actual foobar2000 menus and third-party panels still need runtime validation.
- An isolated portable copy of the installed foobar2000 **2.24.5** loaded the component and launched the helper through **Start Remote Mirror**.
- A WAV played by that real player produced 48 kHz stereo audio packets at the authenticated WebSocket endpoint.

Firewall routing, mobile browser behavior, and custom themes should be checked on the target LAN. Local player test artifacts are confined to the ignored `test-host/` directory.
