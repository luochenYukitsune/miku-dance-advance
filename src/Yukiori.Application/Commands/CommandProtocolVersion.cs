// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;

namespace Yukiori.Application.Commands;

/// <summary>
/// Semantic protocol version for cross-language command envelopes and receipts.
/// </summary>
public readonly record struct CommandProtocolVersion : IComparable<CommandProtocolVersion>
{
    /// <summary>Wire-format representation of protocol version 1.0.</summary>
    public const string V1WireFormat = "1.0";

    /// <summary>Current supported protocol version (1.0).</summary>
    public static CommandProtocolVersion V1 { get; } = new(1, 0);

    public int Major { get; }
    public int Minor { get; }

    public CommandProtocolVersion(int major, int minor)
    {
        if (major < 1)
            throw new ArgumentOutOfRangeException(nameof(major), major, "Major protocol version must be at least 1.");
        if (minor < 0)
            throw new ArgumentOutOfRangeException(nameof(minor), minor, "Minor protocol version cannot be negative.");

        Major = major;
        Minor = minor;
    }

    /// <summary>Canonical wire string formatted as "{Major}.{Minor}".</summary>
    public string WireFormat => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}");

    /// <summary>Returns true when this runtime can process the version.</summary>
    public bool IsSupported => Major == V1.Major && Minor <= V1.Minor;

    /// <summary>Returns true when two versions share the same major protocol lineage.</summary>
    public bool IsCompatibleWith(CommandProtocolVersion other) => Major == other.Major;

    public int CompareTo(CommandProtocolVersion other)
    {
        int majorComparison = Major.CompareTo(other.Major);
        return majorComparison != 0 ? majorComparison : Minor.CompareTo(other.Minor);
    }

    public static bool TryParse(string? value, out CommandProtocolVersion version)
    {
        version = default;
        if (string.IsNullOrEmpty(value))
            return false;

        int dotIndex = value.IndexOf('.');
        if (dotIndex <= 0 || dotIndex >= value.Length - 1 || value.IndexOf('.', dotIndex + 1) >= 0)
            return false;

        ReadOnlySpan<char> majorSpan = value.AsSpan(0, dotIndex);
        ReadOnlySpan<char> minorSpan = value.AsSpan(dotIndex + 1);
        if (!IsStrictAsciiDigits(majorSpan) || !IsStrictAsciiDigits(minorSpan))
            return false;

        if (!int.TryParse(majorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int major) ||
            !int.TryParse(minorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int minor) ||
            major < 1 || minor < 0)
        {
            return false;
        }

        version = new CommandProtocolVersion(major, minor);
        return true;
    }

    public static CommandProtocolVersion Parse(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!TryParse(value, out CommandProtocolVersion version))
            throw new FormatException($"Invalid command protocol version '{value}'. Expected '<major>.<minor>'.");
        return version;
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
