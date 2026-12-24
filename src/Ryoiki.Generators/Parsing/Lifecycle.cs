using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Parsing;

/// <summary>Which states of an aggregate lead to which, read from the signatures of its factories and transitions.</summary>
internal sealed class Lifecycle
{
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _next = new(SymbolEqualityComparer.Default);

    /// <summary>Whether a method of the aggregate itself leads on from any state.</summary>
    private readonly bool _goesOn;

    public Lifecycle(INamedTypeSymbol aggregate, IReadOnlyCollection<INamedTypeSymbol> states)
    {
        foreach (var type in states.Prepend(aggregate))
        {
            _next[type] = [];
        }

        foreach (var type in states.Prepend(aggregate))
        {
            foreach (var method in Methods(type))
            {
                if (Decided(method) is { } state && !state.IsRyoiki("Removed`1"))
                {
                    _goesOn |= !method.IsStatic && SymbolEqualityComparer.Default.Equals(type, aggregate);

                    // Static methods create, wherever they are declared. A decision about the aggregate may be any state.
                    _next[method.IsStatic ? aggregate : type].AddRange(
                        SymbolEqualityComparer.Default.Equals(state, aggregate) ? states : [state]);
                }
            }
        }
    }

    /// <summary>Whether nothing leads out of the state. One that only leads to itself still waits for something.</summary>
    public bool IsEnd(INamedTypeSymbol state) => !_goesOn && _next[state].Count == 0;

    public static IEnumerable<IMethodSymbol> Methods(INamedTypeSymbol type) => type.GetMembers().OfType<IMethodSymbol>().Where(method =>
        method is { MethodKind: MethodKind.Ordinary, IsImplicitlyDeclared: false, DeclaredAccessibility: not Accessibility.Private });

    /// <summary>What the method decides about, or null if it does not return a decision.</summary>
    public static INamedTypeSymbol? Decided(IMethodSymbol method) =>
        method.ReturnType.UnwrapTask().Type is INamedTypeSymbol { TypeArguments: [INamedTypeSymbol state] } decision
        && decision.IsRyoiki("Decision`1")
            ? state
            : null;

    /// <summary>Every state that one or more steps lead to. From the aggregate itself, that is every state that can exist.</summary>
    public HashSet<INamedTypeSymbol> ReachableFrom(INamedTypeSymbol start)
    {
        var reached = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<INamedTypeSymbol>([start]);
        while (pending.Count > 0)
        {
            foreach (var state in _next.TryGetValue(pending.Pop(), out var targets) ? targets : [])
            {
                if (reached.Add(state))
                {
                    pending.Push(state);
                }
            }
        }

        return reached;
    }
}
