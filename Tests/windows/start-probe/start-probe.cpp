// Start-probe.exe, for issue #408: starts the programs it carries, each without and with a debugger, and writes beside itself how far they got: first
// with the rights of the person, then, after Windows has asked, as administrator, as the installer runs. When a program calls memory that must not
// run, the log says where that is, to which module it belongs or belonged, and what called it.
//
// It installs nothing and deletes its folders. The log has file names, versions, companies and addresses of modules, and no path, user, computer or
// environment. Words from memory are never written, only what they point to.
//
// The part with administrator rights trusts nothing that other programs can change: it takes the programs out of itself, into a folder that only
// administrators can open, loads DLLs from System32 alone, and writes no log file. It sends each line to the first part, which has no such rights.
//
// For tests:
//   Start-probe.exe --as-is             the second part with the rights the first one has, without a question
//   Start-probe.exe --one NAME WORD     only this program, with this word
#include <windows.h>
#include <sddl.h>
#include <shellapi.h>
#include <shlobj.h>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cwctype>
#include <filesystem>
#include <map>
#include <string>
#include <vector>

using std::wstring;
namespace fs = std::filesystem;

static const struct { int resource; const wchar_t *name; } programs[] = {{101, L"control-64.exe"}, {102, L"shell-64.exe"}, {103, L"control-32.exe"},
    {104, L"bare-32.exe"}, {105, L"shell-32.exe"}, {106, L"shell-32-no-nx.exe"}};

static HANDLE logTo = INVALID_HANDLE_VALUE;

static void Log(const wchar_t *format, ...) {
    va_list words;
    va_start(words, format);
    wchar_t line[2048];
    _vsnwprintf_s(line, _TRUNCATE, format, words);
    va_end(words);
    char bytes[8192];
    int length = WideCharToMultiByte(CP_UTF8, 0, line, -1, bytes, sizeof bytes - 2, nullptr, nullptr);
    if (length < 1) return;
    memcpy(bytes + length - 1, "\r\n", 2);
    DWORD done;
    WriteFile(logTo, bytes, length + 1, &done, nullptr);
}

// The log and the person
static void Say(const wstring &line) {
    Log(L"%ls", line.c_str());
    wprintf(L"%ls\n", line.c_str());
}

// Is this program, or the one with this handle, an administrator now?
static bool IsAdministrator(HANDLE process) {
    HANDLE token = nullptr, copy = nullptr;
    BOOL member = FALSE;
    BYTE sid[SECURITY_MAX_SID_SIZE];
    DWORD size = sizeof sid;
    if (OpenProcessToken(process, TOKEN_QUERY | TOKEN_DUPLICATE, &token) && DuplicateToken(token, SecurityIdentification, &copy) &&
        CreateWellKnownSid(WinBuiltinAdministratorsSid, nullptr, sid, &size)) CheckTokenMembership(copy, sid, &member);
    if (copy) CloseHandle(copy);
    if (token) CloseHandle(token);
    return member != FALSE;
}

// ---------------------------------------------------------------- what is in the other program

struct Module {
    uint64_t base = 0, size = 0;
    wstring name, about;
    bool loaded = true;
};

struct Region {
    uint64_t base, size, allocation;
    DWORD protect, type;
};

struct Program {
    HANDLE process = nullptr;
    bool is32 = false;
    std::vector<Module> modules;
    std::map<uint64_t, Region> code;  // memory that may run and belongs to no file, also what is gone by now
    std::map<DWORD, HANDLE> threads;
};

static bool Runs(DWORD protect) { return (protect & (PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY)) != 0; }

template <class T> static bool Read(Program &p, uint64_t address, T *to, size_t count = 1) {
    SIZE_T done = 0;
    return ReadProcessMemory(p.process, reinterpret_cast<void *>(address), to, sizeof(T) * count, &done) && done == sizeof(T) * count;
}

static wstring Clean(const wstring &text) {
    wstring result;
    for (wchar_t c : text) result += c < 32 ? L' ' : c;
    return result.substr(0, 80);
}

static Module Describe(Program &p, uint64_t base, HANDLE file) {
    Module m;
    m.base = base;
    WORD machine = 0;
    IMAGE_DOS_HEADER dos;
    if (Read(p, base, &dos) && dos.e_magic == IMAGE_DOS_SIGNATURE) {
        IMAGE_NT_HEADERS32 nt;  // the fields used here are at the same place for 64 bits
        if (Read(p, base + dos.e_lfanew, &nt)) { m.size = nt.OptionalHeader.SizeOfImage; machine = nt.FileHeader.Machine; }
    }
    wchar_t path[2048] = L"";
    if (!file || !GetFinalPathNameByHandleW(file, path, 2048, 0)) { m.name = L"(no file)"; return m; }
    m.name = Clean(fs::path(path).filename().wstring());
    wstring about = machine == IMAGE_FILE_MACHINE_I386 ? L"32-bit" : machine == IMAGE_FILE_MACHINE_AMD64 ? L"64-bit" : L"other";
    DWORD unused, size = GetFileVersionInfoSizeW(path, &unused);
    std::vector<BYTE> data(size);
    if (size && GetFileVersionInfoW(path, 0, size, data.data())) {
        VS_FIXEDFILEINFO *fixed;
        UINT length;
        if (VerQueryValueW(data.data(), L"\\", reinterpret_cast<void **>(&fixed), &length) && length) {
            wchar_t version[64];
            swprintf_s(version, L", %u.%u.%u.%u", HIWORD(fixed->dwFileVersionMS), LOWORD(fixed->dwFileVersionMS), HIWORD(fixed->dwFileVersionLS), LOWORD(fixed->dwFileVersionLS));
            about += version;
        }
        struct { WORD language, page; } *translation;
        if (VerQueryValueW(data.data(), L"\\VarFileInfo\\Translation", reinterpret_cast<void **>(&translation), &length) && length >= 4) {
            wchar_t key[64], *company;
            swprintf_s(key, L"\\StringFileInfo\\%04x%04x\\CompanyName", translation->language, translation->page);
            if (VerQueryValueW(data.data(), key, reinterpret_cast<void **>(&company), &length) && length) about += L", " + Clean(company);
        }
    }
    m.about = about;
    return m;
}

static const Module *Find(const Program &p, uint64_t address, bool loaded) {
    for (auto m = p.modules.rbegin(); m != p.modules.rend(); ++m)
        if (m->loaded == loaded && address >= m->base && address < m->base + m->size) return &*m;
    return nullptr;
}

static const wchar_t *TypeName(DWORD type) { return type == MEM_IMAGE ? L"program file" : type == MEM_MAPPED ? L"mapped" : L"private"; }

// What an address belongs to
static wstring Where(Program &p, uint64_t address) {
    wchar_t text[512];
    if (auto m = Find(p, address, true)) { swprintf_s(text, L"%ls+0x%llx", m->name.c_str(), address - m->base); return text; }
    wstring result;
    MEMORY_BASIC_INFORMATION info = {};
    if (!VirtualQueryEx(p.process, reinterpret_cast<void *>(address), &info, sizeof info)) result = L"no address of this program";
    else if (info.State == MEM_FREE) result = L"free memory";
    else {
        auto base = reinterpret_cast<uint64_t>(info.AllocationBase);
        swprintf_s(text, L"%ls memory of no known module, allocation 0x%llx+0x%llx, protection 0x%lx (first 0x%lx), %ls", TypeName(info.Type), base, address - base, info.Protect,
            info.AllocationProtect, info.State == MEM_COMMIT ? L"in use" : L"only reserved");
        result = text;
    }
    if (auto m = Find(p, address, false)) { swprintf_s(text, L"; UNLOADED %ls+0x%llx was here", m->name.c_str(), address - m->base); result += text; }
    for (auto &[base, region] : p.code)
        if (address >= base && address < base + region.size) {
            swprintf_s(text, L"; memory that may run was seen here, allocation 0x%llx, protection 0x%lx", region.allocation, region.protect);
            result += text;
        }
    return result;
}

// Memory that may run and belongs to no file. Hooks of other software use such memory.
static void LookForCode(Program &p) {
    MEMORY_BASIC_INFORMATION info;
    for (uint64_t address = 0; VirtualQueryEx(p.process, reinterpret_cast<void *>(address), &info, sizeof info); address = reinterpret_cast<uint64_t>(info.BaseAddress) + info.RegionSize) {
        if (info.State != MEM_COMMIT || info.Type == MEM_IMAGE || !Runs(info.Protect)) continue;
        Region region = {reinterpret_cast<uint64_t>(info.BaseAddress), info.RegionSize, reinterpret_cast<uint64_t>(info.AllocationBase), info.Protect, info.Type};
        auto [old, added] = p.code.emplace(region.base, region);
        if (!added && old->second.size == region.size && old->second.protect == region.protect) continue;
        old->second = region;
        Log(L"    memory that may run, of no file: 0x%llx, size 0x%llx, allocation 0x%llx, %ls, protection 0x%lx", region.base, region.size, region.allocation, TypeName(region.type), region.protect);
    }
}

// Functions of Windows that start with a jump out of their DLL
static void LookForHooks(Program &p) {
    for (auto &m : p.modules) {
        wstring name = m.name;
        for (auto &c : name) c = static_cast<wchar_t>(towlower(c));
        if (!m.loaded || (name != L"ntdll.dll" && name != L"kernel32.dll" && name != L"kernelbase.dll" && name != L"user32.dll")) continue;
        std::vector<BYTE> image(static_cast<size_t>(m.size));
        for (uint64_t at = 0; at + 0x1000 <= m.size; at += 0x1000) Read(p, m.base + at, &image[at], 0x1000);
        auto dos = reinterpret_cast<IMAGE_DOS_HEADER *>(image.data());
        if (image.size() < 0x1000 || dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 0 || dos->e_lfanew > 0xc00) continue;
        auto nt = reinterpret_cast<IMAGE_NT_HEADERS32 *>(&image[dos->e_lfanew]);
        bool is64 = nt->OptionalHeader.Magic == IMAGE_NT_OPTIONAL_HDR64_MAGIC;
        auto entry = is64 ? reinterpret_cast<IMAGE_NT_HEADERS64 *>(nt)->OptionalHeader.DataDirectory[0] : nt->OptionalHeader.DataDirectory[0];
        auto inside = [&](uint64_t rva, uint64_t size) { return rva && rva + size <= image.size(); };
        if (!inside(entry.VirtualAddress, sizeof(IMAGE_EXPORT_DIRECTORY))) continue;
        auto exports = reinterpret_cast<IMAGE_EXPORT_DIRECTORY *>(&image[entry.VirtualAddress]);
        if (!inside(exports->AddressOfNames, exports->NumberOfNames * 4ull) || !inside(exports->AddressOfNameOrdinals, exports->NumberOfNames * 2ull) ||
            !inside(exports->AddressOfFunctions, exports->NumberOfFunctions * 4ull)) continue;
        int count = 0;
        for (DWORD i = 0; i < exports->NumberOfNames; i++) {
            WORD ordinal = reinterpret_cast<WORD *>(&image[exports->AddressOfNameOrdinals])[i];
            DWORD label = reinterpret_cast<DWORD *>(&image[exports->AddressOfNames])[i];
            if (ordinal >= exports->NumberOfFunctions || !inside(label, 64)) continue;
            DWORD rva = reinterpret_cast<DWORD *>(&image[exports->AddressOfFunctions])[ordinal];
            if (!inside(rva, 16) || (rva >= entry.VirtualAddress && rva < entry.VirtualAddress + entry.Size)) continue;
            BYTE *code = &image[rva];
            uint64_t target = 0;
            if (code[0] == 0xe9) target = m.base + rva + 5 + *reinterpret_cast<int32_t *>(code + 1);
            else if (code[0] == 0x68 && code[5] == 0xc3) target = *reinterpret_cast<uint32_t *>(code + 1);
            else if (code[0] == 0xff && code[1] == 0x25) {
                uint64_t slot = is64 ? m.base + rva + 6 + *reinterpret_cast<int32_t *>(code + 2) : *reinterpret_cast<uint32_t *>(code + 2);
                if (is64) Read(p, slot, &target);
                else { uint32_t small32 = 0; Read(p, slot, &small32); target = small32; }
                if (Find(p, target, true)) continue;  // Windows has such jumps itself, between its DLLs
            } else continue;
            if (!is64) target &= 0xffffffff;
            if (target >= m.base && target < m.base + m.size) continue;
            if (++count <= 12) Log(L"    changed: %ls!%.60hs jumps to 0x%llx, %ls", m.name.c_str(), reinterpret_cast<char *>(&image[label]), target, Where(p, target).c_str());
        }
        if (count) Log(L"    changed functions in %ls (%ls): %d", m.name.c_str(), is64 ? L"64-bit" : L"32-bit", count);
    }
}

static void LogException(Program &p, DWORD thread, const EXCEPTION_RECORD &e) {
    auto address = reinterpret_cast<uint64_t>(e.ExceptionAddress);
    if (p.is32) address &= 0xffffffff;
    Log(L"    EXCEPTION 0x%08lx at 0x%llx", e.ExceptionCode, address);
    if (e.ExceptionCode == EXCEPTION_ACCESS_VIOLATION && e.NumberParameters >= 2)
        Log(L"      %ls 0x%llx", e.ExceptionInformation[0] == 8 ? L"ran memory that must not run, or is not there:" : e.ExceptionInformation[0] ? L"wrote to" : L"read from", static_cast<uint64_t>(e.ExceptionInformation[1]));
    Log(L"      that is %ls", Where(p, address).c_str());
    BYTE bytes[16];
    // Only from memory that may run or ran: what is anywhere else could be a text.
    MEMORY_BASIC_INFORMATION there = {};
    VirtualQueryEx(p.process, reinterpret_cast<void *>(address), &there, sizeof there);
    if ((Runs(there.Protect) || Runs(there.AllocationProtect)) && Read(p, address, bytes, 16)) {
        wstring text;
        for (BYTE b : bytes) { wchar_t two[8]; swprintf_s(two, L"%02x ", b); text += two; }
        Log(L"      bytes there: %ls", text.c_str());
    }
    uint64_t stack = 0;
    std::vector<std::pair<const wchar_t *, uint64_t>> registers;
    HANDLE handle = p.threads[thread];
    if (p.is32) {
        WOW64_CONTEXT c = {};
        c.ContextFlags = WOW64_CONTEXT_FULL;
        if (Wow64GetThreadContext(handle, &c)) {
            stack = c.Esp;
            registers = {{L"eax", c.Eax}, {L"ebx", c.Ebx}, {L"ecx", c.Ecx}, {L"edx", c.Edx}, {L"esi", c.Esi}, {L"edi", c.Edi}};
        }
    } else {
        CONTEXT c = {};
        c.ContextFlags = CONTEXT_FULL;
        if (GetThreadContext(handle, &c)) {
            stack = c.Rsp;
            registers = {{L"rax", c.Rax}, {L"rbx", c.Rbx}, {L"rcx", c.Rcx}, {L"rdx", c.Rdx}, {L"rsi", c.Rsi}, {L"rdi", c.Rdi}, {L"r10", c.R10}, {L"r11", c.R11}};
        }
    }
    for (auto &[name, value] : registers)
        if (value == address || Find(p, value, true) || Find(p, value, false)) Log(L"      %ls = 0x%llx, %ls", name, value, Where(p, value).c_str());
    // Every word on the stack that points to code. "called" means that a call instruction is right before it.
    int shown = 0;
    for (int i = 0; i < 2048 && shown < 40; i++) {
        uint64_t value = 0;
        if (!Read(p, stack + i * (p.is32 ? 4ull : 8ull), reinterpret_cast<BYTE *>(&value), p.is32 ? 4 : 8)) break;
        MEMORY_BASIC_INFORMATION info;
        if (value < 0x10000 || !VirtualQueryEx(p.process, reinterpret_cast<void *>(value), &info, sizeof info)) continue;
        bool runs = info.State == MEM_COMMIT && Runs(info.Protect);
        if (!runs && !Find(p, value, false)) continue;
        BYTE before[7] = {};
        bool called = Read(p, value - 7, before, 7) && (before[2] == 0xe8 || (before[5] == 0xff && (before[6] & 0x38) == 0x10) || (before[4] == 0xff && (before[5] & 0x38) == 0x10) ||
            (before[1] == 0xff && (before[2] & 0x38) == 0x10) || (before[0] == 0xff && (before[1] & 0x38) == 0x10));
        if (!called && i && runs) continue;
        Log(L"      stack %3d: 0x%llx, %ls%ls", i, value, Where(p, value).c_str(), called ? L", called" : L"");
        shown++;
    }
}

// ---------------------------------------------------------------- one start

struct Result {
    bool started = false, administrator = false, window = false, crashed = false, hung = false;
    DWORD code = 0;
    wstring step = L"-";
    // A box with an error is a window, too.
    bool Good(const wstring &name) const { return window && !crashed && (name.find(L"shell") != 0 || step == L"page") && (name.find(L"bare") != 0 || step == L"gui-init"); }
};

static bool HasWindow(DWORD process) {
    struct Search { DWORD process; bool found; } search = {process, false};
    EnumWindows([](HWND window, LPARAM data) -> BOOL {
        auto s = reinterpret_cast<Search *>(data);
        DWORD owner = 0;
        GetWindowThreadProcessId(window, &owner);
        RECT area;
        if (owner == s->process && IsWindowVisible(window) && GetWindowRect(window, &area) && area.right - area.left > 100) s->found = true;
        return !s->found;
    }, reinterpret_cast<LPARAM>(&search));
    return search.found;
}

static wstring LastStep(const fs::path &temporary) {
    wstring last = L"-";
    FILE *file = _wfsopen((temporary / L"steps.txt").c_str(), L"rb", _SH_DENYNO);
    if (!file) return last;
    char line[256];
    while (fgets(line, sizeof line, file)) {
        wstring text;
        for (char *c = line; *c && *c != '\r' && *c != '\n'; c++) text += isalnum(static_cast<unsigned char>(*c)) || *c == '-' ? static_cast<wchar_t>(*c) : L' ';
        if (!text.empty()) last = text;
    }
    fclose(file);
    return last;
}

static void LogPolicies(HANDLE process) {
    static const struct { PROCESS_MITIGATION_POLICY policy; const wchar_t *name; } list[] = {{ProcessASLRPolicy, L"ASLR"}, {ProcessDynamicCodePolicy, L"dynamic code"},
        {ProcessExtensionPointDisablePolicy, L"extension points"}, {ProcessControlFlowGuardPolicy, L"CFG"}, {ProcessSignaturePolicy, L"signatures"},
        {ProcessImageLoadPolicy, L"image load"}, {ProcessUserShadowStackPolicy, L"shadow stack"}};
    wstring text = L"DEP ?";
    PROCESS_MITIGATION_DEP_POLICY dep = {};
    if (GetProcessMitigationPolicy(process, ProcessDEPPolicy, &dep, sizeof dep)) text = L"DEP " + std::to_wstring(dep.Flags) + (dep.Permanent ? L" permanent" : L"");
    for (auto &item : list) {
        DWORD flags = 0;
        if (GetProcessMitigationPolicy(process, item.policy, &flags, sizeof flags)) text += wstring(L", ") + item.name + L" " + std::to_wstring(flags);
    }
    Log(L"    protections: %ls", text.c_str());
}

static Result Start(const fs::path &file, const wstring &word, const fs::path &temporary, bool debug) {
    Result result;
    std::error_code ignored;
    for (auto &entry : fs::directory_iterator(temporary, ignored)) fs::remove_all(entry.path(), ignored);
    // Ends the program without a report of Windows when it crashes, and with this one.
    HANDLE job = CreateJobObjectW(nullptr, nullptr);
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = {};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION | JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof limits);
    STARTUPINFOW start = {sizeof start};
    PROCESS_INFORMATION made = {};
    wstring command = L"\"" + file.wstring() + L"\"" + (word.empty() ? L"" : L" " + word);
    if (!CreateProcessW(file.c_str(), command.data(), nullptr, nullptr, FALSE, CREATE_SUSPENDED | (debug ? DEBUG_ONLY_THIS_PROCESS : 0), nullptr, file.parent_path().c_str(), &start, &made)) {
        result.code = GetLastError();
        CloseHandle(job);
        return result;
    }
    result.started = true;
    result.administrator = IsAdministrator(made.hProcess);
    AssignProcessToJobObject(job, made.hProcess);
    Program p;
    p.process = made.hProcess;
    USHORT machine = 0, native = 0;
    if (IsWow64Process2(made.hProcess, &machine, &native)) p.is32 = machine == IMAGE_FILE_MACHINE_I386;
    if (debug) LogPolicies(made.hProcess);
    ResumeThread(made.hThread);
    ULONGLONG begin = GetTickCount64(), shown = 0;
    int exceptions = 0;
    for (bool ended = false; !ended;) {
        DEBUG_EVENT event;
        if (debug && WaitForDebugEvent(&event, 50)) {
            DWORD answer = DBG_CONTINUE;
            switch (event.dwDebugEventCode) {
            case CREATE_PROCESS_DEBUG_EVENT:
            case LOAD_DLL_DEBUG_EVENT: {
                bool first = event.dwDebugEventCode == CREATE_PROCESS_DEBUG_EVENT;
                HANDLE opened = first ? event.u.CreateProcessInfo.hFile : event.u.LoadDll.hFile;
                if (first) p.threads[event.dwThreadId] = event.u.CreateProcessInfo.hThread;
                Module m = Describe(p, reinterpret_cast<uint64_t>(first ? event.u.CreateProcessInfo.lpBaseOfImage : event.u.LoadDll.lpBaseOfDll), opened);
                Log(L"    + 0x%llx size 0x%llx %ls (%ls)", m.base, m.size, m.name.c_str(), m.about.c_str());
                p.modules.push_back(m);
                if (opened) CloseHandle(opened);
                LookForCode(p);
                break;
            }
            case UNLOAD_DLL_DEBUG_EVENT:
                for (auto &m : p.modules)
                    if (m.loaded && m.base == reinterpret_cast<uint64_t>(event.u.UnloadDll.lpBaseOfDll)) {
                        m.loaded = false;
                        Log(L"    - 0x%llx %ls, after the step \"%ls\"", m.base, m.name.c_str(), LastStep(temporary).c_str());
                    }
                LookForCode(p);
                break;
            case CREATE_THREAD_DEBUG_EVENT: p.threads[event.dwThreadId] = event.u.CreateThread.hThread; break;
            case EXIT_THREAD_DEBUG_EVENT: p.threads.erase(event.dwThreadId); break;
            case EXIT_PROCESS_DEBUG_EVENT:
                if (!result.crashed) result.code = event.u.ExitProcess.dwExitCode;
                ended = true;
                break;
            case EXCEPTION_DEBUG_EVENT: {
                auto &e = event.u.Exception;
                DWORD code = e.ExceptionRecord.ExceptionCode;
                if (code == EXCEPTION_BREAKPOINT || code == 0x4000001f) break;  // Windows tells the debugger that the program is ready.
                answer = DBG_EXCEPTION_NOT_HANDLED;
                // Below 0xc0000000 are messages, not faults.
                if (e.dwFirstChance && code >= 0xc0000000 && code != 0xe06d7363 && exceptions++ < 5) { LookForCode(p); LogException(p, event.dwThreadId, e.ExceptionRecord); }
                if (!e.dwFirstChance && !result.crashed) {
                    result.crashed = true;
                    result.code = code;
                    LookForHooks(p);
                    TerminateProcess(made.hProcess, code);
                }
                break;
            }
            }
            ContinueDebugEvent(event.dwProcessId, event.dwThreadId, answer);
            if (GetTickCount64() - begin < 30000) continue;
        } else if (!debug && WaitForSingleObject(made.hProcess, 50) == WAIT_OBJECT_0) {
            GetExitCodeProcess(made.hProcess, &result.code);
            result.crashed = result.code >= 0xc0000000;
            break;
        }
        ULONGLONG now = GetTickCount64();
        if (ended || result.crashed) continue;
        if (!shown && HasWindow(made.dwProcessId)) {
            shown = now;
            result.window = true;
        }
        // The window stays a moment, because what breaks it can come later.
        if (shown ? now - shown <= 2000 : now - begin <= 30000) continue;
        result.hung = !shown;
        if (debug) LookForHooks(p);
        TerminateProcess(made.hProcess, 0);
        while (debug && WaitForDebugEvent(&event, 5000)) {
            ContinueDebugEvent(event.dwProcessId, event.dwThreadId, DBG_EXCEPTION_NOT_HANDLED);
            if (event.dwDebugEventCode == EXIT_PROCESS_DEBUG_EVENT) break;
        }
        break;
    }
    WaitForSingleObject(made.hProcess, 5000);
    result.step = LastStep(temporary);
    CloseHandle(made.hThread);
    CloseHandle(made.hProcess);
    CloseHandle(job);  // ends what it has started
    return result;
}

static wstring Tell(const Result &r) {
    if (!r.started) return L"NOT STARTED, error " + std::to_wstring(r.code);
    wchar_t code[32];
    swprintf_s(code, L"0x%08lx", r.code);
    wstring end = (r.step == L"-" ? L"" : L", last step: " + r.step) + (r.administrator ? L" [administrator]" : L" [no administrator]");
    if (r.crashed) return wstring(L"CRASHED ") + code + (r.window ? L" after its window" : L" before its window") + end;
    if (r.window) return L"window shown" + end;
    if (r.hung) return L"NO WINDOW in 30 seconds" + end;
    return wstring(L"ended with ") + code + L" without a window" + end;
}

// ---------------------------------------------------------------- one part

static void LogComputer() {
    OSVERSIONINFOW version = {sizeof version};
    auto ntdll = GetModuleHandleW(L"ntdll.dll");
    reinterpret_cast<LONG(WINAPI *)(OSVERSIONINFOW *)>(GetProcAddress(ntdll, "RtlGetVersion"))(&version);
    DWORD revision = 0, size = sizeof revision;
    const wchar_t *key = L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion";
    RegGetValueW(HKEY_LOCAL_MACHINE, key, L"UBR", RRF_RT_REG_DWORD, nullptr, &revision, &size);
    wchar_t kind[32] = L"";
    size = sizeof kind;
    RegGetValueW(HKEY_LOCAL_MACHINE, key, L"InstallationType", RRF_RT_REG_SZ, nullptr, kind, &size);
    USHORT machine = 0, native = 0;
    IsWow64Process2(GetCurrentProcess(), &machine, &native);
    struct { ULONG length, options; } integrity = {sizeof integrity, 0};
    reinterpret_cast<LONG(WINAPI *)(ULONG, void *, ULONG, ULONG *)>(GetProcAddress(ntdll, "NtQuerySystemInformation"))(103, &integrity, sizeof integrity, nullptr);
    Log(L"Windows %lu.%lu.%lu.%lu %ls, processor type 0x%x, DEP policy %d, code integrity 0x%lx (HVCI %ls)", version.dwMajorVersion, version.dwMinorVersion, version.dwBuildNumber,
        revision, kind, native, static_cast<int>(GetSystemDEPPolicy()), integrity.options, integrity.options & 0x400 ? L"on" : L"off");
}

// Makes the folder and fails if it is there. For the administrator it is one below "Program Files", where only administrators can make or rename
// anything, and only they can open it.
static fs::path MakeFolder(bool administrator) {
    fs::path folder;
    wstring name = std::to_wstring(GetCurrentProcessId());
    if (!administrator) {
        wchar_t temp[MAX_PATH + 1];
        GetTempPathW(MAX_PATH + 1, temp);
        folder = fs::path(temp) / (L"passtunnel-probe-" + name);
        return CreateDirectoryW(folder.c_str(), nullptr) ? folder : fs::path();
    }
    PWSTR path = nullptr;
    if (SHGetKnownFolderPath(FOLDERID_ProgramFiles, 0, nullptr, &path) != S_OK) return {};
    folder = fs::path(path) / (L"PassTunnel.probe-" + name);
    CoTaskMemFree(path);
    SECURITY_ATTRIBUTES security = {sizeof security};
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(L"O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", SDDL_REVISION_1, &security.lpSecurityDescriptor, nullptr)) return {};
    bool made = CreateDirectoryW(folder.c_str(), &security) != FALSE;
    LocalFree(security.lpSecurityDescriptor);
    return made ? folder : fs::path();
}

static bool Unpack(const fs::path &folder) {
    for (auto &program : programs) {
        HRSRC found = FindResourceW(nullptr, MAKEINTRESOURCEW(program.resource), RT_RCDATA);
        DWORD size = found ? SizeofResource(nullptr, found) : 0, done = 0;
        if (!size) return false;
        HANDLE file = CreateFileW((folder / program.name).c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, 0, nullptr);
        if (file == INVALID_HANDLE_VALUE) return false;
        bool good = WriteFile(file, LockResource(LoadResource(nullptr, found)), size, &done, nullptr) && done == size;
        CloseHandle(file);
        if (!good) return false;
    }
    return true;
}

static void RunPrograms(const wstring &only, const wstring &word) {
    fs::path folder = MakeFolder(IsAdministrator(GetCurrentProcess()));
    if (folder.empty()) { Say(L"PROBLEM: the folder for the programs cannot be made, error " + std::to_wstring(GetLastError())); return; }
    fs::path temporary = folder / L"temporary";
    std::error_code error;
    if (!fs::create_directory(temporary, error) || !Unpack(folder)) Say(L"PROBLEM: the programs cannot be unpacked, error " + std::to_wstring(GetLastError()));
    else {
        SetEnvironmentVariableW(L"TEMP", temporary.c_str());
        SetEnvironmentVariableW(L"TMP", temporary.c_str());
        // The memory of a program that is debugged is otherwise laid out in another way.
        SetEnvironmentVariableW(L"_NO_DEBUG_HEAP", L"1");
        std::map<wstring, Result> plain;
        std::vector<wstring> summary;
        for (auto &program : programs) for (bool debug : {false, true}) {
            wstring name = program.name;
            if (!only.empty() && name != only) continue;
            Log(L"\r\n== %ls%ls", name.c_str(), debug ? L", with a debugger" : L"");
            Result r = Start(folder / name, word, temporary, debug);
            if (!debug) plain[name] = r;
            summary.push_back(name + (debug ? L", with a debugger: " : L": ") + Tell(r));
            Say(summary.back());
        }
        Log(L"\r\nSummary");
        for (auto &line : summary) Log(L"%ls", line.c_str());
        if (only.empty()) {
            // Without the debugger, which can change things itself.
            const Result &r64 = plain[L"shell-64.exe"], &r32 = plain[L"shell-32.exe"];
            wstring rights = r64.administrator ? L"as administrator" : L"without administrator rights";
            Say(!r64.Good(L"shell-64.exe") ? L"RESULT: the 64-bit window does NOT open " + rights + L"."
                : r32.Good(L"shell-32.exe") ? L"RESULT: both windows open " + rights + L". The crash did not happen here, so this proves nothing about it."
                : L"RESULT: the 64-bit window opens " + rights + L", and the 32-bit one does not.");
        }
    }
    for (int i = 0; i < 40; i++) {
        fs::remove_all(folder, error);
        if (!fs::exists(folder, error)) break;
        Sleep(250);
    }
    Say(fs::exists(folder, error) ? L"PROBLEM: the folder for the programs could not be deleted." : L"The folder for the programs is deleted.");
}

// The part with administrator rights. The word is only a number for the name of a pipe, and a program that reads there cannot act in our name.
static int SecondPart(const wstring &number) {
    if (number.empty() || number.size() > 40 || number.find_first_not_of(L"0123456789-") != wstring::npos) return 3;
    logTo = CreateFileW((L"\\\\.\\pipe\\passtunnel-probe-" + number).c_str(), GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
    if (logTo == INVALID_HANDLE_VALUE) return 4;
    wprintf(L"The same as administrator. This takes about a minute, and this window closes by itself.\n\n");
    if (!IsAdministrator(GetCurrentProcess())) Say(L"PROBLEM: this part did not get administrator rights.");
    else RunPrograms(L"", L"");
    CloseHandle(logTo);
    return 0;
}

// Starts the second part and writes what it sends into the log.
static void StartSecondPart(const wchar_t *own, bool ask) {
    LARGE_INTEGER time;
    QueryPerformanceCounter(&time);
    wstring number = std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(time.QuadPart);
    HANDLE pipe = CreateNamedPipeW((L"\\\\.\\pipe\\passtunnel-probe-" + number).c_str(), PIPE_ACCESS_INBOUND | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_BYTE | PIPE_REJECT_REMOTE_CLIENTS, 1, 0, 65536, 0, nullptr);
    if (pipe == INVALID_HANDLE_VALUE) { Say(L"PROBLEM: no pipe, error " + std::to_wstring(GetLastError())); return; }
    OVERLAPPED waiting = {};
    waiting.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    ConnectNamedPipe(pipe, &waiting);
    // Nobody can put another program in the place of this one while Windows asks.
    HANDLE held = CreateFileW(own, GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
    wstring words = L"--second " + number;
    SHELLEXECUTEINFOW start = {sizeof start};
    start.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC;
    start.lpVerb = ask ? L"runas" : L"open";
    start.lpFile = own;
    start.lpParameters = words.c_str();
    start.nShow = SW_SHOWNORMAL;
    if (held == INVALID_HANDLE_VALUE) Say(L"PROBLEM: this program cannot be held, error " + std::to_wstring(GetLastError()));
    else if (!ShellExecuteExW(&start)) {
        DWORD error = GetLastError();
        Say(error == ERROR_CANCELLED ? wstring(L"NOT DONE: administrator rights were declined. That is fine, but the log then says nothing about the installer's case.")
                                     : L"NOT DONE: the part with administrator rights did not start, error " + std::to_wstring(error));
    } else {
        HANDLE either[] = {waiting.hEvent, start.hProcess};
        DWORD client = 0;
        if (WaitForMultipleObjects(2, either, FALSE, INFINITE) != WAIT_OBJECT_0) Say(L"PROBLEM: the part with administrator rights ended before it said anything.");
        else if (!GetNamedPipeClientProcessId(pipe, &client) || client != GetProcessId(start.hProcess)) Say(L"PROBLEM: another program answered.");
        else {
            char bytes[4096];
            for (;;) {
                DWORD count = 0, done;
                ResetEvent(waiting.hEvent);
                if (!ReadFile(pipe, bytes, sizeof bytes, nullptr, &waiting) && GetLastError() != ERROR_IO_PENDING) break;
                if (!GetOverlappedResult(pipe, &waiting, &count, TRUE)) break;
                WriteFile(logTo, bytes, count, &done, nullptr);
            }
            WaitForSingleObject(start.hProcess, INFINITE);
        }
        DWORD code = 0;
        GetExitCodeProcess(start.hProcess, &code);
        Say(L"The part with administrator rights ended with " + std::to_wstring(code) + L".");
        CloseHandle(start.hProcess);
    }
    CancelIo(pipe);
    CloseHandle(pipe);
    if (held != INVALID_HANDLE_VALUE) CloseHandle(held);
}

int wmain(int count, wchar_t **words) {
    // Beside this program can be anything. What it needs at its start is limited by the linker, /DEPENDENTLOADFLAG.
    SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);
    SetDllDirectoryW(L"");
    if (count == 3 && !wcscmp(words[1], L"--second")) return SecondPart(words[2]);
    bool asIs = count == 2 && !wcscmp(words[1], L"--as-is"), one = count == 4 && !wcscmp(words[1], L"--one");
    DWORD others[2];
    bool alone = GetConsoleProcessList(others, 2) == 1;  // started with a double-click
    auto finish = [&](int code) { if (alone) { wprintf(L"\nPress Enter to close this window.\n"); getwchar(); } return code; };
    if (count > 1 && !asIs && !one) { wprintf(L"Start it without any words.\n"); return finish(1); }
    if (count == 1 && IsAdministrator(GetCurrentProcess())) {
        // It would write its log where other programs can put a link to another file.
        wprintf(L"Please start it with a normal double-click, not as administrator. It asks for that itself.\n");
        return finish(1);
    }
    wchar_t own[2048];
    GetModuleFileNameW(nullptr, own, 2048);
    logTo = CreateFileW((fs::path(own).parent_path() / L"Start-probe-log.txt").c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, 0, nullptr);
    if (logTo == INVALID_HANDLE_VALUE) {
        wprintf(L"The log cannot be written beside this program. Unpack the zip file into a folder of your own first.\n");
        return finish(2);
    }
    LogComputer();
    if (one) RunPrograms(words[2], words[3]);
    else {
        wprintf(L"Small windows open and close by themselves for about a minute. Nothing is installed.\n\n");
        Log(L"\r\n======== First part, with the rights of the person");
        RunPrograms(L"", L"");
        wprintf(L"\nNow the same as administrator, as the installer runs. Windows asks for it. \"No\" is fine too.\n\n");
        Log(L"\r\n======== Second part, as administrator");
        StartSecondPart(own, !asIs);
    }
    CloseHandle(logTo);
    wprintf(L"\nDone. The result is in Start-probe-log.txt, beside this program.\n");
    return finish(0);
}
