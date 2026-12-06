#include <SDK/foobar2000.h>
#include <SDK/playback_stream_capture.h>
#include <SDK/menu_helpers.h>
#include <windows.h>
#include <shellapi.h>
#include <string>
#include <algorithm>
#include "background_input.h"

DECLARE_COMPONENT_VERSION("Remote Mirror", "1.0.0", "Browser window mirroring and background control with foobar2000 audio streaming. Windows x86.");
VALIDATE_COMPONENT_FILENAME("foo_remote_mirror.dll");

namespace {
HANDLE mapping = nullptr;
unsigned char* memory = nullptr;
PROCESS_INFORMATION helper = {};
LONG sequence = 0;
bool active = false;
HWND inputWindow = nullptr;
constexpr unsigned slots = 64, slotSize = 65536;

class Capture : public playback_stream_capture_callback {
public:
 void on_chunk(const audio_chunk& chunk) override {
  if (!active || !memory || !chunk.get_channels() || WaitForSingleObject(helper.hProcess, 0) != WAIT_TIMEOUT) return;
  const unsigned channels = chunk.get_channels();
  for (size_t base = 0; base < chunk.get_sample_count(); base += 4096) {
   unsigned count = (unsigned)std::min<size_t>(4096, chunk.get_sample_count() - base);
   LONG next = sequence + 1;
   auto slot = memory + 64 + (next % slots) * slotSize;
   // Mark the slot invalid while overwriting it. Publish only after all samples are copied.
   InterlockedExchange((LONG*)slot, 0);
   auto header = (unsigned*)(slot + 8);
   header[0] = chunk.get_srate(); header[1] = 2; header[2] = count;
   float* out = (float*)(slot + 20);
   auto in = chunk.get_data() + base * channels;
   for (unsigned n = 0; n < count; ++n) {
    out[n * 2] = (float)in[n * channels];
    out[n * 2 + 1] = (float)in[n * channels + (channels > 1 ? 1 : 0)];
   }
   *(unsigned*)(slot + 4) = 12 + count * 8;
   InterlockedExchange((LONG*)slot, next);
   InterlockedExchange((LONG*)memory, next);
   sequence = next;
  }
 }
} capture;

void stop() {
 if (active) playback_stream_capture::get()->remove_callback(&capture);
 active = false;
 if (helper.hProcess) {
  // The helper observes the mapping flag and exits gracefully, releasing the listener.
  if (memory) InterlockedExchange((LONG*)(memory + 4), 1);
  CloseHandle(helper.hProcess); CloseHandle(helper.hThread); helper = {};
 }
 if (memory) UnmapViewOfFile(memory);
 if (mapping) CloseHandle(mapping);
 memory = nullptr; mapping = nullptr;
 if (inputWindow) DestroyWindow(inputWindow);
 inputWindow = nullptr;
}

void start() {
 if (active && WaitForSingleObject(helper.hProcess, 0) == WAIT_TIMEOUT) {
  popup_message::g_show("Remote Mirror is running. Use its tray icon to show the connection URL or stop sharing.", "Remote Mirror");
  return;
 }
 stop();
  background_input::openSearch = []() { return standard_commands::main_playlist_search(); };
  inputWindow = background_input::create(core_api::get_main_window());
 if (!inputWindow) { popup_message::g_show("Cannot create the background input dispatcher.", "Remote Mirror"); return; }
 GUID id; CoCreateGuid(&id); wchar_t guid[40]; StringFromGUID2(id, guid, 40);
 std::wstring name = L"Local\\foobar-remote-" + std::wstring(guid);
 mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, 64 + slots * slotSize, name.c_str());
 if (mapping) memory = (unsigned char*)MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, 0);
 if (!memory) { stop(); popup_message::g_show("Cannot allocate the audio stream buffer.", "Remote Mirror"); return; }
 ZeroMemory(memory, 64 + slots * slotSize); sequence = 0;
 std::wstring dll = pfc::stringcvt::string_wide_from_utf8(core_api::get_my_full_path()).get_ptr();
 std::wstring exe = dll.substr(0, dll.find_last_of(L"\\/")) + L"\\RemoteMirror.exe";
 std::wstring command = L"\"" + exe + L"\" --pid " + std::to_wstring(GetCurrentProcessId()) +
  L" --hwnd " + std::to_wstring((uintptr_t)core_api::get_main_window()) + L" --dispatch " + std::to_wstring((uintptr_t)inputWindow) + L" --map \"" + name + L"\"";
 STARTUPINFOW si = {}; si.cb = sizeof(si);
 if (!CreateProcessW(exe.c_str(), &command[0], nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &helper)) {
  stop(); popup_message::g_show("Cannot start RemoteMirror.exe. Keep all component package files together.", "Remote Mirror"); return;
 }
 playback_stream_capture_v2::get()->add_callback_v2(&capture, 0.02);
 active = true;
}

const GUID startId = {0x46f77541,0x94a1,0x4508,{0x9e,0x59,0x20,0x74,0x34,0x23,0xad,0x01}};
const GUID stopId = {0x46f77541,0x94a1,0x4508,{0x9e,0x59,0x20,0x74,0x34,0x23,0xad,0x02}};
class Menu : public mainmenu_commands {
public:
 t_uint32 get_command_count() override { return 2; }
 GUID get_command(t_uint32 i) override { return i ? stopId : startId; }
 void get_name(t_uint32 i, pfc::string_base& s) override { s = i ? "Stop Remote Mirror" : "Start Remote Mirror"; }
 bool get_description(t_uint32, pfc::string_base& s) override { s = "Share the actual foobar2000 window and audio with a browser on your LAN."; return true; }
 GUID get_parent() override { return mainmenu_groups::file; }
 void execute(t_uint32 i, service_ptr_t<service_base>) override { if (i) stop(); else start(); }
};
mainmenu_commands_factory_t<Menu> menu;
class Quit : public initquit { public: void on_quit() override { stop(); } };
initquit_factory_t<Quit> quit;
}
