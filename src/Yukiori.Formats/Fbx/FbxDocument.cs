// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using Yukiori.Formats.Interchange;

namespace Yukiori.Formats.Fbx;

/// <summary>
/// Single static triangle mesh in right-handed, Y-up centimetres. FBX control points carry one
/// normal and UV each. String user properties belong to the mesh Model, not to the application.
/// </summary>
public sealed class FbxDocument
{
    private readonly byte[]? original;

    // Absent and explicitly empty layer names are distinct in an imported FBX.
    internal string? UvLayerName { get; init; }

    public FbxDocument(NeutralMeshConversionInput mesh, int version = 7400,
        IReadOnlyDictionary<string, string>? userProperties = null)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        Mesh = mesh;
        Version = version;
        UserProperties = userProperties ?? ReadOnlyDictionary<string, string>.Empty;
    }

    internal FbxDocument(NeutralMeshConversionInput mesh, int version, Dictionary<string, string> properties,
        byte[] original, double maxDeviation) : this(mesh, version, properties.AsReadOnly())
    {
        this.original = original;
        ImportDiagnostics = new ConversionDiagnosticReport(mesh.Name, $"FBX {version}", "neutral-mesh",
        [
            new(ConversionFidelity.Preserved, ConversionDiagnosticCategory.MaterialPartition,
                ConversionDiagnosticCodes.MaterialPartitionPreserved, "Materials", "Retained polygon material slots."),
            new(maxDeviation == 0 ? ConversionFidelity.Preserved : ConversionFidelity.Approximated,
                ConversionDiagnosticCategory.SourceMetadata, "FBX_NUMERIC_PRECISION", "Mesh",
                "Maximum absolute change converting mesh and material values to float32.", MaxDeviation: maxDeviation),
            new(ConversionFidelity.Preserved, ConversionDiagnosticCategory.SourceMetadata,
                ConversionDiagnosticCodes.SourceMetadataRetained, "Source", "Original file available via GetOriginalBytes().")
        ]);
    }

    public int Version { get; }
    public NeutralMeshConversionInput Mesh { get; }
    public IReadOnlyDictionary<string, string> UserProperties { get; }
    public ConversionDiagnosticReport? ImportDiagnostics { get; }

    /// <summary>Independent copy of the complete input, including exporter metadata, or null for a new mesh.</summary>
    public byte[]? GetOriginalBytes() => original?.ToArray();

    internal const int MaxPoints = 500_000;
    internal const int MaxTriangles = 1_000_000;
    internal const int MaxMaterials = 1024;
    internal const int MaxUserProperties = 256;
    internal const string ClassSeparator = "\0\u0001";

    internal static void CheckText(string value, bool allowEmpty = false)
    {
        if (value == null || (!allowEmpty && string.IsNullOrWhiteSpace(value)) || value.Contains('\0') ||
            value.Length > FbxBinary.MaxTextBytes || FbxBinary.Utf8.GetByteCount(value) > FbxBinary.MaxTextBytes - 16)
            throw new InvalidDataException("Invalid or oversized FBX text.");
    }
}
