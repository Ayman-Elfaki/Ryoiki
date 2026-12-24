using System.Linq;
using Ryoiki.Generators.Models;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Emitting;

internal static class DomainEmitter
{
    public static string Id(IdModel model)
    {
        var name = model.Type.Name;
        var code = new CodeWriter();
        using (code.Type(
            model.Type,
            $"global::Ryoiki.IId<{name}>, global::System.IComparable<{name}>",
            $"[global::System.Text.Json.Serialization.JsonConverter(typeof(global::Ryoiki.IdJsonConverter<{name}>))]"))
        {
            code.Line($$"""
                private readonly global::System.Guid _value;

                private {{name}}(global::System.Guid value) => _value = value;

                public global::System.Guid Value => _value != global::System.Guid.Empty
                    ? _value
                    : throw new global::System.InvalidOperationException("default({{name}}) is not an identity.");

                /// <summary>Creates a new, time-ordered identity.</summary>
                public static {{name}} New() => new(global::System.Guid.CreateVersion7());

                public static {{name}} From(global::System.Guid value) => value != global::System.Guid.Empty
                    ? new(value)
                    : throw new global::System.ArgumentException("An empty GUID is not an identity.", nameof(value));

                public int CompareTo({{name}} other) => _value.CompareTo(other._value);

                public override string ToString() => _value.ToString();
                """);
            foreach (var comparison in new[] { "<", ">", "<=", ">=" })
            {
                code.Line().Line($"public static bool operator {comparison}({name} left, {name} right) => left._value {comparison} right._value;");
            }
        }

        return code.ToString();
    }

    public static string Value(ValueModel model)
    {
        var (name, primitive) = (model.Type.Name, model.Primitive);
        var bases = $"global::Ryoiki.IValue<{name}, {primitive}>" + (model.IsComparable ? $", global::System.IComparable<{name}>" : "");
        var code = new CodeWriter();
        using (code.Type(
            model.Type,
            bases,
            $"[global::System.Text.Json.Serialization.JsonConverter(typeof(global::Ryoiki.ValueJsonConverter<{name}, {primitive}>))]"))
        {
            if (model.Pattern is not null)
            {
                code.Line("private static readonly global::System.Text.RegularExpressions.Regex _pattern = new(")
                    .Line($"    {model.Pattern.Literal()},")
                    .Line("    global::System.Text.RegularExpressions.RegexOptions.CultureInvariant,")
                    .Line("    global::System.TimeSpan.FromSeconds(1));").Line();
            }

            code.Line($"private {name}({primitive} value) => Value = value;").Line();
            code.Line($"public {primitive} Value {{ get; }}").Line();
            code.Line($"/// <summary>Validates the input. This is the only way to create a {name}.</summary>");
            using (code.Block($"public static global::Ryoiki.Result<{name}> Parse({primitive}{(model.IsText ? "?" : "")} value)"))
            {
                if (model.IsText)
                {
                    code.Line("value = value?.Trim() ?? \"\";");
                }

                code.Line("Normalize(ref value);");
                code.Line(model.IsText
                    ? $"var problem = global::Ryoiki.ValueRules.Text(value, {model.MinLength}, {model.MaxLength}, {(model.Pattern is null ? "null" : "_pattern")});"
                    : model.IsNumber
                        ? $"var problem = global::Ryoiki.ValueRules.Number({(model.Primitive is "double" or "float" ? "" : "(decimal)")}value, {model.Min}, {model.Max});"
                        : "string? problem = null;");
                using (code.Block("if (problem is null)"))
                {
                    code.Line("Check(value, ref problem);");
                }

                code.Line($"return problem is null ? new {name}(value) : new global::Ryoiki.Error.Validation(\"\", problem);");
            }

            code.Line($$"""

                [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
                public static {{name}} Rehydrate({{primitive}} value) => new(value);

                public override string ToString() => global::System.Convert.ToString(Value, global::System.Globalization.CultureInfo.InvariantCulture) ?? "";

                /// <summary>Implement to clean up the input before it is validated.</summary>
                static partial void Normalize(ref {{primitive}} value);

                /// <summary>Implement to add a rule: set <paramref name="problem"/> to reject the value.</summary>
                static partial void Check({{primitive}} value, ref string? problem);
                """);

            if (model.IsComparable)
            {
                code.Line().Line($"public int CompareTo({name}? other) => other is null ? 1 : Value.CompareTo(other.Value);");
                foreach (var comparison in new[] { "<", ">", "<=", ">=" })
                {
                    code.Line().Line($"public static bool operator {comparison}({name} left, {name} right) => left.Value {comparison} right.Value;");
                }
            }
        }

        return code.ToString();
    }

    public static string Event(EventModel model)
    {
        var code = new CodeWriter();
        using (code.Type(model.Type, "global::Ryoiki.IEvent"))
        {
            code.Line($"string global::Ryoiki.IEvent.EventName => {model.Name.Literal()};").Line();
            code.Line($"int global::Ryoiki.IEvent.EventVersion => {model.Version};");
            if (model.Key is not null)
            {
                code.Line().Line($"string? global::Ryoiki.IEvent.EventKey => global::Ryoiki.JobKey.Typed({model.KeyType.Literal()}, {model.Key});");
            }
        }

        return code.ToString();
    }

    public static string Entity(EntityDeclaration model)
    {
        var code = new CodeWriter();
        using (code.Type(model.Type, "global::Ryoiki.IEntity"))
        {
            code.Line("global::System.Guid global::Ryoiki.IEntity.Key => Id.Value;").Line();
            Identity(code, model.Type.Name);
        }

        return code.ToString();
    }

    public static string Aggregate(AggregateModel model)
    {
        var code = new CodeWriter();
        using (code.Type(model.Type, $"global::Ryoiki.IAggregate<{model.IdType}>"))
        {
            code.Line("global::System.Guid global::Ryoiki.IEntity.Key => Id.Value;").Line();
            code.Line("/// <summary>Whether both are the same aggregate, even in different states. Plain equality also compares the state.</summary>");
            code.Line($"public bool SameIdentityAs({model.Type.Name} other) => Id == other.Id;");
            foreach (var state in model.States)
            {
                code.Line();
                using (code.Block($"partial record {state.Name} : global::Ryoiki.IState"))
                {
                    Identity(code, state.Name);
                }
            }
        }

        return code.ToString();
    }

    public static string Specification(SpecificationModel model)
    {
        var name = model.Type.Name;
        var contract = $"global::Ryoiki.ISpecification<{model.State}>";
        var code = new CodeWriter();
        using (code.Type(model.Type, contract))
        {
            code.Line($$"""
                public global::System.Linq.Expressions.Expression<global::System.Func<{{model.State}}, bool>> ToExpression() => Criteria();

                public bool IsSatisfiedBy({{model.State}} candidate) => global::Ryoiki.Specification.Evaluate(this, candidate);

                public static {{contract}} operator &({{name}} left, {{contract}} right) => global::Ryoiki.Specification.And(left, right);

                public static {{contract}} operator |({{name}} left, {{contract}} right) => global::Ryoiki.Specification.Or(left, right);

                public static {{contract}} operator !({{name}} inner) => global::Ryoiki.Specification.Not(inner);
                """);
        }

        return code.ToString();
    }

    private static void Identity(CodeWriter code, string name)
    {
        code.Line($"public bool Equals({name}? other) => other is not null && Id == other.Id;").Line();
        code.Line("public override int GetHashCode() => Id.GetHashCode();");
    }
}
