// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;

namespace Yukiori.Formats;

/// <summary>An EMM could not be safely decoded, exceeded a caller budget, or failed final structural validation.</summary>
public sealed class EmmFormatException : FormatException
{
    public EmmFormatException(string message, IEnumerable<EmmDiagnostic> diagnostics, Exception? innerException = null)
        : base(message, innerException) => Diagnostics = Array.AsReadOnly(diagnostics.ToArray());

    public ReadOnlyCollection<EmmDiagnostic> Diagnostics { get; }
}
