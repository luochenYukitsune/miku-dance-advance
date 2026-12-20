// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Text.Json;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Mcp;

/// <summary>
/// Semantic version (major.minor.patch) identifying a registered MCP tool contract.
/// </summary>
public readonly record struct McpToolVersion : IComparable<McpToolVersion>
{
    public static McpToolVersion V1 { get; } = new(1, 0, 0);

    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }

    public McpToolVersion(int major, int minor, int patch = 0)
    {
        if (major < 1)
            throw new ArgumentOutOfRangeException(nameof(major), major, "Major tool version must be at least 1.");
        if (minor < 0)
            throw new ArgumentOutOfRangeException(nameof(minor), minor, "Minor tool version cannot be negative.");
        if (patch < 0)
            throw new ArgumentOutOfRangeException(nameof(patch), patch, "Patch tool version cannot be negative.");

        Major = major;
        Minor = minor;
        Patch = patch;
    }

    public string WireFormat => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

    public int CompareTo(McpToolVersion other)
    {
        int cmp = Major.CompareTo(other.Major);
        if (cmp != 0)
            return cmp;
        cmp = Minor.CompareTo(other.Minor);
        return cmp != 0 ? cmp : Patch.CompareTo(other.Patch);
    }

    public static bool TryParse(string? value, out McpToolVersion version)
    {
        version = default;
        if (string.IsNullOrEmpty(value))
            return false;

        int firstDot = value.IndexOf('.');
        if (firstDot <= 0 || firstDot >= value.Length - 1)
            return false;

        int secondDot = value.IndexOf('.', firstDot + 1);
        if (secondDot <= firstDot + 1 || secondDot >= value.Length - 1)
            return false;

        if (value.IndexOf('.', secondDot + 1) >= 0)
            return false;

        ReadOnlySpan<char> majorSpan = value.AsSpan(0, firstDot);
        ReadOnlySpan<char> minorSpan = value.AsSpan(firstDot + 1, secondDot - firstDot - 1);
        ReadOnlySpan<char> patchSpan = value.AsSpan(secondDot + 1);

        if (!IsStrictAsciiDigits(majorSpan) || !IsStrictAsciiDigits(minorSpan) || !IsStrictAsciiDigits(patchSpan))
            return false;

        if (!int.TryParse(majorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int major) ||
            !int.TryParse(minorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int minor) ||
            !int.TryParse(patchSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int patch) ||
            major < 1 || minor < 0 || patch < 0)
        {
            return false;
        }

        version = new McpToolVersion(major, minor, patch);
        return true;
    }

    public static McpToolVersion Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!TryParse(value, out McpToolVersion parsed))
            throw new FormatException($"Invalid MCP tool version '{value}'. Expected '<major>.<minor>.<patch>'.");
        return parsed;
    }

    public override string ToString() => WireFormat;

    private static bool IsStrictAsciiDigits(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
            return false;
        if (span.Length > 1 && span[0] == '0')
            return false;

        foreach (char c in span)
        {
            if (c is < '0' or > '9')
                return false;
        }

        return true;
    }
}

/// <summary>
/// Immutable versioned MCP tool contract declaring command mapping, input JSON schema, risk level,
/// confirmation requirement, and minimal <see cref="CommandScopeSet"/> required for execution and safe replay.
/// </summary>
public sealed class McpToolDescriptor
{
    public const int MaxToolNameLength = 128;
    public const string DefaultObjectInputSchemaJson = "{\"type\":\"object\",\"additionalProperties\":true}";

    public string Name { get; }
    public McpToolVersion Version { get; }
    public string Description { get; }
    public string CommandName { get; }
    public McpToolRiskLevel RiskLevel { get; }
    public bool RequiresConfirmation { get; }
    public bool IsSensitive => RiskLevel == McpToolRiskLevel.Sensitive || RequiresConfirmation;
    public CommandScopeSet RequiredScopes { get; }
    public string InputSchemaJson { get; }
    public bool MutatesState { get; }
    public bool SupportsIdempotency { get; }

    public McpToolDescriptor(
        string name,
        McpToolVersion version,
        string description,
        CommandScopeSet requiredScopes,
        McpToolRiskLevel riskLevel,
        string? inputSchemaJson = null,
        string? commandName = null,
        bool requiresConfirmation = false,
        bool? mutatesState = null,
        bool supportsIdempotency = true)
    {
        ValidateToolName(name, nameof(name));
        if (version.Major < 1)
            throw new ArgumentOutOfRangeException(nameof(version), version, "Tool version must have Major >= 1.");
        if (string.IsNullOrWhiteSpace(description))
            throw new ArgumentException("Tool description must not be blank.", nameof(description));
        ArgumentNullException.ThrowIfNull(requiredScopes);
        if (!Enum.IsDefined(riskLevel))
            throw new ArgumentOutOfRangeException(nameof(riskLevel), riskLevel, "Invalid tool risk level.");

        string effectiveCommandName = string.IsNullOrWhiteSpace(commandName) ? name : commandName.Trim();
        string rawSchema = string.IsNullOrWhiteSpace(inputSchemaJson) ? DefaultObjectInputSchemaJson : inputSchemaJson;

        if (!CanonicalJsonHasher.TryCanonicalizeAndHash(rawSchema, out CanonicalJsonDigest schemaDigest, out CommandError? schemaError))
            throw new ArgumentException($"Invalid input schema JSON for tool '{name}': {schemaError}", nameof(inputSchemaJson));

        ValidateSchemaObject(schemaDigest.CanonicalJson, name);

        Name = name;
        Version = version;
        Description = description.Trim();
        CommandName = effectiveCommandName;
        RiskLevel = riskLevel;
        RequiresConfirmation = requiresConfirmation || riskLevel == McpToolRiskLevel.Sensitive;
        RequiredScopes = requiredScopes;
        InputSchemaJson = schemaDigest.CanonicalJson;
        MutatesState = mutatesState ?? (riskLevel != McpToolRiskLevel.ReadOnly);
        SupportsIdempotency = supportsIdempotency;
    }

    /// <summary>
    /// Validates a canonical JSON object arguments payload against the tool's declared JSON Schema subset
    /// (<c>type</c>, <c>required</c>, <c>properties</c>, <c>additionalProperties</c>, <c>enum</c>,
    /// <c>minLength</c>/<c>maxLength</c>, <c>minimum</c>/<c>maximum</c>).
    /// </summary>
    public bool TryValidateArguments(string canonicalArgumentsJson, out McpError? error)
    {
        ArgumentNullException.ThrowIfNull(canonicalArgumentsJson);

        JsonDocument argsDoc;
        try
        {
            argsDoc = JsonDocument.Parse(canonicalArgumentsJson);
        }
        catch (JsonException ex)
        {
            error = new McpError(McpErrorCode.InvalidParams, $"Arguments for tool '{Name}' are not valid JSON: {ex.Message}");
            return false;
        }

        using (argsDoc)
        {
            if (argsDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = new McpError(McpErrorCode.InvalidParams, $"Tool '{Name}' arguments must be a JSON object.");
                return false;
            }

            using JsonDocument schemaDoc = JsonDocument.Parse(InputSchemaJson);
            if (!TryValidateObjectAgainstSchema(argsDoc.RootElement, schemaDoc.RootElement, "$", out string? reason))
            {
                error = new McpError(McpErrorCode.InvalidParams, $"Arguments for tool '{Name}' failed schema validation: {reason}");
                return false;
            }

            error = null;
            return true;
        }
    }

    private static void ValidateToolName(string name, string paramName)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Tool name must not be empty or whitespace.", paramName);
        if (name.Length > MaxToolNameLength)
            throw new ArgumentException($"Tool name '{name}' exceeds maximum length of {MaxToolNameLength}.", paramName);

        foreach (char c in name)
        {
            bool allowed = c is (>= 'a' and <= 'z')
                or (>= 'A' and <= 'Z')
                or (>= '0' and <= '9')
                or '.' or '_' or '-' or '/';
            if (!allowed)
                throw new ArgumentException($"Tool name '{name}' contains unsupported character '{c}'.", paramName);
        }
    }

    private static void ValidateSchemaObject(string canonicalSchemaJson, string toolName)
    {
        using JsonDocument doc = JsonDocument.Parse(canonicalSchemaJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"Input schema for tool '{toolName}' must be a JSON object.", nameof(canonicalSchemaJson));

        if (doc.RootElement.TryGetProperty("type", out JsonElement typeElement))
        {
            if (typeElement.ValueKind != JsonValueKind.String ||
                !string.Equals(typeElement.GetString(), "object", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Input schema root type for tool '{toolName}' must be 'object'.", nameof(canonicalSchemaJson));
            }
        }
    }

    private static bool TryValidateObjectAgainstSchema(
        JsonElement value,
        JsonElement schema,
        string path,
        out string? reason)
    {
        if (schema.TryGetProperty("required", out JsonElement requiredEl) && requiredEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement reqItem in requiredEl.EnumerateArray())
            {
                if (reqItem.ValueKind != JsonValueKind.String)
                    continue;
                string reqName = reqItem.GetString()!;
                if (!value.TryGetProperty(reqName, out _))
                {
                    reason = $"Missing required property '{path}.{reqName}'.";
                    return false;
                }
            }
        }

        bool hasProperties = schema.TryGetProperty("properties", out JsonElement propsEl) &&
                             propsEl.ValueKind == JsonValueKind.Object;
        bool disallowAdditional = schema.TryGetProperty("additionalProperties", out JsonElement addlEl) &&
                                  addlEl.ValueKind == JsonValueKind.False;

        foreach (JsonProperty prop in value.EnumerateObject())
        {
            if (hasProperties && propsEl.TryGetProperty(prop.Name, out JsonElement propSchema) &&
                propSchema.ValueKind == JsonValueKind.Object)
            {
                if (!TryValidateValueAgainstSchema(prop.Value, propSchema, $"{path}.{prop.Name}", out reason))
                    return false;
            }
            else if (disallowAdditional)
            {
                reason = $"Unexpected property '{path}.{prop.Name}' is not allowed by schema.";
                return false;
            }
        }

        reason = null;
        return true;
    }

    private static bool TryValidateValueAgainstSchema(
        JsonElement value,
        JsonElement schema,
        string path,
        out string? reason)
    {
        if (schema.TryGetProperty("type", out JsonElement typeEl) && typeEl.ValueKind == JsonValueKind.String)
        {
            string expectedType = typeEl.GetString()!;
            if (!MatchesJsonSchemaType(value, expectedType))
            {
                reason = $"Property '{path}' expected type '{expectedType}' but got '{value.ValueKind}'.";
                return false;
            }
        }

        if (schema.TryGetProperty("enum", out JsonElement enumEl) && enumEl.ValueKind == JsonValueKind.Array)
        {
            bool matched = false;
            foreach (JsonElement candidate in enumEl.EnumerateArray())
            {
                if (JsonElementsEqual(candidate, value))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                reason = $"Property '{path}' value is not in the allowed enum set.";
                return false;
            }
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            string str = value.GetString()!;
            if (schema.TryGetProperty("minLength", out JsonElement minLenEl) &&
                minLenEl.TryGetInt32(out int minLen) &&
                str.Length < minLen)
            {
                reason = $"Property '{path}' length ({str.Length}) is shorter than minLength ({minLen}).";
                return false;
            }

            if (schema.TryGetProperty("maxLength", out JsonElement maxLenEl) &&
                maxLenEl.TryGetInt32(out int maxLen) &&
                str.Length > maxLen)
            {
                reason = $"Property '{path}' length ({str.Length}) exceeds maxLength ({maxLen}).";
                return false;
            }
        }
        else if (value.ValueKind == JsonValueKind.Number)
        {
            if (!TryValidateNumberBounds(value, schema, path, out reason))
                return false;
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            return TryValidateObjectAgainstSchema(value, schema, path, out reason);
        }

        reason = null;
        return true;
    }

    private static bool TryValidateNumberBounds(
        JsonElement value,
        JsonElement schema,
        string path,
        out string? reason)
    {
        bool hasMin = schema.TryGetProperty("minimum", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Number;
        bool hasMax = schema.TryGetProperty("maximum", out JsonElement maxEl) && maxEl.ValueKind == JsonValueKind.Number;
        if (!hasMin && !hasMax)
        {
            reason = null;
            return true;
        }

        if (hasMin)
        {
            if (!TryCompareJsonNumbers(value, minEl, out int minCmp))
            {
                reason = $"Property '{path}' value ({value.GetRawText()}) is outside the representable finite numeric range.";
                return false;
            }

            if (minCmp < 0)
            {
                reason = $"Property '{path}' value ({value.GetRawText()}) is less than minimum ({minEl.GetRawText()}).";
                return false;
            }
        }

        if (hasMax)
        {
            if (!TryCompareJsonNumbers(value, maxEl, out int maxCmp))
            {
                reason = $"Property '{path}' value ({value.GetRawText()}) is outside the representable finite numeric range.";
                return false;
            }

            if (maxCmp > 0)
            {
                reason = $"Property '{path}' value ({value.GetRawText()}) exceeds maximum ({maxEl.GetRawText()}).";
                return false;
            }
        }

        reason = null;
        return true;
    }

    private static bool TryCompareJsonNumbers(JsonElement left, JsonElement right, out int comparison)
    {
        if (left.TryGetDecimal(out decimal leftDec) && right.TryGetDecimal(out decimal rightDec))
        {
            if (leftDec != rightDec)
            {
                comparison = leftDec.CompareTo(rightDec);
                return true;
            }

            // Guard against sub-decimal tiny non-zero values (e.g. -1e-30 vs 0) rounding to 0m.
            if (leftDec == 0m &&
                left.TryGetDouble(out double leftZeroDouble) &&
                right.TryGetDouble(out double rightZeroDouble) &&
                double.IsFinite(leftZeroDouble) &&
                double.IsFinite(rightZeroDouble))
            {
                comparison = leftZeroDouble.CompareTo(rightZeroDouble);
                return true;
            }

            comparison = 0;
            return true;
        }

        if (left.TryGetDouble(out double leftDouble) &&
            right.TryGetDouble(out double rightDouble) &&
            double.IsFinite(leftDouble) &&
            double.IsFinite(rightDouble))
        {
            comparison = leftDouble.CompareTo(rightDouble);
            return true;
        }

        comparison = 0;
        return false;
    }

    private static bool JsonElementsEqual(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
            return false;

        switch (left.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return true;

            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);

            case JsonValueKind.Number:
                return TryCompareJsonNumbers(left, right, out int cmp)
                    ? cmp == 0
                    : string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);

            case JsonValueKind.Array:
            {
                int count = left.GetArrayLength();
                if (count != right.GetArrayLength())
                    return false;

                for (int i = 0; i < count; i++)
                {
                    if (!JsonElementsEqual(left[i], right[i]))
                        return false;
                }

                return true;
            }

            case JsonValueKind.Object:
            {
                int leftCount = 0;
                foreach (JsonProperty prop in left.EnumerateObject())
                {
                    leftCount++;
                    if (!right.TryGetProperty(prop.Name, out JsonElement rightVal) ||
                        !JsonElementsEqual(prop.Value, rightVal))
                    {
                        return false;
                    }
                }

                int rightCount = 0;
                foreach (JsonProperty _ in right.EnumerateObject())
                    rightCount++;

                return leftCount == rightCount;
            }

            default:
                return string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);
        }
    }

    private static bool MatchesJsonSchemaType(JsonElement value, string expectedType) =>
        expectedType switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && IsExactInteger(value),
            _ => true
        };

    private static bool IsExactInteger(JsonElement value)
    {
        if (value.TryGetInt64(out _))
            return true;

        if (value.TryGetDecimal(out decimal dec))
            return decimal.Truncate(dec) == dec;

        return false;
    }
}

/// <summary>
/// Thread-safe versioned registry of MCP tools supporting atomic batch registration (with full rollback
/// on partial registration failure) and idempotent unregistration.
/// </summary>
public sealed class McpToolCatalog
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, McpToolDescriptor> _tools = new(StringComparer.Ordinal);
    private long _catalogVersion;

    public long CatalogVersion
    {
        get
        {
            lock (_gate)
            {
                return _catalogVersion;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _tools.Count;
            }
        }
    }

    public void Register(McpToolDescriptor tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (!TryRegister(tool, out McpError? error))
            throw new InvalidOperationException(error!.Message);
    }

    public bool TryRegister(McpToolDescriptor tool, out McpError? error)
    {
        ArgumentNullException.ThrowIfNull(tool);

        lock (_gate)
        {
            if (_tools.ContainsKey(tool.Name))
            {
                error = new McpError(McpErrorCode.InvalidParams, $"Tool '{tool.Name}' is already registered.");
                return false;
            }

            _tools.Add(tool.Name, tool);
            _catalogVersion++;
            error = null;
            return true;
        }
    }

    /// <summary>
    /// Atomically registers a batch of tools. If any item is null, duplicated within the batch, or collides
    /// with an existing tool, no tools are added and <see cref="CatalogVersion"/> remains unchanged.
    /// </summary>
    public bool TryRegisterBatch(IEnumerable<McpToolDescriptor> tools, out McpError? error)
    {
        ArgumentNullException.ThrowIfNull(tools);

        var staged = new List<McpToolDescriptor>();
        var batchNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (McpToolDescriptor tool in tools)
        {
            if (tool is null)
            {
                error = new McpError(McpErrorCode.InvalidParams, "Tool batch contains a null descriptor.");
                return false;
            }

            if (!batchNames.Add(tool.Name))
            {
                error = new McpError(McpErrorCode.InvalidParams, $"Tool batch contains duplicate tool name '{tool.Name}'.");
                return false;
            }

            staged.Add(tool);
        }

        if (staged.Count == 0)
        {
            error = null;
            return true;
        }

        lock (_gate)
        {
            foreach (McpToolDescriptor tool in staged)
            {
                if (_tools.ContainsKey(tool.Name))
                {
                    error = new McpError(
                        McpErrorCode.InvalidParams,
                        $"Batch registration rolled back because tool '{tool.Name}' is already registered.");
                    return false;
                }
            }

            foreach (McpToolDescriptor tool in staged)
                _tools.Add(tool.Name, tool);

            _catalogVersion++;
            error = null;
            return true;
        }
    }

    /// <summary>
    /// Idempotently removes a registered tool by name. Repeated calls for the same name return false safely.
    /// </summary>
    public bool Unregister(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return false;

        lock (_gate)
        {
            if (!_tools.Remove(toolName))
                return false;

            _catalogVersion++;
            return true;
        }
    }

    public bool TryGet(string toolName, out McpToolDescriptor? tool)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            tool = null;
            return false;
        }

        lock (_gate)
        {
            return _tools.TryGetValue(toolName, out tool);
        }
    }

    public IReadOnlyList<McpToolDescriptor> ListAll()
    {
        lock (_gate)
        {
            return BuildSortedSnapshotLocked(policy: null);
        }
    }

    public IReadOnlyList<McpToolDescriptor> ListVisible(McpAuthorizationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        lock (_gate)
        {
            return BuildSortedSnapshotLocked(policy);
        }
    }

    private IReadOnlyList<McpToolDescriptor> BuildSortedSnapshotLocked(McpAuthorizationPolicy? policy)
    {
        if (_tools.Count == 0)
            return Array.Empty<McpToolDescriptor>();

        var result = new List<McpToolDescriptor>(_tools.Count);
        foreach (McpToolDescriptor tool in _tools.Values)
        {
            if (policy is null || policy.Evaluate(tool).Kind != McpAuthorizationDecisionKind.Denied)
                result.Add(tool);
        }

        result.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
        return result.AsReadOnly();
    }
}
