// A program with a window and nothing of NSIS, for issue #408. build.ps1 makes it for 32 and 64 bits. With a word it does something else:
//   exit      ends with 7
//   nx        calls memory that must not run, at 0x0f80 of an allocation. For the check of Start-probe.exe itself
//   unloaded  calls a DLL that was unloaded. The same
#include <windows.h>
#include <string.h>

typedef DWORD(WINAPI *Call)(void);

static int Try(Call call) {
    // Kept, or the compiler makes a jump of the call.
    volatile DWORD result = call();
    return (int)result;
}

static LRESULT CALLBACK Procedure(HWND window, UINT message, WPARAM a, LPARAM b) {
    if (message == WM_DESTROY) PostQuitMessage(0);
    return DefWindowProcW(window, message, a, b);
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE before, PWSTR words, int show) {
    WNDCLASSW type = {0};
    MSG message;
    (void)before;
    if (!wcscmp(words, L"exit")) return 7;
    if (!wcscmp(words, L"nx")) {
        char *memory = VirtualAlloc(NULL, 0x10000, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        return memory ? Try((Call)(memory + 0x0f80)) : 1;
    }
    if (!wcscmp(words, L"unloaded")) {
        HMODULE library = LoadLibraryW(L"cabinet.dll");
        Call call = library ? (Call)GetProcAddress(library, "FCICreate") : NULL;
        if (!call || !FreeLibrary(library)) return 1;
        return Try(call);
    }
    type.lpfnWndProc = Procedure;
    type.hInstance = instance;
    type.lpszClassName = L"PassTunnelProbe";
    type.hbrBackground = (HBRUSH)(COLOR_WINDOW + 1);
    RegisterClassW(&type);
    if (!CreateWindowExW(0, type.lpszClassName, L"PassTunnel start probe", WS_OVERLAPPEDWINDOW | WS_VISIBLE, CW_USEDEFAULT, CW_USEDEFAULT, 400, 200, NULL, NULL, instance, NULL)) return 2;
    (void)show;
    while (GetMessageW(&message, NULL, 0, 0) > 0) {
        TranslateMessage(&message);
        DispatchMessageW(&message);
    }
    return 0;
}
