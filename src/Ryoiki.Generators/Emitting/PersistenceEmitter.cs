using System.Collections.Generic;

using System.Linq;
using Ryoiki.Generators.Models;
using Ryoiki.Generators.Support;

namespace Ryoiki.Generators.Emitting;

/// <summary>Emits the row classes, their EF Core configuration and the mapping to and from the domain.</summary>
internal static class PersistenceEmitter
{
    private const string Ef = "global::Ryoiki.EntityFrameworkCore";


    /// <summary>The columns of all states together. A column is nullable unless every state has it and none allows null.</summary>
    public static List<PropertyModel> Columns(AggregateModel model)
    {
        var columns = new List<PropertyModel>();
        foreach (var group in model.States.SelectMany(state => state.Properties).GroupBy(property => property.Name))
        {
            columns.Add(group.First() with
            {
                Nullable = group.Count() < model.States.Count || group.Any(property => property.Nullable),
            });
        }

        return columns.Where(column => column.Name != "Id").ToList();
    }

    /// <summary>The names that an aggregate's data takes up in its module: each table, and each generated row class.</summary>
    public static IEnumerable<string> Names(AggregateModel model)
    {
        var name = model.Type.Name;
        var tables = new List<(string Name, EntityModel Entity, string ParentId)>();
        CollectTables(name, model.IdType, Columns(model), tables);
        return tables.Select(table => (Table: table.Name, Row: table.Name)).Prepend((Table: Plural(name), Row: name))
            .Concat(model.HasHistory ? [(Table: History(model), Row: History(model))] : [])
            .SelectMany(both => new[] { $"table {SnakeCase(both.Table)}", $"class {model.Type.Namespace}.{both.Row}Row".Replace(" .", " ") });
    }

    public static string Rows(AggregateModel model)
    {
        var name = model.Type.Name;
        var columns = Columns(model);
        var tables = new List<(string Name, EntityModel Entity, string ParentId)>();
        CollectTables(name, model.IdType, columns, tables);

        var code = new CodeWriter();
        code.Line("using System.Linq;").Line("using Microsoft.EntityFrameworkCore;").Line();
        if (model.Type.Namespace.Length > 0)
        {
            code.Line($"namespace {model.Type.Namespace};").Line();
        }

        code.Line($"/// <summary>How a <see cref=\"{model.Type.FullName}\"/> is stored. Read it in queries; only generated code writes it.</summary>");
        using (code.Block($"internal sealed class {name}Row : {Ef}.{(model.Retention is not null ? "IEndingWorkflowRow" : model.IsWorkflow ? "IWorkflowRow" : model.IsStamped ? "IStampedRow" : "IAggregateRow")}"))
        {
            code.Line($"public {model.IdType} Id {{ get; set; }}").Line();
            code.Line("public string State { get; set; } = \"\";").Line();
            code.Line("public long Version { get; set; }");
            if (model.IsWorkflow)
            {
                code.Line().Line("public long StateVersion { get; set; }");
            }

            if (model.Retention is not null)
            {
                code.Line().Line("public global::System.DateTimeOffset? EndedAt { get; set; }");
            }

            if (model.IsStamped)
            {
                code.Line().Line("public global::System.DateTimeOffset CreatedAt { get; set; }");
                code.Line().Line("public global::System.DateTimeOffset UpdatedAt { get; set; }");
            }

            Properties(code, name, columns);
        }

        foreach (var (table, entity, parentId) in tables)
        {
            code.Line();
            using (code.Block($"internal sealed class {table}Row : {Ef}.IEntityRow"))
            {
                code.Line($"public {entity.IdType} Id {{ get; set; }}").Line();
                code.Line($"public {parentId} ParentId {{ get; set; }}").Line();
                code.Line("public int Position { get; set; }");
                Properties(code, table, Children(entity));
            }
        }

        if (model.HasHistory)
        {
            code.Line().Line($"/// <summary>One step of a <see cref=\"{model.Type.FullName}\"/>.</summary>");
            using (code.Block($"internal sealed class {History(model)}Row : {Ef}.IRow"))
            {
                code.Line($"public {model.IdType} WorkflowId {{ get; set; }}").Line();
                code.Line("/// <summary>The version of the workflow after the step. A later step has a greater one.</summary>");
                code.Line("public long Version { get; set; }").Line();
                code.Line("/// <summary>Null for the step that started it.</summary>");
                code.Line("public string? FromState { get; set; }").Line();
                code.Line("public string ToState { get; set; } = \"\";").Line();
                code.Line("/// <summary>The name of the event, or of the job for a timeout. Null if neither of them led to the step.</summary>");
                code.Line("public string? Trigger { get; set; }").Line();
                code.Line("public global::System.DateTimeOffset At { get; set; }");
            }
        }

        code.Line();
        using (code.Block($"internal static class {name}RowQueries"))
        {
            code.Line($"/// <summary>Filters rows by a rule about <see cref=\"{model.Type.FullName}\"/>.</summary>");
            using (code.Block(
                $"internal static global::System.Linq.IQueryable<{name}Row> Where<TState>(this global::System.Linq.IQueryable<{name}Row> rows, global::Ryoiki.ISpecification<TState> specification) where TState : {model.Type.FullName}"))
            {
                code.Line($"return rows.Where({Ef}.SpecificationTranslator.Translate<{name}Row, TState>(specification));");
            }
        }

        code.Line();
        Mapper(code, model, columns, tables);
        return code.ToString();
    }

    public static string Database(TypeDeclaration database, string module, IEnumerable<AggregateModel> aggregates, IEnumerable<string> configurations, IEnumerable<string> cached)
    {
        var ordered = aggregates.OrderBy(aggregate => aggregate.Type.FullName, System.StringComparer.Ordinal).ToList();
        var code = new CodeWriter();
        code.Line("using Microsoft.EntityFrameworkCore;").Line();
        using (code.Type(database))
        {
            code.Line($"protected override string Module => {module.Literal()};").Line();
            using (code.Block("protected override void ConfigureRows(global::Microsoft.EntityFrameworkCore.ModelBuilder builder)"))
            {
                foreach (var aggregate in ordered)
                {
                    code.Line($"{MapperName(aggregate)}.Configure(builder);");
                }

                foreach (var configuration in configurations)
                {
                    code.Line($"builder.ApplyConfiguration(new {configuration}());");
                }
            }

            var ending = ordered.Where(aggregate => aggregate.Retention is not null).ToList();
            if (ending.Count > 0)
            {
                code.Line().Line($"protected override global::System.Collections.Generic.IReadOnlyList<{Ef}.Retention> Retentions =>").Line("[");
                foreach (var workflow in ending)
                {
                    code.Line($"    {Ef}.Retention.Of<{RowName(workflow)}>({workflow.Type.Name.Literal()}, global::System.TimeSpan.FromTicks({workflow.Retention!.KeepTicks}L), {string.Join(", ", workflow.Retention.Ended.Select(state => state.Literal()))}),");
                }

                code.Line("];");
            }

            var kept = ordered.Where(aggregate => cached.Contains(aggregate.Type.FullName)).ToList();
            if (kept.Count > 0)
            {
                code.Line().Line($"protected override global::System.Collections.Generic.IReadOnlyList<{Ef}.CachedAggregate> CachedAggregates {{ get; }} =").Line("[");
                foreach (var aggregate in kept)
                {
                    code.Line($"    new(typeof({aggregate.Type.FullName}), typeof({RowName(aggregate)})),");
                }

                code.Line("];");
            }

            code.Line().Line("/// <summary>The module's stored data, for queries. Nothing read here is tracked or can be saved.</summary>");
            using (code.Block($"public sealed class Reads({database.Name} database)"))
            {
                code.Line($"private readonly {database.Name} _database = database;");
                foreach (var aggregate in ordered)
                {
                    var row = RowName(aggregate);
                    code.Line().Line($"internal global::System.Linq.IQueryable<{row}> {Plural(aggregate.Type.Name)} => _database.Set<{row}>().AsNoTracking();");
                    if (aggregate.HasHistory)
                    {
                        var step = row.Substring(0, row.Length - "Row".Length) + "HistoryRow";
                        code.Line().Line($"internal global::System.Linq.IQueryable<{step}> {History(aggregate)} => _database.Set<{step}>().AsNoTracking();");
                    }
                }
            }
        }

        return code.ToString();
    }

    public static string MapperName(AggregateModel model) =>
        model.Type.Namespace.Length > 0 ? $"global::{model.Type.Namespace}.{model.Type.Name}RowMapper" : $"global::{model.Type.Name}RowMapper";

    private static string RowName(AggregateModel model) => MapperName(model).Replace("RowMapper", "Row");

    private static string History(AggregateModel model) => $"{model.Type.Name}History";

    public static string TimeoutJob(AggregateModel model, WorkflowHandler handler) =>
        $"{model.Type.Name}.{handler.State}.{handler.Method}";

    private static IEnumerable<PropertyModel> Children(EntityModel entity) =>
        entity.Properties.Where(property => property.Name != "Id");

    private static void CollectTables(
        string owner, string ownerId, IEnumerable<PropertyModel> properties,
        List<(string Name, EntityModel Entity, string ParentId)> tables)
    {
        foreach (var property in properties.Where(property => property.IsCollection))
        {
            var table = owner + property.Name;
            tables.Add((table, property.Entity!, ownerId));
            CollectTables(table, property.Entity!.IdType, Children(property.Entity), tables);
        }
    }

    private static void Properties(CodeWriter code, string owner, IEnumerable<PropertyModel> columns)
    {
        foreach (var column in columns)
        {
            code.Line().Line(
                column.IsCollection ? $"public global::System.Collections.Generic.List<{owner}{column.Name}Row> {column.Name} {{ get; set; }} = [];"
                : column.Nullable ? $"public {column.Type}? {column.Name} {{ get; set; }}"
                : column.IsStruct ? $"public {column.Type} {column.Name} {{ get; set; }}"
                : $"public {column.Type} {column.Name} {{ get; set; }} = null!;");
        }
    }

    private static void Mapper(
        CodeWriter code, AggregateModel model, List<PropertyModel> columns,
        List<(string Name, EntityModel Entity, string ParentId)> tables)
    {
        var (name, aggregate, id) = (model.Type.Name, model.Type.FullName, model.IdType);
        var row = $"{name}Row";
        using var mapper = code.Block($"internal sealed class {name}RowMapper : {Ef}.IRowMapper<{aggregate}, {id}, {row}>");

        code.Line($"public static global::System.Linq.Expressions.Expression<global::System.Func<{row}, {id}>> Id => row => row.Id;").Line();
        code.Line($"public static {row} Create({id} id) => new() {{ Id = id }};").Line();

        var includes = Includes(columns, "row").ToList();
        code.Line($"public static global::System.Linq.IQueryable<{row}> Include(global::System.Linq.IQueryable<{row}> rows) =>");
        code.Line($"    rows{string.Concat(includes)}{(includes.Count > 1 ? ".AsSplitQuery()" : "")};").Line();
        if (includes.Count > 1)
        {
            code.Line("public static bool IsSplit => true;").Line();
        }

        using (code.Block($"public static {aggregate} ToDomain({row} row) => row.State switch", "};"))
        {
            foreach (var state in model.States)
            {
                code.Line($"{state.Name.Literal()} => new {state.Type}(");
                var arguments = state.Properties.Select(property => property.Name == "Id"
                    ? "row.Id"
                    : Restore(name, name, property, columns.First(column => column.Name == property.Name).Nullable));
                code.Line($"    {string.Join(",\n    ", arguments)}),");
            }

            code.Line($"_ => throw new global::Ryoiki.CorruptStateException({name.Literal()}, $\"'{{row.State}}' is not a known state.\"),");
        }

        code.Line();
        using (code.Block($"public static void Apply({row} row, {aggregate} aggregate, {Ef}.ChildRows children)"))
        using (code.Block("switch (aggregate)"))
        {
            foreach (var state in model.States)
            {
                code.Line($"case {state.Type} state:");
                code.Line($"    row.State = {state.Name.Literal()};");
                foreach (var column in columns)
                {
                    var has = state.Properties.Any(property => property.Name == column.Name);
                    code.Line("    " + (column.IsCollection
                        ? $"Sync{name}{column.Name}(row.{column.Name}, {(has ? $"state.{column.Name}" : "[]")}, children);"
                        : $"row.{column.Name} = {(has ? $"state.{column.Name}" : "null")};"));
                }

                code.Line("    break;");
            }
        }

        if (columns.Any(column => column.IsCollection))
        {
            code.Line();
            using (code.Block($"public static void Release({row} row, {Ef}.ChildRows children)"))
            {
                foreach (var column in columns.Where(column => column.IsCollection))
                {
                    code.Line($"Sync{name}{column.Name}(row.{column.Name}, [], children);");
                }
            }
        }

        foreach (var (table, entity, _) in tables)
        {
            var children = Children(entity).ToList();
            code.Line().Line($"private static {entity.Type} Restore{table}({table}Row row) => new(");
            var arguments = entity.Properties.Select(property => property.Name == "Id"
                ? "row.Id"
                : Restore(table, name, property, property.Nullable));
            code.Line($"    {string.Join(",\n    ", arguments)});").Line();

            var nested = string.Concat(children.Where(child => child.IsCollection).Select(child => $" Sync{table}{child.Name}(row.{child.Name}, [], children);"));
            var release = nested.Length == 0 ? "" : $", static (row, children) => {{{nested} }}";
            using (code.Block($"private static void Sync{table}(global::System.Collections.Generic.List<{table}Row> rows, global::System.Collections.Generic.IReadOnlyList<{entity.Type}> entities, {Ef}.ChildRows children) => {Ef}.RowMapping.Sync(rows, entities, children, static row => row.Id.Value, static (entity, children) => children.Move<{table}Row, {entity.IdType}>(entity.Id) ?? new {table}Row {{ Id = entity.Id }}, static (row, entity, children) =>", $"}}{release});"))
            {
                foreach (var child in children)
                {
                    code.Line(child.IsCollection
                        ? $"Sync{table}{child.Name}(row.{child.Name}, entity.{child.Name}, children);"
                        : $"row.{child.Name} = entity.{child.Name};");
                }
            }
        }

        if (model.IsWorkflow && !model.Handlers.Any(handler => handler.IsTimeout && handler.At is not null))
        {
            code.Line().Line("public static bool HasDeadlines => false;");
        }

        if (model.Handlers.Any(handler => handler.IsTimeout))
        {
            code.Line();
            using (code.Block($"public static global::System.Collections.Generic.IReadOnlyList<{Ef}.StateTimeout> Timeouts({model.Type.FullName} aggregate) => aggregate switch", "};"))
            {
                foreach (var state in model.Handlers.Where(handler => handler.IsTimeout).GroupBy(handler => handler.StateType))
                {
                    var timeouts = state.Select(handler =>
                        $"new {Ef}.StateTimeout({TimeoutJob(model, handler).Literal()}, {(handler.At is null ? $"global::System.TimeSpan.FromTicks({handler.AfterTicks}L)" : $"null, state.{handler.At.Escaped()}")})");
                    code.Line($"{state.Key}{(state.Any(handler => handler.At is not null) ? " state" : "")} => [{string.Join(", ", timeouts)}],");
                }

                code.Line("_ => [],");
            }
        }

        if (model.Retention is { } retention)
        {
            code.Line().Line($"public static bool IsEnded(string state) => state is {string.Join(" or ", retention.Ended.Select(state => state.Literal()))};");
        }

        if (model.HasHistory)
        {
            code.Line().Line($"public static {Ef}.IRow? Step({row} row, string? from, string? trigger, global::System.DateTimeOffset at) =>");
            code.Line($"    new {History(model)}Row {{ WorkflowId = row.Id, Version = row.Version, FromState = from, ToState = row.State, Trigger = trigger, At = at }};");
        }

        code.Line();
        using (code.Block("public static void Configure(global::Microsoft.EntityFrameworkCore.ModelBuilder builder)"))
        {
            Table(code, name, Plural(name), id, columns, isRoot: true, id);
            if (model.Retention is not null)
            {
                code.Line($"builder.Entity<{row}>().HasIndex(row => new {{ row.State, row.EndedAt }});");
            }

            if (model.HasHistory)
            {
                using (code.Block($"builder.Entity<{History(model)}Row>(row =>", "});"))
                {
                    code.Line($"row.ToTable({SnakeCase(History(model)).Literal()});");
                    code.Line("row.HasKey(r => new { r.WorkflowId, r.Version });");
                    code.Line($"row.Property(r => r.WorkflowId).HasConversion<{Ef}.IdConverter<{id}>>().ValueGeneratedNever();");
                    code.Line("row.Property(r => r.Version).ValueGeneratedNever();");
                    code.Line($"row.HasOne<{row}>().WithMany().HasForeignKey(r => r.WorkflowId).OnDelete(global::Microsoft.EntityFrameworkCore.DeleteBehavior.Cascade);");
                }
            }

            foreach (var (table, entity, parentId) in tables)
            {
                Table(code, table, table, entity.IdType, Children(entity), isRoot: false, parentId);
            }
        }
    }

    private static void Table(
        CodeWriter code, string name, string table, string id, IEnumerable<PropertyModel> columns, bool isRoot, string parentId)
    {
        using var entity = code.Block($"builder.Entity<{name}Row>(row =>", "});");
        code.Line($"row.ToTable({SnakeCase(table).Literal()});");
        code.Line("row.HasKey(r => r.Id);");
        code.Line($"row.Property(r => r.Id).HasConversion<{Ef}.IdConverter<{id}>>().ValueGeneratedNever();");
        if (isRoot)
        {
            code.Line("row.Property(r => r.Version).IsConcurrencyToken();");
        }
        else
        {
            code.Line($"row.Property(r => r.ParentId).HasConversion<{Ef}.IdConverter<{parentId}>>();");
        }

        foreach (var column in columns)
        {
            if (column.IsCollection)
            {
                code.Line($"row.HasMany(r => r.{column.Name}).WithOne().HasForeignKey(r => r.ParentId).IsRequired();");
            }
            else if (column.Kind == PropertyKind.Columns)
            {
                using var _ = code.Block($"row.ComplexProperty(r => r.{column.Name}, part =>", "});");
                foreach (var member in column.Members)
                {
                    // Each is named, because one that is computed is none of them.
                    code.Line($"part.Property(p => p.{member.Name}){Conversion(member)};");
                }
            }
            else if (Conversion(column) is { Length: > 0 } conversion)
            {
                code.Line($"row.Property(r => r.{column.Name}){conversion};");
            }
        }
    }

    /// <summary>How a value becomes a column, if the database does not know its type.</summary>
    private static string Conversion(PropertyModel column) => column.Kind switch
    {
        PropertyKind.Id => $".HasConversion<{Ef}.IdConverter<{column.Type}>>()",
        PropertyKind.Value => $".HasConversion<{Ef}.ValueObjectConverter<{column.Type}, {column.Primitive}>>(){(column.MaxLength > 0 ? $".HasMaxLength({column.MaxLength})" : "")}",
        PropertyKind.Enum => ".HasConversion<string>()",
        PropertyKind.Json => $".HasConversion((global::Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter)new {Ef}.JsonColumnConverter<{column.Type}>(), new {Ef}.JsonColumnComparer<{column.Type}>())",
        _ => "",
    };

    private static IEnumerable<string> Includes(IEnumerable<PropertyModel> columns, string parameter)
    {
        foreach (var column in columns.Where(column => column.IsCollection))
        {
            var include = $".Include({parameter} => {parameter}.{column.Name})";
            var nested = ThenIncludes(column.Entity!, include).ToList();
            foreach (var path in nested.Count > 0 ? nested : [include])
            {
                yield return path;
            }
        }
    }

    private static IEnumerable<string> ThenIncludes(EntityModel entity, string prefix)
    {
        foreach (var child in Children(entity).Where(child => child.IsCollection))
        {
            var path = $"{prefix}.ThenInclude(row => row.{child.Name})";
            var nested = ThenIncludes(child.Entity!, path).ToList();
            foreach (var deeper in nested.Count > 0 ? nested : [path])
            {
                yield return deeper;
            }
        }
    }

    private static string Restore(string owner, string aggregate, PropertyModel property, bool columnIsNullable)
    {
        var column = $"row.{property.Name}";
        var restored = $"{Ef}.RowMapping.Restore({column}, Restore{owner}{property.Name})";
        return property.Kind switch
        {
            PropertyKind.Entities => $"global::Ryoiki.EntityList.Create<{property.Entity!.Type}>([.. {restored}])",
            PropertyKind.NonEmptyEntities => Require($"global::Ryoiki.NonEmpty.From({restored})"),
            _ when columnIsNullable && !property.Nullable => Require(column),
            _ => column,
        };

        string Require(string value) => $"{Ef}.RowMapping.Require({value}, {aggregate.Literal()}, {property.Name.Literal()})";
    }

    private static string Plural(string name) =>
        name.EndsWith("y") && name.Length > 1 && "aeiou".IndexOf(name[name.Length - 2]) < 0 ? name.Substring(0, name.Length - 1) + "ies"
        : name.EndsWith("s") || name.EndsWith("x") || name.EndsWith("ch") || name.EndsWith("sh") ? name + "es"
        : name + "s";

    public static string SnakeCase(string name) => string.Concat(name.Select((c, i) =>
        char.IsUpper(c) && i > 0 && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1])))
            ? "_" + char.ToLowerInvariant(c)
            : char.ToLowerInvariant(c).ToString()));
}
