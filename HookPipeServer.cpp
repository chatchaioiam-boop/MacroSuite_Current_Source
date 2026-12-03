#include "HookPipeServer.h"
#include "InputOverlay.h"
#include <string>
#include <atomic>
#include <thread>
#include <mutex>
#include <sstream>
#include <cstring>

namespace {
    std::atomic_bool g_stop{ false };
    std::thread g_thread;
    std::wstring g_pipeName;
    std::mutex g_pipeMutex;
    HANDLE g_activePipe = INVALID_HANDLE_VALUE;
    HANDLE g_stopEvent = nullptr;

    bool FinishIo(HANDLE pipe, OVERLAPPED& ov, DWORD& transferred) {
        HANDLE waits[] = { ov.hEvent, g_stopEvent };
        DWORD wait = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
        if (wait != WAIT_OBJECT_0) {
            CancelIoEx(pipe, &ov);
            DWORD ignored = 0;
            GetOverlappedResult(pipe, &ov, &ignored, TRUE);
            return false;
        }
        return GetOverlappedResult(pipe, &ov, &transferred, FALSE) != FALSE;
    }
    bool ConnectClient(HANDLE pipe) {
        OVERLAPPED ov{}; ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!ov.hEvent) return false;
        BOOL ok = ConnectNamedPipe(pipe, &ov);
        if (!ok) {
            DWORD error = GetLastError();
            if (error == ERROR_PIPE_CONNECTED) ok = TRUE;
            else if (error == ERROR_IO_PENDING) { DWORD bytes = 0; ok = FinishIo(pipe, ov, bytes); }
        }
        CloseHandle(ov.hEvent);
        return ok != FALSE;
    }
    bool ReadByte(HANDLE pipe, char& value) {
        OVERLAPPED ov{}; ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!ov.hEvent) return false;
        DWORD bytes = 0;
        BOOL ok = ReadFile(pipe, &value, 1, &bytes, &ov);
        if (!ok && GetLastError() == ERROR_IO_PENDING) ok = FinishIo(pipe, ov, bytes);
        CloseHandle(ov.hEvent);
        return ok && bytes == 1;
    }
    bool ReadLine(HANDLE pipe, std::string& line) {
        line.clear(); char ch{};
        for (;;) {
            if (!ReadByte(pipe, ch)) return false;
            if (ch == '\n') return true;
            if (ch != '\r') {
                if (line.size() >= 256) return false;
                line.push_back(ch);
            }
            if (g_stop.load(std::memory_order_acquire)) return false;
        }
    }
    bool WriteLine(HANDLE pipe, const char* value) {
        OVERLAPPED ov{}; ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!ov.hEvent) return false;
        DWORD bytes = 0; DWORD length = static_cast<DWORD>(strlen(value));
        BOOL ok = WriteFile(pipe, value, length, &bytes, &ov);
        if (!ok && GetLastError() == ERROR_IO_PENDING) ok = FinishIo(pipe, ov, bytes);
        CloseHandle(ov.hEvent);
        return ok && bytes == length;
    }
    void Serve() {
        while (!g_stop.load(std::memory_order_acquire)) {
            HANDLE pipe = CreateNamedPipeW(g_pipeName.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS, 1, 4096, 4096, 1000, nullptr);
            if (pipe == INVALID_HANDLE_VALUE) { Sleep(250); continue; }
            { std::lock_guard pipeLock(g_pipeMutex); g_activePipe = pipe; }
            if (ConnectClient(pipe)) {
                std::string line;
                while (!g_stop.load(std::memory_order_acquire) && ReadLine(pipe, line)) {
                    std::istringstream input(line);
                    std::string command; unsigned int vk = 0, scan = 0, extended = 0;
                    input >> command;
                    if (command == "HELLO") {
                        unsigned int version = 0, pid = 0; input >> version >> pid;
                        if (version == 1 && pid == GetCurrentProcessId()) WriteLine(pipe, "OK 1\n");
                        else WriteLine(pipe, "ERR HANDSHAKE\n");
                    } else if (command == "KD" || command == "KU") {
                        input >> vk >> scan >> extended;
                        if (input.fail() || vk > 255 || scan == 0 || scan > 0x7F || extended > 1) WriteLine(pipe, "ERR KEY\n");
                        else {
                            const bool down = command == "KD";
                            InputOverlay::SetKey(vk, down);
                            InputOverlay::SetScanCode(scan | (extended ? 0x80u : 0u), down);
                            WriteLine(pipe, "OK\n");
                        }
                    } else if (command == "CLEAR") { InputOverlay::ClearObserved(); WriteLine(pipe, "OK\\n"); }
                    else if (command == "STATUS") WriteLine(pipe, InputOverlay::WasObserved() ? "INPUT_SEEN 1\\n" : "INPUT_SEEN 0\\n");
                    } else if (command == "PING") WriteLine(pipe, "PONG\n");
                    else if (command == "STOP") { WriteLine(pipe, "OK\n"); g_stop.store(true, std::memory_order_release); break; }
                    else WriteLine(pipe, "ERR COMMAND\n");
                }
                DisconnectNamedPipe(pipe);
                InputOverlay::ReleaseAll();
            }
            { std::lock_guard pipeLock(g_pipeMutex); g_activePipe = INVALID_HANDLE_VALUE; CloseHandle(pipe); }
        }
        InputOverlay::ReleaseAll();
    }
}
namespace HookPipeServer {
    bool Start(DWORD processId) noexcept {
        if (g_thread.joinable()) {
            if (!g_stop.load(std::memory_order_acquire)) return true;
            g_thread.join();
            g_thread = std::thread{};
        }
        g_stop.store(false, std::memory_order_release);
        if (!g_stopEvent) g_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        else ResetEvent(g_stopEvent);
        if (!g_stopEvent) return false;
        g_pipeName = L"\\\\.\\pipe\\DmoMacroHook.v1." + std::to_wstring(processId);
        try { g_thread = std::thread(Serve); return true; }
        catch (...) { return false; }
    }
    void Stop() noexcept {
        g_stop.store(true, std::memory_order_release);
        if (g_stopEvent) SetEvent(g_stopEvent);
        { std::lock_guard pipeLock(g_pipeMutex); if (g_activePipe != INVALID_HANDLE_VALUE) CancelIoEx(g_activePipe, nullptr); }
        if (g_thread.joinable()) g_thread.join();
        g_thread = std::thread{};
        if (g_stopEvent) { CloseHandle(g_stopEvent); g_stopEvent = nullptr; }
        InputOverlay::ReleaseAll();
    }
}
