#pragma once
#include <windows.h>
#include <tlhelp32.h>
#include <string>
#include <vector>
#include <algorithm>

// Render native HMENU contents in the browser instead of opening a host popup.
// Context-menu callers retain their HMENU and receive the normal return value/
// WM_COMMAND semantics. Local TrackPopupMenu calls use the untouched OS API.
namespace remote_menu {
constexpr size_t capacity = 65536;
struct Level { HMENU menu; int position; };
struct Session {
 HWND owner = nullptr;
 std::vector<Level> levels;
 bool running = false;
 UINT command = 0;
 uint32_t generation = 0;
 ULONGLONG lastContact = 0;
};
inline thread_local Session session;
inline bool (*remoteDispatch)() = nullptr;
inline HANDLE mapping = nullptr;
inline unsigned char* memory = nullptr;
using TrackEx = BOOL (WINAPI*)(HMENU, UINT, int, int, HWND, LPTPMPARAMS);
using Track = BOOL (WINAPI*)(HMENU, UINT, int, int, int, HWND, const RECT*);
inline TrackEx originalEx = nullptr;
inline Track original = nullptr;
inline std::wstring mappingName(HWND bridge) {
 return L"Local\\foobar.RemoteMirror.Menu.v2." + std::to_wstring(GetCurrentProcessId()) + L"." + std::to_wstring(reinterpret_cast<uintptr_t>(bridge));
}
inline std::string quote(const std::wstring& text) {
 int size = WideCharToMultiByte(CP_UTF8, 0, text.data(), (int)text.size(), nullptr, 0, nullptr, nullptr);
 std::string utf8(size, '\0');
 if (size) WideCharToMultiByte(CP_UTF8, 0, text.data(), (int)text.size(), utf8.data(), size, nullptr, nullptr);
 std::string result = "\"";
 for (unsigned char ch : utf8) {
  if (ch == '"' || ch == '\\') { result += '\\'; result += ch; }
  else if (ch < 32) { char escape[7]; wsprintfA(escape, "\\u%04x", ch); result += escape; }
  else result += ch;
 }
 return result + "\"";
}
inline void write(const std::string& json) {
 if (!memory) return;
 const auto& text = json.size() <= capacity - 8 ? json : std::string("{\"open\":false}");
 InterlockedIncrement(reinterpret_cast<LONG*>(memory));
 auto size = static_cast<uint32_t>(text.size());
 memcpy(memory + 4, &size, 4);
 memcpy(memory + 8, text.data(), size);
 MemoryBarrier();
 InterlockedIncrement(reinterpret_cast<LONG*>(memory));
}
inline bool active() { return session.running; }
inline void contact() { session.lastContact = GetTickCount64(); }
inline void cancel() { session.running = false; write("{\"open\":false}"); }
inline void publish() {
 ++session.generation;
 HMENU menu = session.levels.back().menu;
 std::string json = "{\"open\":true,\"generation\":" + std::to_string(session.generation) +
  ",\"back\":" + (session.levels.size() > 1 ? "true" : "false") + ",\"items\":[";
 int count = GetMenuItemCount(menu);
 for (int i = 0; i < count; ++i) {
  wchar_t text[2048] = {};
  MENUITEMINFOW info = { sizeof(info) };
  info.fMask = MIIM_STRING | MIIM_STATE | MIIM_FTYPE | MIIM_SUBMENU;
  info.dwTypeData = text; info.cch = 2047;
  if (!GetMenuItemInfoW(menu, i, TRUE, &info)) { cancel(); return; }
  if (i) json += ',';
  json += "{\"index\":" + std::to_string(i) + ",\"text\":" + quote(text) +
   ",\"enabled\":" + ((info.fState & (MFS_DISABLED | MFS_GRAYED)) ? "false" : "true") +
   ",\"separator\":" + ((info.fType & MFT_SEPARATOR) ? "true" : "false") +
   ",\"checked\":" + ((info.fState & MFS_CHECKED) ? "true" : "false") +
   ",\"submenu\":" + (info.hSubMenu ? "true" : "false") + "}";
 }
 json += "]}";
 if (json.size() > capacity - 8) { cancel(); return; }
 write(json);
}
inline bool choose(uint32_t generation, int index) {
 if (!active() || generation != session.generation) return false;
 contact();
 if (index == -1) {
  if (session.levels.size() <= 1) { cancel(); return true; }
  auto level = session.levels.back(); session.levels.pop_back();
  SendMessageW(session.owner, WM_UNINITMENUPOPUP, reinterpret_cast<WPARAM>(level.menu), 0);
  publish(); return true;
 }
 HMENU menu = session.levels.back().menu;
 if (index < 0 || index >= GetMenuItemCount(menu)) return false;
 MENUITEMINFOW info = { sizeof(info) }; info.fMask = MIIM_STATE | MIIM_FTYPE | MIIM_SUBMENU | MIIM_ID;
 if (!GetMenuItemInfoW(menu, index, TRUE, &info) || (info.fState & (MFS_DISABLED | MFS_GRAYED)) || (info.fType & MFT_SEPARATOR)) return false;
 SendMessageW(session.owner, WM_MENUSELECT, MAKEWPARAM(info.hSubMenu ? index : info.wID,
  (info.hSubMenu ? MF_POPUP : 0) | info.fState), reinterpret_cast<LPARAM>(menu));
 if (info.hSubMenu) {
  if (session.levels.size() >= 32) return false;
  SendMessageW(session.owner, WM_INITMENUPOPUP, reinterpret_cast<WPARAM>(info.hSubMenu), MAKELPARAM(index, 0));
  session.levels.push_back({info.hSubMenu, index}); publish();
 } else {
  session.command = info.wID; session.running = false;
 }
 return true;
}
inline BOOL track(HMENU menu, UINT flags, HWND owner, int position = 0) {
 if (active() || !IsMenu(menu)) return FALSE;
 session.owner = owner; session.command = 0; session.running = true;
 session.levels = {{menu, position}}; contact();
 SendMessageW(owner, WM_ENTERMENULOOP, TRUE, 0);
 SendMessageW(owner, WM_INITMENUPOPUP, reinterpret_cast<WPARAM>(menu), MAKELPARAM(position, 0));
 publish();
 // Keep the UI responsive while the original context-menu caller retains its
 // HMENU. No native popup, mouse capture, foreground change, or cursor motion.
 while (active()) {
  if (!IsWindow(owner) || GetTickCount64() - session.lastContact > 5000) { cancel(); break; }
  DWORD wait = MsgWaitForMultipleObjectsEx(0, nullptr, 100, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
  if (wait == WAIT_FAILED) { cancel(); break; }
  MSG msg;
  while (active() && PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
   if (msg.message == WM_QUIT) { cancel(); PostQuitMessage((int)msg.wParam); break; }
   if ((msg.message >= WM_MOUSEFIRST && msg.message <= WM_MOUSELAST) ||
       (msg.message >= WM_KEYFIRST && msg.message <= WM_KEYLAST) || msg.message == WM_NCLBUTTONDOWN) {
    // Local control takes priority. Let the ordinary UI pump handle it after
    // the remote activation guard unwinds.
    cancel(); PostMessageW(msg.hwnd, msg.message, msg.wParam, msg.lParam); break;
   }
   TranslateMessage(&msg); DispatchMessageW(&msg);
  }
 }
 write("{\"open\":false}");
 for (auto it = session.levels.rbegin(); it != session.levels.rend(); ++it)
  SendMessageW(owner, WM_UNINITMENUPOPUP, reinterpret_cast<WPARAM>(it->menu), 0);
 SendMessageW(owner, WM_MENUSELECT, MAKEWPARAM(0xffff, 0xffff), 0);
 SendMessageW(owner, WM_EXITMENULOOP, TRUE, 0);
 UINT result = session.command;
 session.levels.clear(); session.owner = nullptr;
 if (flags & TPM_RETURNCMD) return result;
 if (result && !(flags & TPM_NONOTIFY)) SendMessageW(owner, WM_COMMAND, result, 0);
 return TRUE;
}
inline BOOL WINAPI trackEx(HMENU menu, UINT flags, int x, int y, HWND owner, LPTPMPARAMS parameters) {
 if (remoteDispatch && remoteDispatch()) return track(menu, flags, owner);
 return originalEx(menu, flags, x, y, owner, parameters);
}
inline BOOL WINAPI trackOld(HMENU menu, UINT flags, int x, int y, int reserved, HWND owner, const RECT* rect) {
 if (remoteDispatch && remoteDispatch()) return track(menu, flags, owner);
 return original(menu, flags, x, y, reserved, owner, rect);
}
// Patch named imports, not function code. Refresh before remote dispatch so
// components loaded after sharing starts are included. Restore only our own
// replacements; other hook owners are never overwritten.
inline void patchModule(HMODULE module, bool restore) {
 auto base = reinterpret_cast<unsigned char*>(module);
 auto dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
 if (dos->e_magic != IMAGE_DOS_SIGNATURE) return;
 auto nt = reinterpret_cast<IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
 if (nt->Signature != IMAGE_NT_SIGNATURE) return;
 auto directory = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
 if (!directory.VirtualAddress) return;
 auto imports = reinterpret_cast<IMAGE_IMPORT_DESCRIPTOR*>(base + directory.VirtualAddress);
 for (; imports->Name; ++imports) {
  auto thunk = reinterpret_cast<IMAGE_THUNK_DATA*>(base + imports->FirstThunk);
  for (; thunk->u1.Function; ++thunk) {
   auto value = reinterpret_cast<void*>(thunk->u1.Function);
   void* replacement = nullptr;
   if (!restore && value == reinterpret_cast<void*>(originalEx)) replacement = reinterpret_cast<void*>(trackEx);
   if (!restore && value == reinterpret_cast<void*>(original)) replacement = reinterpret_cast<void*>(trackOld);
   if (restore && value == reinterpret_cast<void*>(trackEx)) replacement = reinterpret_cast<void*>(originalEx);
   if (restore && value == reinterpret_cast<void*>(trackOld)) replacement = reinterpret_cast<void*>(original);
   if (replacement) {
    DWORD protection;
    if (VirtualProtect(&thunk->u1.Function, sizeof(thunk->u1.Function), PAGE_READWRITE, &protection)) {
     InterlockedExchangePointer(reinterpret_cast<void* volatile*>(&thunk->u1.Function), replacement);
     DWORD ignored; VirtualProtect(&thunk->u1.Function, sizeof(thunk->u1.Function), protection, &ignored);
    }
   }
  }
 }
}
inline void refreshHooks(bool restore = false) {
 HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE, GetCurrentProcessId());
 if (snapshot == INVALID_HANDLE_VALUE) return;
 MODULEENTRY32W module = {sizeof(module)};
 if (Module32FirstW(snapshot, &module)) do { patchModule(module.hModule, restore); } while (Module32NextW(snapshot, &module));
 CloseHandle(snapshot);
}
inline bool initialize(HWND bridge, bool (*dispatch)()) {
 remoteDispatch = dispatch;
 auto user = GetModuleHandleW(L"user32.dll");
 originalEx = reinterpret_cast<TrackEx>(GetProcAddress(user, "TrackPopupMenuEx"));
 original = reinterpret_cast<Track>(GetProcAddress(user, "TrackPopupMenu"));
 if (!originalEx || !original) return false;
 auto name = mappingName(bridge);
 mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, capacity, name.c_str());
 if (!mapping || GetLastError() == ERROR_ALREADY_EXISTS) return false;
 memory = static_cast<unsigned char*>(MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, capacity));
 if (!memory) return false;
 ZeroMemory(memory, capacity); write("{\"open\":false}");
 refreshHooks();
 return true;
}
inline void shutdown() {
 cancel(); refreshHooks(true); remoteDispatch = nullptr;
 if (memory) UnmapViewOfFile(memory);
 if (mapping) CloseHandle(mapping);
 memory = nullptr; mapping = nullptr;
}
}
