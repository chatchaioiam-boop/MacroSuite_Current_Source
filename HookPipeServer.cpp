#include "pch.h"
#include "HookPipeServer.h"
#include "InputOverlay.h"

static constexpr int kProtocol = 1;
static HANDLE g_stopEvent = nullptr;
static std::thread g_thread;

static std::string ReadLine(HANDLE pipe, bool& ok)
{
    std::string line;
    char c;
    DWORD n = 0;
    ok = true;

    while (true)
    {
        if (!ReadFile(pipe, &c, 1, &n, nullptr) || n == 0) { ok = false; return line; }
        if (c == '\n') break;
        if (c != '\r') line.push_back(c);
        if (line.size() > 512) break;
    }
    return line;
}

static void WriteLine(HANDLE pipe, const std::string& s)
{
    std::string out = s + "\n";
    DWORD n = 0;
    WriteFile(pipe, out.data(), static_cast<DWORD>(out.size()), &n, nullptr);
}

static void HandleCommand(HANDLE pipe, const std::string& cmd)
{
    std::istringstream is(cmd);
    std::string op;
    is >> op;

    if (op == "KD" || op == "KU")
    {
        unsigned vk = 0;
        is >> vk;
        InputOverlay::SetKey(vk, op == "KD");
        WriteLine(pipe, "OK");
    }
    else if (op == "PING" || op == "NUDGE")
    {
        WriteLine(pipe, "OK");
    }
    else if (op == "RELEASE")
    {
        InputOverlay::ReleaseAll();
        WriteLine(pipe, "OK");
    }
    else if (op == "BYE")
    {
        WriteLine(pipe, "OK");
    }
    else
    {
        WriteLine(pipe, "ERR unknown");
    }
}

static void ServePipe(HANDLE pipe)
{
    bool ok = true;
    auto hello = ReadLine(pipe, ok);
    if (!ok) return;

    std::istringstream is(hello);
    std::string tag;
    int ver = 0;
    is >> tag >> ver;

    if (tag != "HELLO" || ver != kProtocol)
    {
        WriteLine(pipe, "ERR version");
        return;
    }

    WriteLine(pipe, "OK 1");

    while (ok)
    {
        auto line = ReadLine(pipe, ok);
        if (!ok) break;
        if (line.empty()) continue;
        HandleCommand(pipe, line);
    }

    InputOverlay::ReleaseAll();
}

static void ServerLoop()
{
    std::wstring name = L"\\DmoMacroHook.v1." + std::to_wstring(GetCurrentProcessId());

    PSECURITY_DESCRIPTOR sd = nullptr;
    ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:(A;;GA;;;WD)", SDDL_REVISION_1, &sd, nullptr);
    SECURITY_ATTRIBUTES sa{ sizeof(sa), sd, FALSE };

    while (WaitForSingleObject(g_stopEvent, 0) == WAIT_TIMEOUT)
    {
        HANDLE pipe = CreateNamedPipeW(name.c_str(), PIPE_ACCESS_DUPLEX,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
            1, 4096, 4096, 0, &sa);

        if (pipe == INVALID_HANDLE_VALUE) { Sleep(500); continue; }

        BOOL connected = ConnectNamedPipe(pipe, nullptr)
            || GetLastError() == ERROR_PIPE_CONNECTED;

        if (connected) ServePipe(pipe);

        FlushFileBuffers(pipe);
        DisconnectNamedPipe(pipe);
        CloseHandle(pipe);
    }

    if (sd != nullptr) LocalFree(sd);
}

void HookPipeServer::Start(HMODULE)
{
    g_stopEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    g_thread = std::thread(ServerLoop);
}

void HookPipeServer::Stop()
{
    if (g_stopEvent != nullptr) SetEvent(g_stopEvent);
    if (g_thread.joinable()) g_thread.join();
    if (g_stopEvent != nullptr) { CloseHandle(g_stopEvent); g_stopEvent = nullptr; }
}