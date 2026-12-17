/*
 * GameIndex portable launcher.
 *
 * Portable package:   GameIndex.exe   <- this file (a few KB, no dependencies, no window, no console)
 *                     Runtime\        <- the application and all of its dependencies
 *                     Data\           <- everything the user creates
 *
 * It starts Runtime\GameIndex.exe with the same command line and returns immediately. The application itself shows the only window and the only
 * taskbar button, handles single-instance (a second launch hands over to the running one) and finds Data\ next to Runtime\.
 */
#include <windows.h>
#include <strsafe.h>

static const wchar_t *SkipProgramName(const wchar_t *cmd)
{
    if (*cmd == L'"')
    {
        cmd++;
        while (*cmd && *cmd != L'"') cmd++;
        if (*cmd == L'"') cmd++;
    }
    else
    {
        while (*cmd && *cmd != L' ' && *cmd != L'\t') cmd++;
    }
    while (*cmd == L' ' || *cmd == L'\t') cmd++;
    return cmd;
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR commandLine, int show)
{
    wchar_t self[4096];
    wchar_t runtimeDir[4096];
    wchar_t exe[4096];
    DWORD length = GetModuleFileNameW(NULL, self, ARRAYSIZE(self));
    (void)instance; (void)previous; (void)commandLine; (void)show;
    if (length == 0 || length >= ARRAYSIZE(self)) return 2;

    wchar_t *lastSlash = wcsrchr(self, L'\\');
    if (!lastSlash) return 2;
    *lastSlash = L'\0';                                                            /* self = the folder that contains this launcher */

    if (FAILED(StringCchPrintfW(runtimeDir, ARRAYSIZE(runtimeDir), L"%s\\Runtime", self))) return 2;
    if (FAILED(StringCchPrintfW(exe, ARRAYSIZE(exe), L"%s\\GameIndex.exe", runtimeDir))) return 2;

    if (GetFileAttributesW(exe) == INVALID_FILE_ATTRIBUTES)
    {
        wchar_t message[4600];
        StringCchPrintfW(message, ARRAYSIZE(message), L"GameIndex cannot start because its Runtime folder is missing:\n\n%s\n\nKeep GameIndex.exe, Data and Runtime together.", exe);
        MessageBoxW(NULL, message, L"GameIndex", MB_OK | MB_ICONERROR);
        return 3;
    }

    const wchar_t *rest = SkipProgramName(GetCommandLineW());                      /* the arguments the user gave (--minimized, launch:..., ...) */
    size_t commandLength = lstrlenW(exe) + lstrlenW(rest) + 8;
    wchar_t *command = (wchar_t *)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, commandLength * sizeof(wchar_t));
    if (!command) return 2;
    StringCchPrintfW(command, commandLength, L"\"%s\"%s%s", exe, *rest ? L" " : L"", rest);

    STARTUPINFOW startup;
    PROCESS_INFORMATION process;
    ZeroMemory(&startup, sizeof(startup));
    ZeroMemory(&process, sizeof(process));
    startup.cb = sizeof(startup);

    BOOL started = CreateProcessW(exe, command, NULL, NULL, FALSE, 0, NULL, runtimeDir, &startup, &process);
    DWORD error = started ? 0 : GetLastError();
    HeapFree(GetProcessHeap(), 0, command);
    if (!started)
    {
        wchar_t message[4600];
        StringCchPrintfW(message, ARRAYSIZE(message), L"GameIndex could not be started (Windows error %lu):\n\n%s", error, exe);
        MessageBoxW(NULL, message, L"GameIndex", MB_OK | MB_ICONERROR);
        return 4;
    }
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    return 0;
}
