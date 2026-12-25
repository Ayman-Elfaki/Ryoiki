using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Ryoiki;

/// <summary>The absence of a value in a successful result.</summary>
public readonly record struct Success;

/// <summary>
/// Either a <typeparamref name="T"/> or an <see cref="Error"/>. A union, so <c>switch</c> must handle both. Written by
/// hand rather than with the <c>union</c> keyword so that <c>default</c> is an error instead of an unhandled null.
/// </summary>
[Union]
public readonly struct Result<T> : IUnion, IOutcome where T : notnull
{
    private static readonly Error Uninitialized = new Error.Unexpected("The result was never initialized.");

    private readonly bool _succeeded;
    private readonly T? _value;
    private readonly Error? _error;

    public Result(T value) => (_succeeded, _value) = (true, value);

    public Result(Error error) => _error = error;

    public object Value => _succeeded ? _value! : _error ?? Uninitialized;

    object? IUnion.Value => Value;

    public bool HasValue => true;

    [MemberNotNullWhen(true, nameof(_value))]
    public bool Succeeded => _succeeded;

    public bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        value = _value;
        return _succeeded;
    }

    public bool TryGetValue([NotNullWhen(true)] out Error? error)
    {
        error = _succeeded ? null : _error ?? Uninitialized;
        return !_succeeded;
    }

    public Result<TNext> Map<TNext>(Func<T, TNext> next) where TNext : notnull =>
        TryGetValue(out T? value) ? new Result<TNext>(next(value)) : new Result<TNext>(_error ?? Uninitialized);

    public Result<TNext> Then<TNext>(Func<T, Result<TNext>> next) where TNext : notnull =>
        TryGetValue(out T? value) ? next(value) : new Result<TNext>(_error ?? Uninitialized);

    public override string ToString() => Value.ToString() ?? "";
}

/// <summary>Success without a value, or an <see cref="Error"/>.</summary>
[Union]
public readonly struct Result : IUnion
{
    private readonly Result<Success> _inner;

    public Result(Success value) => _inner = new Result<Success>(value);

    public Result(Error error) => _inner = new Result<Success>(error);

    public static Result Ok { get; } = new(default(Success));

    public object Value => _inner.Value;

    object? IUnion.Value => Value;

    public bool HasValue => true;

    public bool Succeeded => _inner.Succeeded;

    public bool TryGetValue(out Success value) => _inner.TryGetValue(out value);

    public bool TryGetValue([NotNullWhen(true)] out Error? error) => _inner.TryGetValue(out error);

    public Result<Success> AsResult() => _inner;

    public override string ToString() => _inner.ToString();
}
