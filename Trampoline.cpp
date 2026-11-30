#include "Trampoline.h"
#include <cstring>
#include <cstdio>

namespace {

struct Rec {
    void*   target = nullptr;
    void*   tramp  = nullptr;
    uint8_t orig[32] = {};
    size_t  len    = 0;
    bool    active = false;
};

Rec g_rec;

constexpr uint8_t kAbsJmp[14] = { 0xFF, 0x25, 0, 0, 0, 0 };

bool WriteBytes(void* at, const void* src, size_t n) {
    DWORD old;
    if (!VirtualProtect(at, n, PAGE_EXECUTE_READWRITE, &old)) return false;
    memcpy(at, src, n);
    VirtualProtect(at, n, old, &old);
    FlushInstructionCache(GetCurrentProcess(), at, n);
    return true;
}

void* AllocNear(void* target, size_t size) {
    SYSTEM_INFO si; GetSystemInfo(&si);
    const uintptr_t base = (uintptr_t)target;
    const uintptr_t gran = si.dwAllocationGranularity;
    const uintptr_t minA = (uintptr_t)si.lpMinimumApplicationAddress;

    for (uintptr_t d = gran; d < 0x40000000ULL; d += gran) {
        if (base - d < minA) break;
        if (void* p = VirtualAlloc((void*)(base - d), size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE))
            return p;
    }
    return VirtualAlloc(nullptr, size, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
}

bool DecodeOne(const uint8_t* p, size_t max, size_t* len, bool* ripRel, size_t* ripOff, bool* isBranch) {
    size_t i = 0;
    *ripRel = false; *ripOff = 0; *isBranch = false;
    bool rexW = false;

    for (;;) {
        if (i >= max) return false;
        const uint8_t b = p[i];
        if (b == 0x66 || b == 0x67 || b == 0xF0 || b == 0xF2 || b == 0xF3 ||
            b == 0x2E || b == 0x36 || b == 0x3E || b == 0x26 || b == 0x64 || b == 0x65) { ++i; continue; }
        break;
    }
    if (i >= max) return false;
    if ((p[i] & 0xF0) == 0x40) { rexW = (p[i] & 0x08) != 0; ++i; }
    if (i >= max) return false;

    const uint8_t op = p[i++];

    if (op == 0xE8 || op == 0xE9) { *isBranch = true; *len = i + 4; return *len <= max; }
    if (op == 0xEB)               { *isBranch = true; *len = i + 1; return *len <= max; }

    bool hasModRm = false;
    size_t imm = 0;

    if ((op >= 0x50 && op <= 0x5F) || (op >= 0x90 && op <= 0x97) ||
         op == 0xC3 || op == 0xCC || op == 0xC9) { }
    else if (op == 0x6A) imm = 1;
    else if (op == 0x68) imm = 4;
    else if (op >= 0xB0 && op <= 0xB7) imm = 1;
    else if (op >= 0xB8 && op <= 0xBF) imm = rexW ? 8 : 4;
    else if ((op & 0x07) == 0x04 && op <= 0x3D) imm = 1;
    else if (op == 0xA8) imm = 1;
    else if (op == 0xA9) imm = 4;
    else if (op == 0x0F) {
        if (i >= max) return false;
        const uint8_t op2 = p[i++];
        if (op2 == 0x1E || op2 == 0x1F || op2 == 0xB6 || op2 == 0xB7 ||
            op2 == 0xBE || op2 == 0xBF || op2 == 0x84 || op2 == 0x85) hasModRm = true;
        else if (op2 == 0x05) { *isBranch = true; *len = i + 4; return *len <= max; }
        else return false;
    }
    else switch (op) {
        case 0x88: case 0x89: case 0x8A: case 0x8B: case 0x8D:
        case 0x01: case 0x03: case 0x09: case 0x0B: case 0x21: case 0x23:
        case 0x29: case 0x2B: case 0x31: case 0x33: case 0x39: case 0x3B:
        case 0x84: case 0x85: case 0x86: case 0x87: case 0x63:
        case 0xFE: case 0xFF: case 0xD1: case 0xD3: case 0xC1: case 0xF7:
            hasModRm = true; break;
        case 0x80: hasModRm = true; imm = 1; break;
        case 0x81: hasModRm = true; imm = 4; break;
        case 0x83: hasModRm = true; imm = 1; break;
        case 0xC6: hasModRm = true; imm = 1; break;
        case 0xC7: hasModRm = true; imm = 4; break;
        default: return false;
    }

    if (hasModRm) {
        if (i >= max) return false;
        const uint8_t modrm = p[i++];
        const uint8_t mod = modrm >> 6, rm = modrm & 7;
        if (mod != 3) {
            if (rm == 4) {
                if (i >= max) return false;
                const uint8_t sib = p[i++];
                if (mod == 0 && (sib & 7) == 5) i += 4;
            }
            if (mod == 0 && rm == 5) { *ripRel = true; *ripOff = i; i += 4; }
            else if (mod == 1) i += 1;
            else if (mod == 2) i += 4;
        }
    }

    *len = i + imm;
    return *len <= max;
}

} // namespace

namespace tramp {

bool Install(void* target, void* hook, void** outTrampoline, char* err, size_t errLen) {
    if (g_rec.active) { strncpy_s(err, errLen, "hook already installed", _TRUNCATE); return false; }

    auto* t = static_cast<uint8_t*>(target);
    size_t total = 0, n = 0;
    size_t ripAt[16]; size_t ripCount = 0;

    while (total < kMinSteal && n < 32) {
        size_t len, ripOff; bool rip, br;
        if (!DecodeOne(t + total, 32, &len, &rip, &ripOff, &br)) {
            strncpy_s(err, errLen, "unsupported prologue opcode", _TRUNCATE); return false;
        }
        if (br) {
            if (total >= kMinSteal) break;
            strncpy_s(err, errLen, "relative branch inside prologue", _TRUNCATE); return false;
        }
        if (rip && ripCount < 16) ripAt[ripCount++] = total + ripOff;
        total += len; ++n;
    }
    if (total < kMinSteal) { strncpy_s(err, errLen, "prologue shorter than 14 bytes", _TRUNCATE); return false; }
    if (total > sizeof(g_rec.orig)) { strncpy_s(err, errLen, "prologue larger than buffer", _TRUNCATE); return false; }

    auto* tramp = static_cast<uint8_t*>(AllocNear(target, total + 32));
    if (!tramp) { strncpy_s(err, errLen, "VirtualAlloc near target failed", _TRUNCATE); return false; }

    memcpy(tramp, t, total);

    const int64_t delta = (int64_t)(intptr_t)tramp - (int64_t)(intptr_t)target;
    for (size_t k = 0; k < ripCount; ++k) {
        int32_t disp; memcpy(&disp, tramp + ripAt[k], 4);
        const int64_t fixed = (int64_t)disp + delta;
        if (fixed > INT32_MAX || fixed < INT32_MIN) {
            VirtualFree(tramp, 0, MEM_RELEASE);
            strncpy_s(err, errLen, "rip-relative displacement overflow", _TRUNCATE);
            return false;
        }
        const int32_t f32 = (int32_t)fixed;
        memcpy(tramp + ripAt[k], &f32, 4);
    }

    memcpy(tramp + total, kAbsJmp, sizeof(kAbsJmp));
    void* back = static_cast<uint8_t*>(target) + total;
    memcpy(tramp + total + 6, &back, 8);
    FlushInstructionCache(GetCurrentProcess(), tramp, total + 14);

    uint8_t patch[32];
    memcpy(patch, kAbsJmp, sizeof(kAbsJmp));
    memcpy(patch + 6, &hook, 8);
    for (size_t i = sizeof(kAbsJmp); i < total; ++i) patch[i] = 0x90;

    memcpy(g_rec.orig, t, total);
    if (!WriteBytes(t, patch, total)) {
        VirtualFree(tramp, 0, MEM_RELEASE);
        strncpy_s(err, errLen, "VirtualProtect patch failed", _TRUNCATE);
        return false;
    }

    g_rec.target = target; g_rec.tramp = tramp; g_rec.len = total; g_rec.active = true;
    *outTrampoline = tramp;
    return true;
}

void Uninstall() {
    if (!g_rec.active) return;
    WriteBytes(g_rec.target, g_rec.orig, g_rec.len);
    VirtualFree(g_rec.tramp, 0, MEM_RELEASE);
    g_rec = Rec{};
}

bool IsInstalled() { return g_rec.active; }
size_t StolenLength() { return g_rec.len; }

} // namespace tramp