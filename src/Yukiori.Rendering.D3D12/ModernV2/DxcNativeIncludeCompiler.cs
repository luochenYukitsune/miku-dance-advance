// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Yukiori.Rendering.D3D12;

/// <summary>
/// Virtual include source for DXC compilation. Implementations resolve HLSL <c>#include</c>
/// paths solely from deterministic in-memory or embedded resources without touching the host filesystem.
/// </summary>
public interface IDxcIncludeSource
{
    bool TryResolveInclude(string normalizedPath, out string content);
}

/// <summary>Dictionary-backed virtual include source for tests and modular shader compilation.</summary>
public sealed class DxcDictionaryIncludeSource : IDxcIncludeSource
{
    private readonly Dictionary<string, string> files;

    public DxcDictionaryIncludeSource(IEnumerable<KeyValuePair<string, string>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in entries)
        {
            string normalized = DxcIncludePathUtility.Normalize(pair.Key);
            files[normalized] = pair.Value ?? throw new ArgumentException($"Include '{pair.Key}' cannot be null.", nameof(entries));
        }
    }

    public bool TryResolveInclude(string normalizedPath, out string content)
        => files.TryGetValue(DxcIncludePathUtility.Normalize(normalizedPath), out content!);
}

internal static class DxcIncludePathUtility
{
    internal static string Normalize(string rawPath, string? baseDirectory = null)
    {
        string path = (rawPath ?? string.Empty).Trim().Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        path = path.TrimStart('/');
        if (!string.IsNullOrEmpty(baseDirectory) && !path.Contains('/', StringComparison.Ordinal))
            path = baseDirectory + "/" + path;

        string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (seg == ".") continue;
            if (seg == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(seg);
        }
        return string.Join('/', stack);
    }

    internal static string? GetDirectory(string normalizedPath)
    {
        int slash = normalizedPath.LastIndexOf('/');
        return slash > 0 ? normalizedPath[..slash] : null;
    }
}

/// <summary>
/// In-process COM bridge to <c>dxcompiler.dll</c> (<c>IDxcCompiler3</c> + <c>IDxcUtils</c> + custom
/// virtual <c>IDxcIncludeHandler</c>) for fast, filesystem-isolated SM6.0+ compilation with <c>#include</c>.
/// </summary>
internal static unsafe class DxcNativeIncludeCompiler
{
    private const uint DxcCpUtf8 = 65001;
    private const uint DxcOutObject = 1;
    private const uint DxcOutErrors = 2;
    private const int HResultOk = 0;
    private const int HResultNoInterface = unchecked((int)0x80004002);
    private const int HResultFileNotFound = unchecked((int)0x80070002);

    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidDxcBlob = new("8BA5FB08-5195-40E2-AC58-0D989C3A0102");
    private static readonly Guid IidDxcBlobUtf8 = new("3DA636C9-BA71-4024-A301-30CBF125305B");
    private static readonly Guid IidDxcIncludeHandler = new("7F61FC7D-950D-467F-B3E3-3C02FB49187C");
    private static readonly Guid IidDxcUtils = new("4605C4CB-2019-492A-ADA4-65F20BB7D67F");
    private static readonly Guid IidDxcResult = new("58346CDA-DDE7-4497-9461-6F87AF5E0659");
    private static readonly Guid IidDxcCompiler3 = new("228B4687-5A6A-4730-900C-9702B2203F54");
    private static readonly Guid ClsidDxcCompiler = new("73E22D93-E6CE-47F3-B5BF-F0664F39C1B0");
    private static readonly Guid ClsidDxcUtils = new("6245D6AF-66E0-48FD-80B4-4D271796748C");

    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly ConcurrentDictionary<string, nint> CreateInstanceProcs = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly void** IncludeHandlerVtable = AllocateIncludeHandlerVtable();

    [StructLayout(LayoutKind.Sequential)]
    private struct DxcBuffer
    {
        public void* Ptr;
        public nuint Size;
        public uint Encoding;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeIncludeHandlerObject
    {
        public void** Vtable;
        public int RefCount;
        public nint StateHandle;
    }

    private sealed class IncludeHandlerState(IDxcIncludeSource source, void* utilsPtr, string? rootDirectory)
    {
        internal readonly IDxcIncludeSource Source = source;
        internal readonly void* UtilsPtr = utilsPtr;
        internal readonly string? RootDirectory = rootDirectory;
        internal readonly HashSet<string> LoadedIncludes = new(StringComparer.OrdinalIgnoreCase);
    }

    internal readonly record struct NativeCompileOutput(byte[] Dxil, string Diagnostics, IReadOnlyCollection<string> LoadedIncludes);

    internal static bool IsAvailable(string compilerPath)
        => TryGetCreateInstance(compilerPath) != 0;

    internal static NativeCompileOutput Compile(
        string compilerPath,
        ReadOnlySpan<byte> sourceUtf8,
        string sourceName,
        string entryPoint,
        string profile,
        IReadOnlyList<string> baseFlags,
        KeyValuePair<string, string?>[] macros,
        IDxcIncludeSource includeSource)
    {
        nint createProcAddr = TryGetCreateInstance(compilerPath);
        if (createProcAddr == 0)
            throw new DxcShaderCompilationException("Native dxcompiler.dll is unavailable beside dxc.exe.", string.Empty, null);

        var createInstance = (delegate* unmanaged[Stdcall]<Guid*, Guid*, void**, int>)createProcAddr;
        void* utils = null;
        void* compiler = null;
        void* result = null;
        void* objBlob = null;
        void* errBlob = null;
        NativeIncludeHandlerObject* includeHandler = null;
        List<nint> allocatedArgs = [];

        try
        {
            Guid clsidUtils = ClsidDxcUtils;
            Guid iidUtils = IidDxcUtils;
            int hr = createInstance(&clsidUtils, &iidUtils, &utils);
            if (hr < 0 || utils is null)
                throw new DxcShaderCompilationException("DxcCreateInstance(IDxcUtils) failed.", $"HRESULT=0x{hr:X8}", hr);

            Guid clsidCompiler = ClsidDxcCompiler;
            Guid iidCompiler = IidDxcCompiler3;
            hr = createInstance(&clsidCompiler, &iidCompiler, &compiler);
            if (hr < 0 || compiler is null)
                throw new DxcShaderCompilationException("DxcCreateInstance(IDxcCompiler3) failed.", $"HRESULT=0x{hr:X8}", hr);

            var state = new IncludeHandlerState(includeSource, utils, DxcIncludePathUtility.GetDirectory(DxcIncludePathUtility.Normalize(sourceName)));
            includeHandler = CreateNativeIncludeHandler(state);

            var argStrings = new List<string>(baseFlags.Count + macros.Length * 2 + 7)
            {
                sourceName,
                "-T", profile,
                "-E", entryPoint,
                "-encoding", "utf8",
            };
            for (int i = 0; i < baseFlags.Count; i++)
                argStrings.Add(baseFlags[i]);
            for (int i = 0; i < macros.Length; i++)
            {
                argStrings.Add("-D");
                argStrings.Add(macros[i].Value is null ? macros[i].Key : $"{macros[i].Key}={macros[i].Value}");
            }

            nint* argPtrs = stackalloc nint[argStrings.Count];
            for (int i = 0; i < argStrings.Count; i++)
            {
                nint p = Marshal.StringToHGlobalUni(argStrings[i]);
                allocatedArgs.Add(p);
                argPtrs[i] = p;
            }

            Guid iidResult = IidDxcResult;
            fixed (byte* srcPtr = sourceUtf8)
            {
                var buffer = new DxcBuffer
                {
                    Ptr = srcPtr,
                    Size = (nuint)sourceUtf8.Length,
                    Encoding = DxcCpUtf8,
                };
                void** compilerVtbl = *(void***)compiler;
                var compileFn = (delegate* unmanaged[Stdcall]<void*, DxcBuffer*, nint*, uint, void*, Guid*, void**, int>)compilerVtbl[3];
                hr = compileFn(compiler, &buffer, argPtrs, (uint)argStrings.Count, includeHandler, &iidResult, &result);
            }

            if (hr < 0 || result is null)
                throw new DxcShaderCompilationException($"IDxcCompiler3::Compile failed for {entryPoint} ({profile}).", $"HRESULT=0x{hr:X8}", hr);

            void** resultVtbl = *(void***)result;
            var getStatusFn = (delegate* unmanaged[Stdcall]<void*, int*, int>)resultVtbl[3];
            int status = 0;
            _ = getStatusFn(result, &status);

            string diagnostics = string.Empty;
            var getOutputFn = (delegate* unmanaged[Stdcall]<void*, uint, Guid*, void**, void**, int>)resultVtbl[7];
            Guid iidErrUtf8 = IidDxcBlobUtf8;
            if (getOutputFn(result, DxcOutErrors, &iidErrUtf8, &errBlob, null) >= 0 && errBlob is not null)
            {
                void** errVtbl = *(void***)errBlob;
                var getStrPtr = (delegate* unmanaged[Stdcall]<void*, byte*>)errVtbl[6];
                var getStrLen = (delegate* unmanaged[Stdcall]<void*, nuint>)errVtbl[7];
                byte* ptr = getStrPtr(errBlob);
                nuint len = getStrLen(errBlob);
                if (ptr is not null && len > 0)
                    diagnostics = Utf8.GetString(ptr, checked((int)len)).Trim();
            }

            if (status < 0)
                throw new DxcShaderCompilationException(
                    $"DXC could not compile {entryPoint} ({profile}).", diagnostics, status != 0 ? status : 1);

            Guid iidBlob = IidDxcBlob;
            int outHr = getOutputFn(result, DxcOutObject, &iidBlob, &objBlob, null);
            if (outHr < 0 || objBlob is null)
                throw new DxcShaderCompilationException(
                    $"DXC produced no DXIL output for {entryPoint} ({profile}).", diagnostics, outHr != 0 ? outHr : 1);

            void** blobVtbl = *(void***)objBlob;
            var getBufPtr = (delegate* unmanaged[Stdcall]<void*, void*>)blobVtbl[3];
            var getBufSize = (delegate* unmanaged[Stdcall]<void*, nuint>)blobVtbl[4];
            void* dxilPtr = getBufPtr(objBlob);
            nuint dxilSize = getBufSize(objBlob);
            if (dxilPtr is null || dxilSize < 4)
                throw new DxcShaderCompilationException("DXC returned an empty DXIL container.", diagnostics, 1);

            byte[] dxil = new byte[checked((int)dxilSize)];
            new ReadOnlySpan<byte>(dxilPtr, dxil.Length).CopyTo(dxil);
            if (!dxil.AsSpan(0, 4).SequenceEqual("DXBC"u8))
                throw new DxcShaderCompilationException("DXC returned an invalid DXIL container.", diagnostics, 1);

            return new NativeCompileOutput(dxil, diagnostics, state.LoadedIncludes);
        }
        finally
        {
            for (int i = 0; i < allocatedArgs.Count; i++)
                Marshal.FreeHGlobal(allocatedArgs[i]);
            ReleaseCom(objBlob);
            ReleaseCom(errBlob);
            ReleaseCom(result);
            if (includeHandler is not null)
                ReleaseCom(includeHandler);
            ReleaseCom(compiler);
            ReleaseCom(utils);
        }
    }

    private static nint TryGetCreateInstance(string compilerPath)
    {
        if (!OperatingSystem.IsWindows())
            return 0;
        string? directory = Path.GetDirectoryName(compilerPath);
        if (string.IsNullOrEmpty(directory))
            return 0;
        return CreateInstanceProcs.GetOrAdd(directory, static dir =>
        {
            string dxilPath = Path.Combine(dir, "dxil.dll");
            if (File.Exists(dxilPath))
                _ = NativeLibrary.TryLoad(dxilPath, out _);

            string dxcompilerPath = Path.Combine(dir, "dxcompiler.dll");
            if (!File.Exists(dxcompilerPath))
                return 0;
            if (!NativeLibrary.TryLoad(dxcompilerPath, out nint handle))
                return 0;
            return NativeLibrary.TryGetExport(handle, "DxcCreateInstance", out nint proc) ? proc : 0;
        });
    }

    private static void ReleaseCom(void* obj)
    {
        if (obj is null) return;
        void** vtbl = *(void***)obj;
        var release = (delegate* unmanaged[Stdcall]<void*, uint>)vtbl[2];
        _ = release(obj);
    }

    private static void** AllocateIncludeHandlerVtable()
    {
        void** vtbl = (void**)NativeMemory.Alloc(4, (nuint)sizeof(void*));
        vtbl[0] = (delegate* unmanaged[Stdcall]<NativeIncludeHandlerObject*, Guid*, void**, int>)&IncludeHandlerQueryInterface;
        vtbl[1] = (delegate* unmanaged[Stdcall]<NativeIncludeHandlerObject*, uint>)&IncludeHandlerAddRef;
        vtbl[2] = (delegate* unmanaged[Stdcall]<NativeIncludeHandlerObject*, uint>)&IncludeHandlerRelease;
        vtbl[3] = (delegate* unmanaged[Stdcall]<NativeIncludeHandlerObject*, char*, void**, int>)&IncludeHandlerLoadSource;
        return vtbl;
    }

    private static NativeIncludeHandlerObject* CreateNativeIncludeHandler(IncludeHandlerState state)
    {
        var obj = (NativeIncludeHandlerObject*)NativeMemory.Alloc((nuint)sizeof(NativeIncludeHandlerObject));
        obj->Vtable = IncludeHandlerVtable;
        obj->RefCount = 1;
        obj->StateHandle = GCHandle.ToIntPtr(GCHandle.Alloc(state));
        return obj;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int IncludeHandlerQueryInterface(NativeIncludeHandlerObject* self, Guid* riid, void** ppvObject)
    {
        if (ppvObject is null || riid is null)
            return unchecked((int)0x80004003); // E_POINTER
        Guid id = *riid;
        if (id == IidIUnknown || id == IidDxcIncludeHandler)
        {
            *ppvObject = self;
            Interlocked.Increment(ref self->RefCount);
            return HResultOk;
        }
        *ppvObject = null;
        return HResultNoInterface;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint IncludeHandlerAddRef(NativeIncludeHandlerObject* self)
        => (uint)Interlocked.Increment(ref self->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint IncludeHandlerRelease(NativeIncludeHandlerObject* self)
    {
        int count = Interlocked.Decrement(ref self->RefCount);
        if (count == 0)
        {
            if (self->StateHandle != 0)
            {
                GCHandle.FromIntPtr(self->StateHandle).Free();
                self->StateHandle = 0;
            }
            NativeMemory.Free(self);
        }
        return (uint)Math.Max(0, count);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int IncludeHandlerLoadSource(NativeIncludeHandlerObject* self, char* pFilename, void** ppIncludeSource)
    {
        if (ppIncludeSource is null)
            return unchecked((int)0x80004003);
        *ppIncludeSource = null;
        if (pFilename is null || self->StateHandle == 0)
            return HResultFileNotFound;

        try
        {
            if (GCHandle.FromIntPtr(self->StateHandle).Target is not IncludeHandlerState state)
                return HResultFileNotFound;

            string raw = Marshal.PtrToStringUni((nint)pFilename) ?? string.Empty;
            string normalized = DxcIncludePathUtility.Normalize(raw);
            string resolvedKey = normalized;
            bool found = state.Source.TryResolveInclude(normalized, out string content);

            if (!found && !string.IsNullOrEmpty(state.RootDirectory))
            {
                string relative = DxcIncludePathUtility.Normalize(raw, state.RootDirectory);
                found = state.Source.TryResolveInclude(relative, out content);
                if (found) resolvedKey = relative;
            }

            if (!found)
            {
                int lastSlash = normalized.LastIndexOf('/');
                if (lastSlash >= 0)
                {
                    string fileOnly = normalized[(lastSlash + 1)..];
                    found = state.Source.TryResolveInclude(fileOnly, out content);
                    if (found) resolvedKey = fileOnly;
                }
            }

            if (!found)
                return HResultFileNotFound;

            byte[] utf8Bytes = Utf8.GetBytes(content);
            void** utilsVtbl = *(void***)state.UtilsPtr;
            var createBlobFn = (delegate* unmanaged[Stdcall]<void*, void*, uint, uint, void**, int>)utilsVtbl[6];
            void* blob = null;
            fixed (byte* ptr = utf8Bytes)
            {
                int hr = createBlobFn(state.UtilsPtr, ptr, (uint)utf8Bytes.Length, DxcCpUtf8, &blob);
                if (hr < 0 || blob is null)
                    return hr < 0 ? hr : HResultFileNotFound;
            }
            state.LoadedIncludes.Add(resolvedKey);
            *ppIncludeSource = blob;
            return HResultOk;
        }
        catch
        {
            *ppIncludeSource = null;
            return HResultFileNotFound;
        }
    }
}
