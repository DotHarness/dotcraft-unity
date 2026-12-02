#include <windows.h>
#include <cstdint>
#include <cstdio>
#include <fstream>
#include <limits>
#include <string>
#include <string_view>
#include <vector>

enum CoreClrStage : DWORD {
    InvalidInput = 20,
    RuntimeNotReady = 21,
    RuntimeExportsMissing = 22,
    ByteLoaderMissing = 23,
    EntryReadFailed = 24,
    EntryLoadFailed = 25,
    EntryPointMissing = 26,
    RegistrationFailed = 27,
    UnexpectedFailure = 28,
};

using CreateDelegate = void* (*)(const char*, const char*, const char*);
using LoadBytes = int (*)(const uint8_t*, intptr_t, const uint8_t*, intptr_t, void*, void*);
using Register = int (*)(const wchar_t*);

static std::wstring ModulePath(HMODULE module)
{
    std::wstring path(32768, L'\0');
    auto length = GetModuleFileNameW(module, path.data(), static_cast<DWORD>(path.size()));
    if (length == 0 || length >= path.size()) return {};
    path.resize(length);
    return path;
}

static bool IsLoadedAt(HMODULE module, const std::wstring& path)
{
    return module && _wcsicmp(ModulePath(module).c_str(), path.c_str()) == 0;
}

static HMODULE ReadyCoreClr()
{
    if (GetModuleHandleW(L"mono-2.0-bdwgc.dll") || GetModuleHandleW(L"mono-2.0-sgen.dll"))
        return nullptr;
    auto imagePath = ModulePath(nullptr);
    auto separator = imagePath.find_last_of(L"\\/");
    if (separator == std::wstring::npos || _wcsicmp(imagePath.c_str() + separator + 1, L"Unity.exe") != 0)
        return nullptr;
    auto root = imagePath.substr(0, separator + 1);
    auto runtime = GetModuleHandleW(L"coreclr.dll");
    if (!IsLoadedAt(runtime, root + L"CoreCLR\\native\\coreclr.dll") ||
        !IsLoadedAt(GetModuleHandleW(L"System.Private.CoreLib.dll"), root + L"CoreCLR\\lib\\System.Private.CoreLib.dll") ||
        !IsLoadedAt(GetModuleHandleW(L"UnityEditor.CoreModule.dll"), root + L"Data\\Managed\\UnityEngine\\UnityEditor.CoreModule.dll") ||
        !IsLoadedAt(GetModuleHandleW(L"UnityEngine.CoreModule.dll"), root + L"Data\\Managed\\UnityEngine\\UnityEngine.CoreModule.dll"))
        return nullptr;
    return runtime;
}

static std::string AssemblyName(const std::wstring& path)
{
    auto separator = path.find_last_of(L"\\/");
    auto file = separator == std::wstring::npos ? path : path.substr(separator + 1);
    if (file.size() <= 4 || _wcsicmp(file.c_str() + file.size() - 4, L".dll") != 0) return {};
    auto stem = file.substr(0, file.size() - 4);
    auto length = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, stem.c_str(), -1, nullptr, 0, nullptr, nullptr);
    if (length <= 1) return {};
    std::string utf8(length, '\0');
    if (!WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, stem.c_str(), -1, utf8.data(), length, nullptr, nullptr))
        return {};
    utf8.pop_back();
    return utf8;
}

static void RecordFailure(const std::wstring& rendezvous, CoreClrStage stage, int hr)
{
    auto path = rendezvous + L".error";
    auto file = CreateFileW(path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return;
    char message[80];
    auto size = sprintf_s(message, "CoreCLR bootstrap stage %lu (HRESULT 0x%08X).",
        static_cast<unsigned long>(stage), static_cast<unsigned int>(hr));
    if (size > 0)
    {
        DWORD written;
        WriteFile(file, message, static_cast<DWORD>(size), &written, nullptr);
    }
    CloseHandle(file);
}

extern "C" __declspec(dllexport) DWORD WINAPI BootstrapCoreClr(void* argument)
{
    try
    {
        if (!argument) return InvalidInput;
        auto input = std::wstring_view(static_cast<const wchar_t*>(argument));
        auto first = input.find(L'\n');
        if (first == std::wstring_view::npos || first == 0) return InvalidInput;
        auto second = input.find(L'\n', first + 1);
        if (second == std::wstring_view::npos || second == first + 1) return InvalidInput;
        auto third = input.find(L'\n', second + 1);
        if (third == std::wstring_view::npos || third == second + 1 || third + 1 == input.size() ||
            input.find(L'\n', third + 1) != std::wstring_view::npos) return InvalidInput;
        auto path = std::wstring(input.substr(0, first));
        auto identity = AssemblyName(path);
        if (identity.empty()) return InvalidInput;
        auto rendezvous = std::wstring(input.substr(third + 1));
        auto runtime = ReadyCoreClr();
        if (!runtime) return RuntimeNotReady;
        auto create = reinterpret_cast<CreateDelegate>(GetProcAddress(runtime, "unity_coreclr_create_delegate"));
        if (!create) return RuntimeExportsMissing;

        constexpr auto type = "DotCraft.Unity.CoreClrBootstrap.Entry";
        auto entry = reinterpret_cast<Register>(create(identity.c_str(), type, "Register"));
        if (!entry)
        {
            auto load = reinterpret_cast<LoadBytes>(create("System.Private.CoreLib",
                "Internal.Runtime.InteropServices.ComponentActivator", "LoadAssemblyBytes"));
            if (!load) return ByteLoaderMissing;
            std::ifstream stream(path.c_str(), std::ios::binary | std::ios::ate);
            auto length = stream.tellg();
            if (length <= 0 || length > (std::numeric_limits<int>::max)()) return EntryReadFailed;
            std::vector<uint8_t> bytes(static_cast<size_t>(length));
            if (!stream.seekg(0).read(reinterpret_cast<char*>(bytes.data()), static_cast<std::streamsize>(length)))
                return EntryReadFailed;
            auto hr = load(bytes.data(), static_cast<intptr_t>(bytes.size()), nullptr, 0, nullptr, nullptr);
            if (hr != 0) { RecordFailure(rendezvous, EntryLoadFailed, hr); return EntryLoadFailed; }
            entry = reinterpret_cast<Register>(create(identity.c_str(), type, "Register"));
        }
        if (!entry) return EntryPointMissing;
        auto result = entry(input.data() + first + 1);
        if (result != 0) { RecordFailure(rendezvous, RegistrationFailed, result); return RegistrationFailed; }
        return 0;
    }
    catch (...) { return UnexpectedFailure; }
}
