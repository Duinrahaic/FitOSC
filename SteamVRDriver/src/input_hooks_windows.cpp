#include "input_hooks.h"

#include <MinHook.h>

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <iterator>
#include <vector>

namespace
{
    constexpr const char *kVerifiedInputVersion = "IVRDriverInput_005";

    // _005 is only hooked when its slots start like a vrserver build whose layout was checked by disassembly, so a
    // SteamVR update that moves them can't make the hooks read the wrong arguments. These prologues forward the
    // CreateScalar arguments (type and units on the stack) and the UpdateScalar value and time offset. To support a
    // new vrserver, confirm the slots still take those arguments and add its prologues here.
    struct KnownPrologues
    {
        std::vector<uint8_t> create;
        std::vector<uint8_t> update;
    };

    const KnownPrologues kKnownInput005[] = {
        // vrserver 2.19.1
        {{0x48, 0x83, 0xEC, 0x48, 0x8B, 0x44, 0x24, 0x78, 0x89, 0x44, 0x24, 0x30, 0x8B, 0x44, 0x24, 0x70, 0x89, 0x44,
          0x24, 0x28, 0x4C, 0x89, 0x4C, 0x24, 0x20},
         {0x48, 0x83, 0xEC, 0x38, 0x4C, 0x8B, 0xC2, 0xF2, 0x0F, 0x11, 0x5C, 0x24, 0x20}},
    };

    std::vector<void *> g_hookedTargets;

    bool StartsWith(const void *code, const std::vector<uint8_t> &prologue)
    {
        return std::memcmp(code, prologue.data(), prologue.size()) == 0;
    }

    bool IsKnownInput005(const void *create, const void *update)
    {
        return std::any_of(std::begin(kKnownInput005), std::end(kKnownInput005), [&](const KnownPrologues &known) {
            return StartsWith(create, known.create) && StartsWith(update, known.update);
        });
    }

    bool IsHooked(void *target)
    {
        return std::find(g_hookedTargets.begin(), g_hookedTargets.end(), target) != g_hookedTargets.end();
    }
}

bool InitializeInputHooks()
{
    return MH_Initialize() == MH_OK;
}

InputHookResult AddInputHook(const char *version, void **vtable, const InputHook &hook)
{
    void *create = vtable[kCreateScalarSlot];
    void *update = vtable[kUpdateScalarSlot];
    if (std::strcmp(version, kVerifiedInputVersion) == 0 && !IsKnownInput005(create, update))
        return InputHookResult::UnknownLayout;

    bool createHooked = IsHooked(create);
    bool updateHooked = IsHooked(update);
    if (createHooked || updateHooked)
        return createHooked && updateHooked ? InputHookResult::Shared : InputHookResult::PartlyShared;

    if (MH_CreateHook(create, hook.create, hook.originalCreate) != MH_OK ||
        MH_CreateHook(update, hook.update, hook.originalUpdate) != MH_OK)
        return InputHookResult::Failed;

    g_hookedTargets.push_back(create);
    g_hookedTargets.push_back(update);
    return InputHookResult::Hooked;
}

bool HasNewerInputVersion(vr::IVRDriverContext *)
{
    return false;
}

bool EnableInputHooks()
{
    return !g_hookedTargets.empty() && MH_EnableHook(MH_ALL_HOOKS) == MH_OK;
}

void RemoveInputHooks()
{
    MH_DisableHook(MH_ALL_HOOKS);
    MH_Uninitialize();
    g_hookedTargets.clear();
}
