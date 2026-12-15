// Replaces IVRDriverInput's CreateScalarComponent and UpdateScalarComponent for every driver in vrserver.
// Windows patches the functions with MinHook; Linux patches the interface's vtable.
#pragma once

#include <openvr_driver.h>

#include <string>

struct InputHook
{
    void *create;
    void *update;
    // Receive the functions the replacements call through to.
    void **originalCreate;
    void **originalUpdate;
};

enum class InputHookResult
{
    Hooked,
    Shared,
    PartlyShared,
    UnknownLayout,
    Failed,
};

// CreateScalarComponent and UpdateScalarComponent's places in the IVRDriverInput vtable.
constexpr int kCreateScalarSlot = 2;
constexpr int kUpdateScalarSlot = 3;

bool InitializeInputHooks();

// Prepares one interface version. Nothing is replaced until EnableInputHooks.
InputHookResult AddInputHook(const char *version, void **vtable, const InputHook &hook);

// Whether vrserver offers an IVRDriverInput version newer than the ones this driver hooks.
bool HasNewerInputVersion(vr::IVRDriverContext *context);

bool EnableInputHooks();

void RemoveInputHooks();
