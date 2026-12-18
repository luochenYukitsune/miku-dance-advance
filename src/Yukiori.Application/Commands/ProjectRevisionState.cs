// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.Commands;

/// <summary>
/// Monotonic document-scoped revision tuple.
/// </summary>
public readonly record struct ProjectRevision
{
    public string DocumentId { get; }
    public long Revision { get; }

    public ProjectRevision(string documentId, long revision)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            throw new ArgumentException("DocumentId must not be empty or whitespace.", nameof(documentId));
        if (revision < 0)
            throw new ArgumentOutOfRangeException(nameof(revision), revision, "Revision cannot be negative.");

        DocumentId = documentId;
        Revision = revision;
    }

    public override string ToString() => $"{DocumentId}@{Revision}";
}

/// <summary>
/// Kind of state transition recorded by <see cref="ProjectRevisionState"/>.
/// Apply, Undo, and Redo all advance the document revision monotonically.
/// </summary>
public enum RevisionMutationKind
{
    Apply = 0,
    Undo = 1,
    Redo = 2,
    SwitchDocument = 3
}

/// <summary>
/// Outcome produced by <see cref="LateResponseGuard"/> when evaluating an incoming revision update.
/// </summary>
public enum LateResponseDecision
{
    Accepted = 0,
    RejectedStaleRevision = 1,
    RejectedDuplicateRevision = 2,
    RejectedDocumentMismatch = 3
}

/// <summary>
/// Thread-safe monotonic (DocumentId, Revision) tracker where Apply, Undo, and Redo
/// strictly increment the revision and never step backwards within a document.
/// </summary>
public sealed class ProjectRevisionState
{
    private readonly Lock _gate = new();
    private ProjectRevision _current;
    private RevisionMutationKind _lastMutationKind;

    public ProjectRevisionState(string documentId, long initialRevision = 0)
    {
        _current = new ProjectRevision(documentId, initialRevision);
        _lastMutationKind = RevisionMutationKind.SwitchDocument;
    }

    public ProjectRevision Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public string DocumentId => Current.DocumentId;
    public long Revision => Current.Revision;

    public RevisionMutationKind LastMutationKind
    {
        get
        {
            lock (_gate)
            {
                return _lastMutationKind;
            }
        }
    }

    public ProjectRevision Advance(RevisionMutationKind kind = RevisionMutationKind.Apply)
    {
        if (kind == RevisionMutationKind.SwitchDocument)
            throw new ArgumentException("Use SwitchDocument to transition to a new document.", nameof(kind));

        lock (_gate)
        {
            long nextRevision = checked(_current.Revision + 1);
            _current = new ProjectRevision(_current.DocumentId, nextRevision);
            _lastMutationKind = kind;
            return _current;
        }
    }

    public ProjectRevision AdvanceUndo() => Advance(RevisionMutationKind.Undo);

    public ProjectRevision AdvanceRedo() => Advance(RevisionMutationKind.Redo);

    public ProjectRevision SwitchDocument(string newDocumentId, long initialRevision = 0)
    {
        var next = new ProjectRevision(newDocumentId, initialRevision);
        lock (_gate)
        {
            if (string.Equals(_current.DocumentId, next.DocumentId, StringComparison.Ordinal))
                throw new ArgumentException("SwitchDocument requires a distinct DocumentId so revisions cannot regress.", nameof(newDocumentId));

            _current = next;
            _lastMutationKind = RevisionMutationKind.SwitchDocument;
            return _current;
        }
    }

    public bool MatchesExpected(string? expectedDocumentId, long? expectedRevision)
    {
        lock (_gate)
        {
            return MatchesExpectedLocked(expectedDocumentId, expectedRevision);
        }
    }

    public bool TryAdvanceIfExpected(
        string? expectedDocumentId,
        long? expectedRevision,
        RevisionMutationKind kind,
        out ProjectRevision updatedRevision)
    {
        if (kind == RevisionMutationKind.SwitchDocument)
            throw new ArgumentException("Use SwitchDocument to transition to a new document.", nameof(kind));

        lock (_gate)
        {
            if (!MatchesExpectedLocked(expectedDocumentId, expectedRevision))
            {
                updatedRevision = _current;
                return false;
            }

            long nextRevision = checked(_current.Revision + 1);
            _current = new ProjectRevision(_current.DocumentId, nextRevision);
            _lastMutationKind = kind;
            updatedRevision = _current;
            return true;
        }
    }

    private bool MatchesExpectedLocked(string? expectedDocumentId, long? expectedRevision)
    {
        if (expectedDocumentId is not null &&
            !string.Equals(_current.DocumentId, expectedDocumentId, StringComparison.Ordinal))
        {
            return false;
        }

        if (expectedRevision.HasValue && _current.Revision != expectedRevision.Value)
            return false;

        return true;
    }
}

/// <summary>
/// Thread-safe guard that prevents late, duplicate, or cross-document responses
/// from overwriting newer projected state.
/// </summary>
public sealed class LateResponseGuard
{
    private readonly Lock _gate = new();
    private ProjectRevision? _lastApplied;

    public LateResponseGuard(ProjectRevision? initialApplied = null)
    {
        _lastApplied = initialApplied;
    }

    public ProjectRevision? LastApplied
    {
        get
        {
            lock (_gate)
            {
                return _lastApplied;
            }
        }
    }

    public LateResponseDecision TryAccept(ProjectRevision candidate, bool allowEqualRevision = false)
    {
        lock (_gate)
        {
            if (!_lastApplied.HasValue)
            {
                _lastApplied = candidate;
                return LateResponseDecision.Accepted;
            }

            ProjectRevision current = _lastApplied.Value;
            if (!string.Equals(current.DocumentId, candidate.DocumentId, StringComparison.Ordinal))
                return LateResponseDecision.RejectedDocumentMismatch;

            if (candidate.Revision < current.Revision)
                return LateResponseDecision.RejectedStaleRevision;

            if (candidate.Revision == current.Revision)
                return allowEqualRevision ? LateResponseDecision.Accepted : LateResponseDecision.RejectedDuplicateRevision;

            _lastApplied = candidate;
            return LateResponseDecision.Accepted;
        }
    }

    public void ResetForDocument(string documentId, long initialRevision = 0)
    {
        var baseline = new ProjectRevision(documentId, initialRevision);
        lock (_gate)
        {
            _lastApplied = baseline;
        }
    }
}
