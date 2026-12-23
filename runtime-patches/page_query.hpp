#pragma once
#include <Windows.h>
#include <Psapi.h>
#include <cstdint>

// VirtualQuery measures the whole region around an address, which takes longer the more memory a stage uses.
// This answers for the single page when the range fits in one resident page, and falls back to VirtualQuery otherwise.
inline SIZE_T QueryPage(const void* address, size_t bytes, MEMORY_BASIC_INFORMATION* out) {
    constexpr uintptr_t Page = 0x1000;
    const auto at = reinterpret_cast<uintptr_t>(address);
    if (bytes && (at & (Page - 1)) + bytes <= Page) {
        PSAPI_WORKING_SET_EX_INFORMATION info{};
        info.VirtualAddress = reinterpret_cast<void*>(at & ~(Page - 1));
        if (K32QueryWorkingSetEx(GetCurrentProcess(), &info, sizeof(info)) && info.VirtualAttributes.Valid &&
            info.VirtualAttributes.Win32Protection) {
            *out = {};
            out->BaseAddress = info.VirtualAddress;
            out->RegionSize = Page;
            out->State = MEM_COMMIT;
            out->Protect = static_cast<DWORD>(info.VirtualAttributes.Win32Protection);
            return sizeof(*out);
        }
    }
    return VirtualQuery(address, out, sizeof(*out));
}
