#pragma once
#include <windows.h>
#include <cstdint>

// Shared by the component and the native regression test. All dispatch runs on the player UI thread.
namespace background_input {
constexpr ULONG_PTR protocol = 0x524d0001;
struct Packet { uint32_t target, message, wparam; int32_t lparam; };
inline thread_local unsigned dispatchDepth = 0;
inline LRESULT CALLBACK guard(int code, WPARAM wparam, LPARAM lparam) {
 if (dispatchDepth && (code == HCBT_ACTIVATE || code == HCBT_SETFOCUS)) return 1;
 return CallNextHookEx(nullptr, code, wparam, lparam);
}
inline LRESULT CALLBACK procedure(HWND window, UINT message, WPARAM wparam, LPARAM lparam) {
 if (message == WM_COPYDATA) {
  auto data = reinterpret_cast<COPYDATASTRUCT*>(lparam);
  if (data->dwData != protocol || data->cbData != sizeof(Packet) || !data->lpData) return 0;
  const auto packet = *static_cast<const Packet*>(data->lpData);
  HWND target = reinterpret_cast<HWND>(static_cast<uintptr_t>(packet.target));
  DWORD process = 0; GetWindowThreadProcessId(target, &process);
  HWND main = reinterpret_cast<HWND>(GetWindowLongPtrW(window, GWLP_USERDATA));
  if (process != GetCurrentProcessId() || (target != main && !IsChild(main, target) && GetAncestor(target, GA_ROOTOWNER) != main)) return 0;
  if (!((packet.message >= WM_MOUSEMOVE && packet.message <= WM_MOUSEWHEEL) || packet.message == WM_KEYDOWN || packet.message == WM_KEYUP || packet.message == WM_CHAR)) return 0;
  // Controls can call SetFocus from their mouse handlers. Deny activation/focus only while
  // handling this remote message; ordinary local input is unaffected.
  HHOOK hook = SetWindowsHookExW(WH_CBT, guard, nullptr, GetCurrentThreadId());
  if (!hook) return 0; // Never fall back to input that could steal focus.
  ++dispatchDepth;
  SendMessageW(target, packet.message, packet.wparam, packet.lparam);
  --dispatchDepth;
  UnhookWindowsHookEx(hook);
  return 1;
 }
 return DefWindowProcW(window, message, wparam, lparam);
}
inline HWND create(HWND main) {
 WNDCLASSW type = {}; type.lpfnWndProc = procedure; type.hInstance = GetModuleHandleW(nullptr); type.lpszClassName = L"foobar.RemoteMirror.BackgroundInput.v1";
 RegisterClassW(&type);
 HWND window = CreateWindowExW(0, type.lpszClassName, L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, type.hInstance, nullptr);
 if (window) SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(main));
 return window;
}
}
