#pragma once
#include <windows.h>
#include <windowsx.h>
#include <cstdint>
#include <unordered_map>
#include "remote_menu.h"

// All state and dispatch belong to the player's UI thread.
namespace background_input {
constexpr ULONG_PTR protocol = 0x524d0002;
constexpr UINT searchCommand = WM_APP + 0x524;
constexpr UINT cancelCommand = WM_APP + 0x525;
constexpr UINT heartbeat = WM_APP + 0x526;
constexpr UINT queuedInput = WM_APP + 0x527;
constexpr UINT menuChoice = WM_APP + 0x528;
struct Packet { uint32_t target, message, wparam; int32_t lparam; };
struct State {
 HWND main, bridge;
 std::unordered_map<UINT_PTR, Packet> pending;
 UINT_PTR next = 0;
 unsigned depth = 0;
};
inline thread_local State* current = nullptr;
inline bool (*openSearch)() = nullptr;
inline LRESULT CALLBACK guard(int code, WPARAM wparam, LPARAM lparam) {
 if (current && current->depth && (code == HCBT_ACTIVATE || code == HCBT_SETFOCUS)) return 1;
 return CallNextHookEx(nullptr, code, wparam, lparam);
}
inline bool belongs(HWND target) {
 DWORD process = 0;
 DWORD thread = GetWindowThreadProcessId(target, &process);
 if (!current || process != GetCurrentProcessId() || thread != GetCurrentThreadId()) return false;
 if (target == current->main || IsChild(current->main, target)) return true;
 HWND root = GetAncestor(target, GA_ROOT);
 for (unsigned i = 0; root && i < 32; ++i, root = GetWindow(root, GW_OWNER))
  if (root == current->main) return true;
 return false;
}
inline bool interceptMenu() { return current && current->depth != 0; }
inline LRESULT CALLBACK procedure(HWND window, UINT message, WPARAM wparam, LPARAM lparam) {
 auto state = reinterpret_cast<State*>(GetWindowLongPtrW(window, GWLP_USERDATA));
 if (message == WM_COPYDATA && state) {
  auto data = reinterpret_cast<COPYDATASTRUCT*>(lparam);
  if (!data || data->dwData != protocol || data->cbData != sizeof(Packet) || !data->lpData) return 0;
  const auto packet = *static_cast<const Packet*>(data->lpData);
  HWND target = reinterpret_cast<HWND>(static_cast<uintptr_t>(packet.target));
  if (!belongs(target)) return 0;
  if (target == state->main) {
   if (packet.message == heartbeat) { remote_menu::contact(); return 1; }
   if (packet.message == cancelCommand) { remote_menu::cancel(); return 1; }
   if (packet.message == menuChoice) { return remote_menu::choose(packet.wparam, packet.lparam) ? 1 : 0; }
  }
  const bool search = packet.message == searchCommand && target == state->main && openSearch;
  const bool closeDialog = packet.message == WM_CLOSE && target != state->main && target == GetAncestor(target, GA_ROOT);
  const bool menuBar = packet.message == WM_NCLBUTTONDOWN && packet.wparam == HTMENU && target == GetAncestor(target, GA_ROOT);
  if (!search && !menuBar && !closeDialog && !((packet.message >= WM_MOUSEMOVE && packet.message <= WM_MOUSEWHEEL) ||
      packet.message == WM_KEYDOWN || packet.message == WM_KEYUP || packet.message == WM_CHAR)) return 0;
  if (state->pending.size() >= 1024) { remote_menu::cancel(); return 0; }
  const auto id = ++state->next;
  state->pending.emplace(id, packet);
  if (!PostMessageW(window, queuedInput, id, 0)) { state->pending.erase(id); return 0; }
  return 1;
 }
 if (message == queuedInput && state) {
  auto found = state->pending.find(wparam);
  if (found == state->pending.end()) return 0;
  // Finish an existing virtual menu before processing a click on another bar
  // item or control. Requeue this entry so no native menu loop is nested.
  if (remote_menu::active()) { remote_menu::cancel(); PostMessageW(window, queuedInput, wparam, 0); return 0; }
  const auto packet = found->second; state->pending.erase(found);
  HWND target = reinterpret_cast<HWND>(static_cast<uintptr_t>(packet.target));
  if (!belongs(target)) return 0;
  remote_menu::refreshHooks();
  HHOOK hook = SetWindowsHookExW(WH_CBT, guard, nullptr, GetCurrentThreadId());
  if (!hook) return 0;
  ++state->depth;
  if (packet.message == searchCommand) { if (openSearch) openSearch(); }
  else if (packet.message == WM_NCLBUTTONDOWN) {
   HMENU bar = GetMenu(target);
   POINT point = { GET_X_LPARAM(packet.lparam), GET_Y_LPARAM(packet.lparam) };
   for (int i = 0; i < GetMenuItemCount(bar); ++i) {
    RECT rect;
    if (GetMenuItemRect(target, bar, i, &rect) && PtInRect(&rect, point)) {
     SendMessageW(target, WM_INITMENU, reinterpret_cast<WPARAM>(bar), 0);
     auto menu = GetSubMenu(bar, i);
     if (menu) remote_menu::track(menu, 0, target, i);
     break;
    }
   }
  }
  else SendMessageW(target, packet.message, packet.wparam, packet.lparam);
  --state->depth;
  UnhookWindowsHookEx(hook);
  return 0;
 }
 if (message == WM_DESTROY && state) {
  remote_menu::cancel();
  remote_menu::shutdown();
  current = nullptr;
  SetWindowLongPtrW(window, GWLP_USERDATA, 0);
  delete state;
 }
 return DefWindowProcW(window, message, wparam, lparam);
}
inline HWND create(HWND main) {
 if (current) return nullptr;
 WNDCLASSW type = {}; type.lpfnWndProc = procedure; type.hInstance = GetModuleHandleW(nullptr); type.lpszClassName = L"foobar.RemoteMirror.BackgroundInput.v2";
 RegisterClassW(&type);
 HWND window = CreateWindowExW(0, type.lpszClassName, L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, type.hInstance, nullptr);
 if (!window) return nullptr;
 current = new State{main, window};
 SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(current));
 if (!remote_menu::initialize(window, interceptMenu)) { DestroyWindow(window); return nullptr; }
 return window;
}
}
