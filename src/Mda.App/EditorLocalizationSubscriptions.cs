// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Mda.App;

/// <summary>One catalog subscription with weak targets. Callers supply static callbacks.</summary>
internal static class EditorLocalizationSubscriptions
{
    private static readonly List<IObserver> Observers = [];

    static EditorLocalizationSubscriptions() => EditorLocalization.Changed += Refresh;

    internal static void Observe<T>(T target, Action<T> refresh) where T : class
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(refresh);
        lock (Observers)
        {
            Observers.RemoveAll(observer => !observer.IsAlive);
            Observers.Add(new Observer<T>(target, refresh));
        }
    }

    private static void Refresh(object? sender, EventArgs args)
    {
        IObserver[] current;
        lock (Observers)
        {
            Observers.RemoveAll(observer => !observer.IsAlive);
            current = Observers.ToArray();
        }
        foreach (var observer in current) observer.Refresh();
    }

    private interface IObserver
    {
        bool IsAlive { get; }
        void Refresh();
    }

    private sealed class Observer<T>(T target, Action<T> refresh) : IObserver where T : class
    {
        private readonly WeakReference<T> weakTarget = new(target);
        public bool IsAlive => weakTarget.TryGetTarget(out _);
        public void Refresh() { if (weakTarget.TryGetTarget(out var value)) refresh(value); }
    }
}

/// <summary>Marks an editor exception whose Message is already localized and safe for UI presentation.</summary>
internal interface IEditorLocalizedException
{
    string Message { get; }
}

internal sealed class EditorLocalizedArgumentException : ArgumentException, IEditorLocalizedException
{
    private readonly string template;
    private readonly object?[] values;
    public EditorLocalizedArgumentException(string template, object?[] arguments) : base(template)
    { this.template = template; values = arguments.ToArray(); }
    public override string Message => EditorLocalization.Format(template, values);
}

internal sealed class EditorLocalizedArgumentOutOfRangeException : ArgumentOutOfRangeException, IEditorLocalizedException
{
    private readonly string template;
    private readonly object?[] values;
    public EditorLocalizedArgumentOutOfRangeException(string? paramName, string template, object?[] arguments)
        : base(paramName, template)
    { this.template = template; values = arguments.ToArray(); }
    public override string Message => EditorLocalization.Format(template, values);
}

internal sealed class EditorLocalizedInvalidOperationException : InvalidOperationException, IEditorLocalizedException
{
    private readonly string template;
    private readonly object?[] values;
    public EditorLocalizedInvalidOperationException(string template, object?[] arguments, Exception? innerException = null)
        : base(template, innerException)
    { this.template = template; values = arguments.ToArray(); }
    public override string Message => EditorLocalization.Format(template, values);
}

internal sealed class EditorLocalizedNotSupportedException : NotSupportedException, IEditorLocalizedException
{
    private readonly string template;
    private readonly object?[] values;
    public EditorLocalizedNotSupportedException(string template, object?[] arguments, Exception? innerException = null)
        : base(template, innerException)
    { this.template = template; values = arguments.ToArray(); }
    public override string Message => EditorLocalization.Format(template, values);
}

/// <summary>Attached via a private key on sealed framework exceptions (e.g. InvalidDataException).</summary>
internal sealed class EditorLocalizedMessage(string template, object?[] arguments)
{
    internal static readonly object DataKey = new();
    private readonly object?[] values = arguments.ToArray();
    public string Format() => EditorLocalization.Format(template, values);
    public override string ToString() => Format();
}

internal sealed record EditorLocalizedMessageArgument(IEditorLocalizedException Error)
{
    public override string ToString() => Error.Message;
}

internal sealed record EditorLocalizedLabel(string Source)
{
    public override string ToString() => EditorLocalization.Text(Source);
}
