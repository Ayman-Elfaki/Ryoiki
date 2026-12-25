using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>Gives a constraint of the database an error of its own. Use it in <c>OnRowsConfigured</c> or in the configuration of a row.</summary>
public static class ConflictExtensions
{
    /// <summary>What a decision fails with that breaks this unique index.</summary>
    public static IndexBuilder<TRow> HasConflict<TRow>(this IndexBuilder<TRow> index, string code, string message)
    {
        Conflicts.Name(index.Metadata, "", code, message);
        return index;
    }

    /// <summary>The same for a constraint that the model does not know, such as an exclusion constraint added in a migration.</summary>
    /// <param name="constraint">Its name in the database.</param>
    public static ModelBuilder HasConflict(this ModelBuilder builder, string constraint, string code, string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(constraint);
        Conflicts.Name(builder.Model, constraint, code, message);
        return builder;
    }

    /// <summary>The same in the configuration of the row that has the constraint.</summary>
    /// <param name="constraint">Its name in the database.</param>
    public static EntityTypeBuilder<TRow> HasConflict<TRow>(this EntityTypeBuilder<TRow> row, string constraint, string code, string message)
        where TRow : class
    {
        ArgumentException.ThrowIfNullOrEmpty(constraint);
        Conflicts.Name(row.Metadata.Model, constraint, code, message);
        return row;
    }
}

/// <summary>Turns what the database refuses into conflicts.</summary>
internal static class Conflicts
{
    private const string Code = "Ryoiki:ConflictCode:";
    private const string Message = "Ryoiki:ConflictMessage:";

    public static void Name(IMutableAnnotatable owner, string constraint, string code, string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        ArgumentException.ThrowIfNullOrEmpty(message);
        owner.SetAnnotation(Code + constraint, code);
        owner.SetAnnotation(Message + constraint, message);
    }

    /// <summary>An index that is not unique refuses nothing, so its error would never be seen.</summary>
    public static void Check(IReadOnlyEntityType entity)
    {
        if (entity.GetIndexes().FirstOrDefault(index => !index.IsUnique && index.FindAnnotation(Code) is not null) is { } index)
        {
            throw new InvalidOperationException(
                $"The index on {string.Join(", ", index.Properties.Select(property => property.Name))} of {entity.ShortName()} has a conflict but is not unique. Add IsUnique().");
        }
    }

    /// <summary>
    /// The conflict behind a failed commit, or null if it is something else. By the SQL-standard codes, class 23 is a broken
    /// constraint, and 23505 a unique one. 23P01 is an exclusion constraint of PostgreSQL. The others are only expected if
    /// they have an error of their own. Providers wrap the exception, so it can be anywhere in the chain.
    /// </summary>
    public static Error.Conflict? Of(Exception? exception, IReadOnlyModel model)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is DbException { SqlState: ['2', '3', ..] and var state })
            {
                return Named(exception.Data["ConstraintName"] as string, model) ?? state switch
                {
                    "23505" => new Error.Conflict("This already exists."),
                    "23P01" => new Error.Conflict("This is in the way of something that already exists."),
                    _ => null,
                };
            }
        }

        return null;
    }

    private static Error.Conflict? Named(string? constraint, IReadOnlyModel model)
    {
        if (constraint is null)
        {
            return null;
        }

        var index = model.GetEntityTypes().SelectMany(entity => entity.GetDeclaredIndexes())
            .FirstOrDefault(index => index.FindAnnotation(Code) is not null && index.GetDatabaseName() == constraint);
        return index is not null ? Read(index, "") : Read(model, constraint);

        static Error.Conflict? Read(IReadOnlyAnnotatable owner, string name) =>
            owner.FindAnnotation(Code + name)?.Value is string code && owner.FindAnnotation(Message + name)?.Value is string message
                ? new Error.Conflict(message, code)
                : null;
    }
}
