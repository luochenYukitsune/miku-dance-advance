// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#ifndef MDA_MODERN_V2_TRANSPARENCY_OIT_COMMON_HLSLI
#define MDA_MODERN_V2_TRANSPARENCY_OIT_COMMON_HLSLI

#include "ShaderInterop.hlsli"

// g_RwRawBuf[0] (u0, space1): counter, pixel-major sample heads, then nodes.
// g_RootU0: tile origin.xy / extent.zw; g_RootU1: samples, capacity, draw order base, unused.
static const uint MDA_OIT_COUNTER = 0u;
static const uint MDA_OIT_HEADS = 4u;
static const uint MDA_OIT_END = 0xFFFFFFFFu;
static const uint MDA_OIT_NODE_STRIDE = 28u;
static const uint MDA_OIT_NODE_NEXT = 8u;
static const uint MDA_OIT_NODE_COLOR = 12u;

uint MdaV2OitHeadAddress(uint2 tilePixel, uint sampleIndex)
{
    uint pixelIndex = tilePixel.y * g_RootU0.z + tilePixel.x;
    return MDA_OIT_HEADS + 4u * (pixelIndex * g_RootU1.x + sampleIndex);
}

uint MdaV2OitNodeAddress(uint node)
{
    uint headCount = g_RootU0.z * g_RootU0.w * g_RootU1.x;
    return MDA_OIT_HEADS + 4u * headCount + MDA_OIT_NODE_STRIDE * node;
}

void MdaV2OitAppend(uint2 tilePixel, uint sampleIndex, float depth, uint order, float4 color)
{
    uint node;
    g_RwRawBuf[0].InterlockedAdd(MDA_OIT_COUNTER, 1u, node);
    if (node >= g_RootU1.y)
        return;

    // Gather only exchanges heads; resolve dereferences nodes after the UAV barrier.
    uint next;
    g_RwRawBuf[0].InterlockedExchange(MdaV2OitHeadAddress(tilePixel, sampleIndex), node, next);
    uint address = MdaV2OitNodeAddress(node);
    g_RwRawBuf[0].Store3(address, uint3(asuint(depth), order, next));
    g_RwRawBuf[0].Store4(address + MDA_OIT_NODE_COLOR, asuint(color));
}

#endif
