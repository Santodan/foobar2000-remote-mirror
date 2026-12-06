#include "background_input.h"
extern "C" __declspec(dllexport) HWND __cdecl CreateInputBridge(HWND main) { return background_input::create(main); }
extern "C" __declspec(dllexport) void __cdecl DestroyInputBridge(HWND bridge) { DestroyWindow(bridge); }
extern "C" __declspec(dllexport) BOOL __cdecl TrackTestMenu(HMENU menu, UINT flags, HWND owner) { return TrackPopupMenuEx(menu, flags, 0, 0, owner, nullptr); }
