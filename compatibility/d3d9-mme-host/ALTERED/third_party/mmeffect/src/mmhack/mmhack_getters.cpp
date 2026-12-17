// Upstream origin: jstzwj/MikuDanceStudio @ bfb6297aa63a37770efcd3f7a599de5dd39be12b
// Retained license: MIT (LICENSE.MikuDanceStudio.txt)
// -----------------------------------------------------------------------------
// Local MDA/Yukiori original additions and adaptations:
// Copyright (c) 2026 luochen Yukitsune. SPDX-License-Identifier: MPL-2.0
// (Subject to the retained upstream license and copyright terms above.)

// mmhack_getters.cpp - the 22 exported state-query functions.
//
// In the original binary every getter is a tiny reader over MMHack's .data
// state block; the per-export evidence address is cited above each function.
#include "mmhack_state.h"
#include "mmhack_api.h"

#include "mda_mme_bridge_v1.h"

MmhState g_mmh;

extern "C" {

// --- ordinal 1 [0x1800012d0 GetAcsAttachedPmd] ------------------------------
BOOL __cdecl GetAcsAttachedPmd(unsigned long long accessory_id,
                               unsigned long long* model_id, int* bone_index)
{
    // This legacy BOOL cannot distinguish an unattached object from a host
    // callback failure. Failures are latched for the host to reject the frame.
    MdaMmeParentV1 parent{sizeof(MdaMmeParentV1), MDA_MME_BRIDGE_VERSION, 0, 0, 0};
    const int32_t status = MdaMmeQueryParentV1(accessory_id, &parent);
    if (model_id) *model_id = status == MDA_MME_OK ? parent.model_id : 0;
    if (bone_index) *bone_index = status == MDA_MME_OK ? parent.bone_index : 0;
    return status == MDA_MME_OK && parent.attached ? TRUE : FALSE;
}

// --- ordinal 2 [0x1800012c0 GetBlendMode; DAT_18006e7b8] --------------------
int __cdecl GetBlendMode(void)
{
    return g_mmh.blendMode;
}

// --- ordinal 3 [0x180001780 GetClearColor; DAT_18006ccc4] -------------------
D3DCOLOR __cdecl GetClearColor(void)
{
    return g_mmh.clearColor;
}

// --- ordinal 4 [0x180001050 GetCurrentDrawType; DAT_18006e798] --------------
int __cdecl GetCurrentDrawType(void)
{
    return g_mmh.currentDrawType;
}

// --- ordinal 5 [0x180001290 GetCurrentEffect; DAT_18006e7a0] ----------------
void* __cdecl GetCurrentEffect(void)
{
    return g_mmh.currentEffect;
}

// --- ordinal 6 [0x180001090 GetCurrentFrameTime; DAT_18006e79c] -------------
float __cdecl GetCurrentFrameTime(void)
{
    return g_mmh.frameTime;
}

// --- ordinal 7 [0x180001040 GetCurrentModelID; DAT_18006e868] ---------------
unsigned long long __cdecl GetCurrentModelID(void)
{
    return g_mmh.currentModelID;
}

// --- ordinal 8 [0x1800012b0 GetCurrentSubsetIndex; DAT_18006ccc0] -----------
int __cdecl GetCurrentSubsetIndex(void)
{
    return g_mmh.currentSubsetIndex;
}

// --- ordinal 9 [0x180001070 GetDrawnWindow; DAT_18006e7c0] ------------------
HWND __cdecl GetDrawnWindow(void)
{
    return g_mmh.presentWindow;
}

// --- ordinal 10 [0x180001330 GetLightViewProjMatrix] ------------------------
void __cdecl GetLightViewProjMatrix(D3DMATRIX* light_view,
                                    D3DMATRIX* light_projection,
                                    D3DMATRIX* light_view_projection)
{
    MmhComputeLightViewProjMatrix(light_view, light_projection, light_view_projection);
}

// --- ordinal 11 [0x180001060 GetMMDMainWindow; DAT_18006e7e0] ---------------
HWND __cdecl GetMMDMainWindow(void)
{
    return g_mmh.mainWindow;
}

// --- ordinal 12 [0x180001130 GetMaterialName] -------------------------------
const wchar_t* __cdecl GetMaterialName(unsigned long long object_id,
                                       unsigned long material_index, int name_kind)
{
    return MmhGetMaterialName(object_id, material_index, name_kind);
}

// --- ordinal 13 [0x1800010e0 GetSphereMapMode; bytes @0x18006e789/78a] ------
MMH_SPHERE_MAP_MODE __cdecl GetSphereMapMode(void)
{
    // Original RVA 0x10E9/0x10F5/0x1106 returns a full 32-bit value in
    // EAX, consumed without zero-extension by MMEffect RVA 0x59CC8.
    if (g_mmh.sphereUsed == 0)
        return MMH_SPHERE_NONE;
    if (g_mmh.subTexUsed != 0)
        return MMH_SPHERE_SUBTEXTURE;
    return g_mmh.sphereAdd != 0 ? MMH_SPHERE_ADD : MMH_SPHERE_MULTIPLY;
}

// --- ordinal 14 [0x1800010d0 GetSphereMapTexture; DAT_18006e7b0] ------------
IDirect3DBaseTexture9* __cdecl GetSphereMapTexture(void)
{
    return g_mmh.sphereTexture;
}

// --- ordinal 15 [0x1800010a0 GetTexture; DAT_18006e7a8] ---------------------
IDirect3DBaseTexture9* __cdecl GetTexture(void)
{
    return g_mmh.baseTexture;
}

// --- ordinal 16 [0x1800010b0 GetToonTexture] ---------------------------------
IDirect3DBaseTexture9* __cdecl GetToonTexture(void)
{
    // Only for PMD models (DAT_18006e870 == 1); texture comes from the
    // toon cache for the current material. [FUN_18000f810]
    if (g_mmh.currentObjectKind != 1)
        return nullptr;
    return MmhGetCurrentToonTexture(g_mmh.currentModelID);
}

// --- ordinal 17 [0x180001770 IsDebugMode; DAT_18006e7bc] --------------------
BOOL __cdecl IsDebugMode(void)
{
    return g_mmh.debugMode ? TRUE : FALSE;
}

// --- ordinal 18 [0x180001080 IsEditMode; DAT_18006e796 == 0] ----------------
BOOL __cdecl IsEditMode(void)
{
    return g_mmh.notEditMode == 0 ? TRUE : FALSE;
}

// --- ordinal 19 [0x1800012a0 IsEffectFileUsed; DAT_18006e795] ---------------
BOOL __cdecl IsEffectFileUsed(void)
{
    return g_mmh.effectFileUsed ? TRUE : FALSE;
}

// --- ordinal 20 [0x180001110 IsToonUsed] -------------------------------------
BOOL __cdecl IsToonUsed(void)
{
    // [0x180001122] The original is a pure bool:
    //   (DAT_18006e798 == 1 || DAT_18006e798 == 2) && BYTE3(qword_18006e788) == 0
    // Always FALSE when drawType is neither 1 nor 2 (the original has no path returning numeric technic high bits).
    return ((g_mmh.currentDrawType == 1 || g_mmh.currentDrawType == 2) &&
            g_mmh.diffuseFlag == 0)
               ? TRUE
               : FALSE;
}

// --- ordinal 21 [0x180001790 LoadedPMMFile] ----------------------------------
const wchar_t* __cdecl LoadedPMMFile(void)
{
    // One-shot: returns the last loaded .pmm path once, then clears the flag.
    static std::wstring ret;
    ret.clear();
    if (!g_mmh.loadedPmmFlag)
        return nullptr;
    ret = g_mmh.loadedPMMFile;
    g_mmh.loadedPMMFile.clear();
    g_mmh.loadedPmmFlag = false;
    return ret.c_str();
}

// --- ordinal 22 [0x180001840 SavedPMMFile] -----------------------------------
const wchar_t* __cdecl SavedPMMFile(void)
{
    // Pops the front of the save list; nullptr when empty.
    static std::wstring ret;
    ret.clear();
    if (g_mmh.savedPmmList.empty())
        return nullptr;
    ret = g_mmh.savedPmmList.front();
    g_mmh.savedPmmList.pop_front();
    return ret.c_str();
}

} // extern "C"
