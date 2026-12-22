// Drivers are separate libraries that only hold an interface pointer, so all their calls go through the vtable.
// Every object of one interface version shares that vtable, which is why patching it once reaches every driver,
// including those that fetched their pointer before this one loaded.

#include "input_hooks.h"

#include <sys/mman.h>
#include <unistd.h>

#include <algorithm>
#include <cstdint>
#include <fstream>
#include <ios>
#include <string>
#include <vector>

namespace
{
    // The first version after the ones this driver hooks. Drivers built for it would bypass the hooks.
    constexpr const char *kNewerInputVersion = "IVRDriverInput_006";

    struct PatchedSlot
    {
        void **slot;
        void *original;
        void *replacement;
    };

    std::vector<PatchedSlot> g_slots;

    // The mprotect flags of the mapping that holds an address, or -1 when nothing is mapped there.
    int ProtectionOf(const void *address)
    {
        auto target = reinterpret_cast<uintptr_t>(address);
        std::ifstream maps("/proc/self/maps");
        for (std::string line; std::getline(maps, line);)
        {
            // "start-end rwxp ..."
            size_t dash = line.find('-'), space = line.find(' ');
            if (dash == std::string::npos || space == std::string::npos || line.size() < space + 4)
                continue;
            uintptr_t start = std::stoull(line.substr(0, dash), nullptr, 16);
            uintptr_t end = std::stoull(line.substr(dash + 1, space - dash - 1), nullptr, 16);
            if (target < start || target >= end)
                continue;
            return (line[space + 1] == 'r' ? PROT_READ : 0) | (line[space + 2] == 'w' ? PROT_WRITE : 0) |
                   (line[space + 3] == 'x' ? PROT_EXEC : 0);
        }
        return -1;
    }

    // Writes a vtable entry, then puts its page's protection back as it was.
    bool WriteSlot(void **slot, void *value)
    {
        int protection = ProtectionOf(slot);
        if (protection < 0)
            return false;

        auto pageSize = static_cast<uintptr_t>(sysconf(_SC_PAGESIZE));
        void *page = reinterpret_cast<void *>(reinterpret_cast<uintptr_t>(slot) & ~(pageSize - 1));
        bool writable = (protection & PROT_WRITE) != 0;
        if (!writable && mprotect(page, pageSize, protection | PROT_WRITE) != 0)
            return false;
        // Other threads may be calling through this entry.
        __atomic_store_n(slot, value, __ATOMIC_RELEASE);
        if (!writable)
            mprotect(page, pageSize, protection);
        return true;
    }
}

bool InitializeInputHooks()
{
    return true;
}

InputHookResult AddInputHook(const char *, void **vtable, const InputHook &hook)
{
    void **create = &vtable[kCreateScalarSlot];
    void **update = &vtable[kUpdateScalarSlot];
    if (std::any_of(g_slots.begin(), g_slots.end(), [create](const PatchedSlot &slot) { return slot.slot == create; }))
        return InputHookResult::Shared;

    *hook.originalCreate = *create;
    *hook.originalUpdate = *update;
    g_slots.push_back({create, *create, hook.create});
    g_slots.push_back({update, *update, hook.update});
    return InputHookResult::Hooked;
}

bool HasNewerInputVersion(vr::IVRDriverContext *context)
{
    vr::EVRInitError error = vr::VRInitError_None;
    return context->GetGenericInterface(kNewerInputVersion, &error) != nullptr && error == vr::VRInitError_None;
}

bool EnableInputHooks()
{
    return !g_slots.empty() &&
           std::all_of(g_slots.begin(), g_slots.end(),
                       [](const PatchedSlot &slot) { return WriteSlot(slot.slot, slot.replacement); });
}

void RemoveInputHooks()
{
    for (const PatchedSlot &slot : g_slots)
        // Leave an entry alone when another driver patched it after this one.
        if (*slot.slot == slot.replacement)
            WriteSlot(slot.slot, slot.original);
    g_slots.clear();
}
