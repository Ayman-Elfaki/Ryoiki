using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;

namespace Ryoiki.EntityFrameworkCore;

/// <summary>
/// A query that is always the same but for its parameters, so EF Core need not build it and look it up each time. EF Core refuses to run one
/// with another model. It would run one with other options, such as retries, as if they were those of the first host in the process. So
/// there is one for each.
/// </summary>
/// <param name="compile">Calls <see cref="EF"/>. The query must not keep the database that it is given.</param>
internal sealed class CompiledQuery<TQuery>(Func<ModuleDbContext, TQuery> compile) where TQuery : Delegate
{
    /// <summary>A model that nobody uses any more takes its queries with it.</summary>
    private readonly ConditionalWeakTable<IModel, ConcurrentDictionary<object, TQuery>> _queries = new();

    public TQuery For(ModuleDbContext db) => _queries.GetValue(db.Model, static _ => new())
        .GetOrAdd(db.QueryOptions, static (_, both) => both.compile(both.db), (compile, db));
}

internal static class CompiledQuery
{
    private static readonly Expression Nothing = Expression.Constant(null);

    /// <summary>What EF Core itself tells queries apart by, apart from the query.</summary>
    public static object OptionsOf(DbContext db) => db.GetService<ICompiledQueryCacheKeyGenerator>().GenerateCacheKey(Nothing, async: true);
}
