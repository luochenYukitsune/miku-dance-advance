// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yukiori.Application.Formats;

/// <summary>Independent version dimensions tracked by <see cref="ProjectVersionEnvelope"/>.</summary>
public enum ProjectVersionDimension
{
    /// <summary>Outer container/package format version (for example, PMA/PMC archive manifest).</summary>
    Package,
    /// <summary>Animation, motion, timeline, solver, and project settings schema version.</summary>
    AnimationDocument,
    /// <summary>Logical static scene object, staging, and native lighting layout schema version.</summary>
    SceneLayout,
    /// <summary>Editor window/panel workspace layout schema version (optional in headless documents).</summary>
    EditorLayout,
}

/// <summary>Per-dimension forward/backward compatibility classification.</summary>
public enum VersionCompatibilityOutcome
{
    /// <summary>Declared version equals the reader's current native version.</summary>
    ExactMatch,
    /// <summary>Declared version is older than current but natively supported without upgrade restrictions.</summary>
    BackwardCompatible,
    /// <summary>Declared version is older than the legacy upgrade boundary and requires copy-on-upgrade handling.</summary>
    BackwardCompatibleRequiresUpgrade,
    /// <summary>Declared version is newer than current, but its MinimumReaderVersion permits additive reading.</summary>
    ForwardCompatibleAdditive,
    /// <summary>Optional dimension was omitted from the envelope.</summary>
    AbsentOptional,
    /// <summary>Required dimension was omitted from the envelope.</summary>
    MissingRequired,
    /// <summary>Declared version is older than the minimum supported version.</summary>
    UnsupportedTooOld,
    /// <summary>Declared version is newer than supported and cannot be safely read by this reader.</summary>
    UnsupportedTooNew,
}

/// <summary>Version stamp for a single independent project dimension, pairing written version with minimum reader version.</summary>
public sealed record ProjectLayerVersion
{
    public int Version { get; }
    public int MinimumReaderVersion { get; }

    public ProjectLayerVersion(int version, int minimumReaderVersion)
    {
        if (version < 1)
            throw new ArgumentOutOfRangeException(nameof(version), version, "Version must be at least 1.");
        if (minimumReaderVersion < 1 || minimumReaderVersion > version)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumReaderVersion), minimumReaderVersion,
                $"MinimumReaderVersion must be between 1 and Version ({version}).");
        }
        Version = version;
        MinimumReaderVersion = minimumReaderVersion;
    }

    /// <summary>Creates a version stamp whose minimum reader version equals its written version.</summary>
    public static ProjectLayerVersion Exact(int version) => new(version, version);

    /// <summary>Creates a version stamp declaring additive forward compatibility down to <paramref name="minimumReaderVersion"/>.</summary>
    public static ProjectLayerVersion Additive(int version, int minimumReaderVersion) => new(version, minimumReaderVersion);

    public override string ToString()
        => Version == MinimumReaderVersion ? $"v{Version}" : $"v{Version} (minReader={MinimumReaderVersion})";
}

/// <summary>Supported version range and compatibility rules for a single dimension.</summary>
public sealed record ProjectDimensionSupport
{
    public ProjectVersionDimension Dimension { get; }
    public int MinSupportedVersion { get; }
    public int CurrentVersion { get; }
    public int MaxSupportedVersion { get; }
    public bool Required { get; }
    public bool AllowForwardAdditive { get; }
    public int? LegacyUpgradeBoundaryVersion { get; }

    public ProjectDimensionSupport(ProjectVersionDimension dimension, int minSupportedVersion, int currentVersion,
        int maxSupportedVersion, bool required, bool allowForwardAdditive, int? legacyUpgradeBoundaryVersion = null)
    {
        if (!Enum.IsDefined(dimension))
            throw new ArgumentOutOfRangeException(nameof(dimension), dimension, "Unknown project version dimension.");
        if (minSupportedVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(minSupportedVersion), minSupportedVersion, "MinSupportedVersion must be at least 1.");
        if (currentVersion < minSupportedVersion)
            throw new ArgumentOutOfRangeException(nameof(currentVersion), currentVersion, "CurrentVersion must be >= MinSupportedVersion.");
        if (maxSupportedVersion < currentVersion)
            throw new ArgumentOutOfRangeException(nameof(maxSupportedVersion), maxSupportedVersion, "MaxSupportedVersion must be >= CurrentVersion.");
        if (legacyUpgradeBoundaryVersion.HasValue &&
            (legacyUpgradeBoundaryVersion.Value < minSupportedVersion || legacyUpgradeBoundaryVersion.Value > currentVersion))
        {
            throw new ArgumentOutOfRangeException(nameof(legacyUpgradeBoundaryVersion), legacyUpgradeBoundaryVersion,
                "LegacyUpgradeBoundaryVersion must lie between MinSupportedVersion and CurrentVersion.");
        }

        Dimension = dimension;
        MinSupportedVersion = minSupportedVersion;
        CurrentVersion = currentVersion;
        MaxSupportedVersion = maxSupportedVersion;
        Required = required;
        AllowForwardAdditive = allowForwardAdditive;
        LegacyUpgradeBoundaryVersion = legacyUpgradeBoundaryVersion;
    }

    /// <summary>Evaluates a single declared dimension version against this dimension's independent rules.</summary>
    public ProjectDimensionCompatibility Evaluate(ProjectLayerVersion? declared)
    {
        if (declared is null)
        {
            return Required
                ? new(Dimension, null, this, VersionCompatibilityOutcome.MissingRequired,
                    $"{Dimension} version is required but missing from the version envelope.")
                : new(Dimension, null, this, VersionCompatibilityOutcome.AbsentOptional,
                    $"{Dimension} version is optional and absent.");
        }

        if (declared.Version < MinSupportedVersion)
        {
            return new(Dimension, declared, this, VersionCompatibilityOutcome.UnsupportedTooOld,
                $"{Dimension} {declared} is older than minimum supported v{MinSupportedVersion}.");
        }

        if (declared.Version > MaxSupportedVersion)
        {
            if (AllowForwardAdditive && declared.MinimumReaderVersion <= MaxSupportedVersion)
            {
                return new(Dimension, declared, this, VersionCompatibilityOutcome.ForwardCompatibleAdditive,
                    $"{Dimension} {declared} is newer than v{MaxSupportedVersion} but permits additive reading (minReader <= {MaxSupportedVersion}).");
            }

            return new(Dimension, declared, this, VersionCompatibilityOutcome.UnsupportedTooNew,
                $"{Dimension} {declared} exceeds maximum supported v{MaxSupportedVersion} and cannot be read safely.");
        }

        if (declared.Version < CurrentVersion)
        {
            if (LegacyUpgradeBoundaryVersion.HasValue && declared.Version < LegacyUpgradeBoundaryVersion.Value)
            {
                return new(Dimension, declared, this, VersionCompatibilityOutcome.BackwardCompatibleRequiresUpgrade,
                    $"{Dimension} {declared} is a legacy version below v{LegacyUpgradeBoundaryVersion.Value} and requires copy-on-upgrade handling.");
            }

            return new(Dimension, declared, this, VersionCompatibilityOutcome.BackwardCompatible,
                $"{Dimension} {declared} is backward-compatible with current v{CurrentVersion}.");
        }

        if (declared.Version > CurrentVersion)
        {
            return new(Dimension, declared, this, VersionCompatibilityOutcome.ForwardCompatibleAdditive,
                $"{Dimension} {declared} is newer than writer default v{CurrentVersion} within supported reader range v{MaxSupportedVersion}.");
        }

        return new(Dimension, declared, this, VersionCompatibilityOutcome.ExactMatch,
            $"{Dimension} {declared} matches current v{CurrentVersion}.");
    }
}

/// <summary>Compatibility result for one independent dimension.</summary>
public sealed record ProjectDimensionCompatibility(
    ProjectVersionDimension Dimension,
    ProjectLayerVersion? DeclaredVersion,
    ProjectDimensionSupport SupportedRange,
    VersionCompatibilityOutcome Outcome,
    string DiagnosticMessage)
{
    public bool IsCompatible => Outcome is VersionCompatibilityOutcome.ExactMatch
        or VersionCompatibilityOutcome.BackwardCompatible
        or VersionCompatibilityOutcome.BackwardCompatibleRequiresUpgrade
        or VersionCompatibilityOutcome.ForwardCompatibleAdditive
        or VersionCompatibilityOutcome.AbsentOptional;

    public bool RequiresUpgrade => Outcome == VersionCompatibilityOutcome.BackwardCompatibleRequiresUpgrade;
    public bool IsForwardAdditive => Outcome == VersionCompatibilityOutcome.ForwardCompatibleAdditive;
}

/// <summary>Aggregate compatibility evaluation across all four independent project version dimensions.</summary>
public sealed record ProjectVersionCompatibilityReport
{
    public ProjectVersionEnvelope Envelope { get; }
    public ProjectDimensionCompatibility Package { get; }
    public ProjectDimensionCompatibility AnimationDocument { get; }
    public ProjectDimensionCompatibility SceneLayout { get; }
    public ProjectDimensionCompatibility EditorLayout { get; }
    public IReadOnlyList<ProjectDimensionCompatibility> Dimensions { get; }
    public IReadOnlyList<ProjectDimensionCompatibility> IncompatibleDimensions { get; }

    public bool IsCompatible => IncompatibleDimensions.Count == 0;
    public bool RequiresUpgrade => Dimensions.Any(d => d.RequiresUpgrade);
    public bool HasForwardAdditiveDimensions => Dimensions.Any(d => d.IsForwardAdditive);

    internal ProjectVersionCompatibilityReport(ProjectVersionEnvelope envelope,
        ProjectDimensionCompatibility package, ProjectDimensionCompatibility animationDocument,
        ProjectDimensionCompatibility sceneLayout, ProjectDimensionCompatibility editorLayout)
    {
        Envelope = envelope;
        Package = package;
        AnimationDocument = animationDocument;
        SceneLayout = sceneLayout;
        EditorLayout = editorLayout;
        var all = new[] { package, animationDocument, sceneLayout, editorLayout };
        Dimensions = Array.AsReadOnly(all);
        IncompatibleDimensions = Array.AsReadOnly(all.Where(d => !d.IsCompatible).ToArray());
    }

    public ProjectDimensionCompatibility GetDimension(ProjectVersionDimension dimension) => dimension switch
    {
        ProjectVersionDimension.Package => Package,
        ProjectVersionDimension.AnimationDocument => AnimationDocument,
        ProjectVersionDimension.SceneLayout => SceneLayout,
        ProjectVersionDimension.EditorLayout => EditorLayout,
        _ => throw new ArgumentOutOfRangeException(nameof(dimension), dimension, "Unknown project version dimension."),
    };

    /// <summary>Throws <see cref="ProjectVersionIncompatibleException"/> when any dimension is incompatible.</summary>
    public void ThrowIfIncompatible()
    {
        if (!IsCompatible) throw new ProjectVersionIncompatibleException(this);
    }
}

/// <summary>Thrown when one or more independent dimensions of a <see cref="ProjectVersionEnvelope"/> fail compatibility validation.</summary>
public sealed class ProjectVersionIncompatibleException : NotSupportedException
{
    public ProjectVersionCompatibilityReport Report { get; }

    public ProjectVersionIncompatibleException(ProjectVersionCompatibilityReport report)
        : base(BuildMessage(report))
        => Report = report;

    private static string BuildMessage(ProjectVersionCompatibilityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.IsCompatible)
            throw new ArgumentException("Report has no incompatible dimensions.", nameof(report));
        return "Incompatible project version envelope: " +
            string.Join(" ", report.IncompatibleDimensions.Select(d => d.DiagnosticMessage));
    }
}

/// <summary>Independent per-dimension forward/backward compatibility matrix for project envelopes.
/// Belongs to the MDA project management and asset safety subdomain (non-SDK contract; not part of the single-character 1.0.0 SDK stability guarantee, scheduled for gradual extraction from Yukiori.Application under 3E).</summary>
public sealed class ProjectVersionCompatibilityMatrix
{
    public ProjectDimensionSupport Package { get; }
    public ProjectDimensionSupport AnimationDocument { get; }
    public ProjectDimensionSupport SceneLayout { get; }
    public ProjectDimensionSupport EditorLayout { get; }

    /// <summary>Default compatibility matrix for native PMA/PMC project packages.</summary>
    public static ProjectVersionCompatibilityMatrix CurrentPmaPackage { get; } = new(
        package: new(ProjectVersionDimension.Package,
            minSupportedVersion: 1,
            currentVersion: ProjectVersionEnvelope.CurrentPackageVersion,
            maxSupportedVersion: ProjectVersionEnvelope.CurrentPackageVersion,
            required: true,
            allowForwardAdditive: false),
        animationDocument: new(ProjectVersionDimension.AnimationDocument,
            minSupportedVersion: ProjectVersionEnvelope.MinAnimationDocumentVersion,
            currentVersion: ProjectVersionEnvelope.CurrentAnimationDocumentVersion,
            maxSupportedVersion: ProjectVersionEnvelope.CurrentAnimationDocumentVersion,
            required: true,
            allowForwardAdditive: false,
            legacyUpgradeBoundaryVersion: ProjectVersionEnvelope.CurrentAnimationDocumentVersion),
        sceneLayout: new(ProjectVersionDimension.SceneLayout,
            minSupportedVersion: ProjectVersionEnvelope.MinSceneLayoutVersion,
            currentVersion: ProjectVersionEnvelope.CurrentSceneLayoutVersion,
            maxSupportedVersion: ProjectVersionEnvelope.CurrentSceneLayoutVersion,
            required: true,
            allowForwardAdditive: false),
        editorLayout: new(ProjectVersionDimension.EditorLayout,
            minSupportedVersion: ProjectVersionEnvelope.MinEditorLayoutVersion,
            currentVersion: ProjectVersionEnvelope.CurrentEditorLayoutVersion,
            maxSupportedVersion: ProjectVersionEnvelope.CurrentEditorLayoutVersion,
            required: false,
            allowForwardAdditive: true));

    /// <summary>Default compatibility matrix for standalone static scene layout documents.</summary>
    public static ProjectVersionCompatibilityMatrix CurrentStaticScene { get; } = new(
        package: new(ProjectVersionDimension.Package,
            minSupportedVersion: 1,
            currentVersion: ProjectVersionEnvelope.CurrentPackageVersion,
            maxSupportedVersion: ProjectVersionEnvelope.CurrentPackageVersion,
            required: false,
            allowForwardAdditive: false),
        animationDocument: new(ProjectVersionDimension.AnimationDocument,
            minSupportedVersion: ProjectVersionEnvelope.MinAnimationDocumentVersion,
            currentVersion: ProjectVersionEnvelope.CurrentAnimationDocumentVersion,
            maxSupportedVersion: ProjectVersionEnvelope.CurrentAnimationDocumentVersion,
            required: false,
            allowForwardAdditive: false,
            legacyUpgradeBoundaryVersion: ProjectVersionEnvelope.CurrentAnimationDocumentVersion),
        sceneLayout: new(ProjectVersionDimension.SceneLayout,
            minSupportedVersion: ProjectVersionEnvelope.MinSceneLayoutVersion,
            currentVersion: ProjectVersionEnvelope.CurrentSceneLayoutVersion,
            maxSupportedVersion: ProjectVersionEnvelope.CurrentSceneLayoutVersion,
            required: true,
            allowForwardAdditive: false),
        editorLayout: new(ProjectVersionDimension.EditorLayout,
            minSupportedVersion: ProjectVersionEnvelope.MinEditorLayoutVersion,
            currentVersion: ProjectVersionEnvelope.CurrentEditorLayoutVersion,
            maxSupportedVersion: ProjectVersionEnvelope.CurrentEditorLayoutVersion,
            required: false,
            allowForwardAdditive: true));

    public ProjectVersionCompatibilityMatrix(ProjectDimensionSupport package,
        ProjectDimensionSupport animationDocument, ProjectDimensionSupport sceneLayout,
        ProjectDimensionSupport editorLayout)
    {
        Package = ValidateDimension(package, ProjectVersionDimension.Package, nameof(package));
        AnimationDocument = ValidateDimension(animationDocument, ProjectVersionDimension.AnimationDocument, nameof(animationDocument));
        SceneLayout = ValidateDimension(sceneLayout, ProjectVersionDimension.SceneLayout, nameof(sceneLayout));
        EditorLayout = ValidateDimension(editorLayout, ProjectVersionDimension.EditorLayout, nameof(editorLayout));
    }

    public ProjectDimensionSupport GetSupport(ProjectVersionDimension dimension) => dimension switch
    {
        ProjectVersionDimension.Package => Package,
        ProjectVersionDimension.AnimationDocument => AnimationDocument,
        ProjectVersionDimension.SceneLayout => SceneLayout,
        ProjectVersionDimension.EditorLayout => EditorLayout,
        _ => throw new ArgumentOutOfRangeException(nameof(dimension), dimension, "Unknown project version dimension."),
    };

    /// <summary>Returns a copy of this matrix with one dimension's support rules replaced.</summary>
    public ProjectVersionCompatibilityMatrix WithDimension(ProjectDimensionSupport support)
    {
        ArgumentNullException.ThrowIfNull(support);
        return support.Dimension switch
        {
            ProjectVersionDimension.Package => new(support, AnimationDocument, SceneLayout, EditorLayout),
            ProjectVersionDimension.AnimationDocument => new(Package, support, SceneLayout, EditorLayout),
            ProjectVersionDimension.SceneLayout => new(Package, AnimationDocument, support, EditorLayout),
            ProjectVersionDimension.EditorLayout => new(Package, AnimationDocument, SceneLayout, support),
            _ => throw new ArgumentOutOfRangeException(nameof(support), support.Dimension, "Unknown project version dimension."),
        };
    }

    /// <summary>Evaluates every dimension in <paramref name="envelope"/> independently without cross-dimension coupling.</summary>
    public ProjectVersionCompatibilityReport Evaluate(ProjectVersionEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return new ProjectVersionCompatibilityReport(
            envelope,
            Package.Evaluate(envelope.PackageVersion),
            AnimationDocument.Evaluate(envelope.AnimationDocumentVersion),
            SceneLayout.Evaluate(envelope.SceneLayoutVersion),
            EditorLayout.Evaluate(envelope.EditorLayoutVersion));
    }

    private static ProjectDimensionSupport ValidateDimension(ProjectDimensionSupport support,
        ProjectVersionDimension expected, string paramName)
    {
        ArgumentNullException.ThrowIfNull(support, paramName);
        if (support.Dimension != expected)
            throw new ArgumentException($"Expected support rule for {expected}, got {support.Dimension}.", paramName);
        return support;
    }
}

/// <summary>Four-dimensional version envelope explicitly separating container package version,
/// animation document version, logical scene layout version, and optional editor UI layout version.
/// Belongs to the MDA project management and asset safety subdomain (non-SDK contract; not part of the single-character 1.0.0 SDK stability guarantee, scheduled for gradual extraction from Yukiori.Application under 3E).</summary>
public sealed record ProjectVersionEnvelope
{
    public const string ExtensionName = "org.mda.version-envelope";
    public const int MaxJsonBytes = 64 * 1024;
    public const int CurrentPackageVersion = PmaProjectStore.Version;
    public const int MinAnimationDocumentVersion = SceneAnimationProjectStore.Version;
    public const int CurrentAnimationDocumentVersion = SceneAnimationProjectStore.DefaultRigidBackendVersion;
    public const int MinSceneLayoutVersion = 1;
    public const int CurrentSceneLayoutVersion = (SceneProjectStore.PortableAutoGeneratedPhysicalStageVersion + 1) / 2;
    public const int MinEditorLayoutVersion = 1;
    public const int CurrentEditorLayoutVersion = 1;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    /// <summary>Outer package container version (PMA/PMC), or null for unpackaged standalone documents.</summary>
    public ProjectLayerVersion? PackageVersion { get; init; }

    /// <summary>Animation/timeline/physics/settings document schema version, or null for static-only scenes.</summary>
    public ProjectLayerVersion? AnimationDocumentVersion { get; init; }

    /// <summary>Logical scene layout schema version (decoupled from legacy external/portable odd-even parity).</summary>
    public ProjectLayerVersion? SceneLayoutVersion { get; init; }

    /// <summary>Editor window/panel layout schema version, or null when omitted in headless saves.</summary>
    public ProjectLayerVersion? EditorLayoutVersion { get; init; }

    /// <summary>True when at least one version dimension is populated.</summary>
    [JsonIgnore]
    public bool HasAnyVersion => PackageVersion is not null || AnimationDocumentVersion is not null
        || SceneLayoutVersion is not null || EditorLayoutVersion is not null;

    /// <summary>Creates the current native version envelope for a PMA/PMC package.</summary>
    public static ProjectVersionEnvelope CurrentPmaDefault(bool includeEditorLayout = false) => new()
    {
        PackageVersion = ProjectLayerVersion.Exact(CurrentPackageVersion),
        AnimationDocumentVersion = ProjectLayerVersion.Exact(CurrentAnimationDocumentVersion),
        SceneLayoutVersion = ProjectLayerVersion.Exact(CurrentSceneLayoutVersion),
        EditorLayoutVersion = includeEditorLayout ? ProjectLayerVersion.Exact(CurrentEditorLayoutVersion) : null,
    };

    /// <summary>Creates the current native version envelope for a standalone static scene layout document.</summary>
    public static ProjectVersionEnvelope CurrentStaticSceneDefault(bool includeEditorLayout = false) => new()
    {
        SceneLayoutVersion = ProjectLayerVersion.Exact(CurrentSceneLayoutVersion),
        EditorLayoutVersion = includeEditorLayout ? ProjectLayerVersion.Exact(CurrentEditorLayoutVersion) : null,
    };

    /// <summary>Builds an explicit four-dimensional envelope from legacy PMA/PMC manifest and static scene version numbers.</summary>
    public static ProjectVersionEnvelope FromLegacyManifest(int packageVersion, int minimumPackageReaderVersion,
        int animationDocumentVersion, int legacyStaticSceneVersion, ProjectLayerVersion? editorLayoutVersion = null)
    {
        int logicalSceneLayoutVersion = DecodeLegacyStaticSceneLayoutVersion(legacyStaticSceneVersion, out _);
        return new ProjectVersionEnvelope
        {
            PackageVersion = new ProjectLayerVersion(packageVersion, minimumPackageReaderVersion),
            AnimationDocumentVersion = ProjectLayerVersion.Exact(animationDocumentVersion),
            SceneLayoutVersion = ProjectLayerVersion.Exact(logicalSceneLayoutVersion),
            EditorLayoutVersion = editorLayoutVersion,
        };
    }

    /// <summary>Decodes <see cref="SceneProjectStore"/>'s legacy odd/even static scene version (1..20)
    /// into an independent logical scene layout schema version (1..10) and storage portability flag.</summary>
    public static int DecodeLegacyStaticSceneLayoutVersion(int legacyStaticSceneVersion, out bool isPortable)
    {
        if (legacyStaticSceneVersion < SceneProjectStore.Version)
        {
            throw new ArgumentOutOfRangeException(nameof(legacyStaticSceneVersion), legacyStaticSceneVersion,
                $"Legacy static scene version must be at least {SceneProjectStore.Version}.");
        }
        isPortable = (legacyStaticSceneVersion & 1) == 0;
        return (legacyStaticSceneVersion / 2) + (legacyStaticSceneVersion & 1);
    }

    /// <summary>Encodes a logical scene layout schema version and storage portability flag back into
    /// <see cref="SceneProjectStore"/>'s legacy odd/even static scene version number.</summary>
    public static int EncodeLegacyStaticSceneLayoutVersion(int sceneLayoutVersion, bool isPortable)
    {
        if (sceneLayoutVersion < MinSceneLayoutVersion)
        {
            throw new ArgumentOutOfRangeException(nameof(sceneLayoutVersion), sceneLayoutVersion,
                $"SceneLayoutVersion must be at least {MinSceneLayoutVersion}.");
        }
        return checked((sceneLayoutVersion - 1) * 2 + (isPortable ? 2 : 1));
    }

    public ProjectLayerVersion? GetVersion(ProjectVersionDimension dimension) => dimension switch
    {
        ProjectVersionDimension.Package => PackageVersion,
        ProjectVersionDimension.AnimationDocument => AnimationDocumentVersion,
        ProjectVersionDimension.SceneLayout => SceneLayoutVersion,
        ProjectVersionDimension.EditorLayout => EditorLayoutVersion,
        _ => throw new ArgumentOutOfRangeException(nameof(dimension), dimension, "Unknown project version dimension."),
    };

    /// <summary>Returns a copy of this envelope with only the specified dimension changed.</summary>
    public ProjectVersionEnvelope WithVersion(ProjectVersionDimension dimension, ProjectLayerVersion? version) => dimension switch
    {
        ProjectVersionDimension.Package => this with { PackageVersion = version },
        ProjectVersionDimension.AnimationDocument => this with { AnimationDocumentVersion = version },
        ProjectVersionDimension.SceneLayout => this with { SceneLayoutVersion = version },
        ProjectVersionDimension.EditorLayout => this with { EditorLayoutVersion = version },
        _ => throw new ArgumentOutOfRangeException(nameof(dimension), dimension, "Unknown project version dimension."),
    };

    /// <summary>Evaluates this envelope against <paramref name="matrix"/> (defaults to <see cref="ProjectVersionCompatibilityMatrix.CurrentPmaPackage"/>).</summary>
    public ProjectVersionCompatibilityReport Evaluate(ProjectVersionCompatibilityMatrix? matrix = null)
        => (matrix ?? ProjectVersionCompatibilityMatrix.CurrentPmaPackage).Evaluate(this);

    /// <summary>Serializes this envelope into canonical compact camelCase JSON.</summary>
    public string SerializeToJson()
    {
        if (!HasAnyVersion)
            throw new InvalidOperationException("ProjectVersionEnvelope must specify at least one version dimension before serialization.");
        string json = JsonSerializer.Serialize(ToDto(), JsonOptions);
        if (Utf8.GetByteCount(json) > MaxJsonBytes)
            throw new InvalidDataException("Serialized ProjectVersionEnvelope exceeds maximum supported size.");
        return json;
    }

    /// <summary>Serializes this envelope as a detached <see cref="JsonElement"/> suitable for manifest extensions.</summary>
    public JsonElement ToJsonElement()
    {
        using var document = JsonDocument.Parse(SerializeToJson());
        return document.RootElement.Clone();
    }

    /// <summary>Strictly parses and validates a <see cref="ProjectVersionEnvelope"/> from JSON text.</summary>
    public static ProjectVersionEnvelope DeserializeFromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (Utf8.GetByteCount(json) > MaxJsonBytes)
            throw new InvalidDataException("ProjectVersionEnvelope JSON exceeds maximum supported size.");

        EnvelopeDto? dto = JsonSerializer.Deserialize<EnvelopeDto>(json, JsonOptions);
        if (dto is null) throw new JsonException("ProjectVersionEnvelope must be a JSON object.");
        return FromDto(dto);
    }

    /// <summary>Strictly parses and validates a <see cref="ProjectVersionEnvelope"/> from a <see cref="JsonElement"/>.</summary>
    public static ProjectVersionEnvelope FromJsonElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("ProjectVersionEnvelope JSON element must be an object.");
        return DeserializeFromJson(element.GetRawText());
    }

    private EnvelopeDto ToDto() => new()
    {
        PackageVersion = LayerDto.From(PackageVersion),
        AnimationDocumentVersion = LayerDto.From(AnimationDocumentVersion),
        SceneLayoutVersion = LayerDto.From(SceneLayoutVersion),
        EditorLayoutVersion = LayerDto.From(EditorLayoutVersion),
    };

    private static ProjectVersionEnvelope FromDto(EnvelopeDto dto)
    {
        ProjectVersionEnvelope envelope;
        try
        {
            envelope = new ProjectVersionEnvelope
            {
                PackageVersion = dto.PackageVersion?.ToModel(),
                AnimationDocumentVersion = dto.AnimationDocumentVersion?.ToModel(),
                SceneLayoutVersion = dto.SceneLayoutVersion?.ToModel(),
                EditorLayoutVersion = dto.EditorLayoutVersion?.ToModel(),
            };
        }
        catch (ArgumentOutOfRangeException exception)
        {
            throw new InvalidDataException("ProjectVersionEnvelope contains an invalid version or minimumReaderVersion.", exception);
        }

        if (!envelope.HasAnyVersion)
            throw new InvalidDataException("ProjectVersionEnvelope must declare at least one version dimension.");
        return envelope;
    }

    private sealed class EnvelopeDto
    {
        public LayerDto? PackageVersion { get; init; }
        public LayerDto? AnimationDocumentVersion { get; init; }
        public LayerDto? SceneLayoutVersion { get; init; }
        public LayerDto? EditorLayoutVersion { get; init; }
    }

    private sealed class LayerDto
    {
        public required int Version { get; init; }
        public required int MinimumReaderVersion { get; init; }

        public static LayerDto? From(ProjectLayerVersion? model)
            => model is null ? null : new LayerDto { Version = model.Version, MinimumReaderVersion = model.MinimumReaderVersion };

        public ProjectLayerVersion ToModel() => new(Version, MinimumReaderVersion);
    }
}
