using Microsoft.Extensions.DependencyInjection;
using Shop.Orders.Contracts;
using Xunit;

namespace Ryoiki.Tests;

/// <summary>What an event or job takes along.</summary>
public sealed class ContextTests
{
    [Fact]
    public void A_context_holds_short_texts_and_the_ID_of_the_trace()
    {
        using var trace = new System.Diagnostics.Activity("request").Start();
        IWorkContext context = Context(new AnonymousUser());
        Assert.Equal(trace.TraceId.ToString(), context.CorrelationId);
        context.CorrelationId = "mine";
        Assert.Equal("mine", context.CorrelationId);
        Assert.Throws<ArgumentException>(() => context.CorrelationId = " ");
        Assert.Throws<ArgumentOutOfRangeException>(() => context.CorrelationId = new string('x', 201));

        Assert.Null(context["tenant"]);
        context["tenant"] = new string('x', 3994);
        context["tenant"] = new string('y', 3994);
        Assert.Throws<ArgumentException>(() => context["a"] = "b");
        Assert.Throws<ArgumentException>(() => context[""] = "b");
        context["tenant"] = null;
        context["a"] = "b";
        Assert.Equal((null, "b"), (context["tenant"], context["a"]));
        Assert.Null(context.CausedBy<OrderId>());
    }

    /// <summary>What was stored counts in the background, even if someone seems to be signed in there.</summary>
    [Fact]
    public void Work_was_caused_by_whoever_was_signed_in_when_it_was_queued()
    {
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(first, Context(new Someone(first)).CausedBy<OrderId>()?.Value);
        Assert.Null(Context(new Someone(null)).CausedBy<OrderId>());

        var stored = Context(new Someone(first)).Store();
        Assert.Equal(first, Restored(stored).CausedBy<OrderId>()?.Value);
        Assert.Null(Restored(Context(new AnonymousUser()).Store()).CausedBy<OrderId>());
        Assert.Null(Restored(null).CausedBy<OrderId>());

        WorkContext Restored(string? context)
        {
            var services = Services(new Someone(second));
            WorkContext.Restore(services, new WorkInfo("orders.job", 1), Guid.NewGuid(), context);
            return services.GetRequiredService<WorkContext>();
        }
    }

    private static WorkContext Context(ICurrentUser user) => Services(user).GetRequiredService<WorkContext>();

    private static IServiceProvider Services(ICurrentUser user)
    {
        var services = new ServiceCollection().AddSingleton(user);
        WorkContext.AddTo(services);
        return services.BuildServiceProvider().CreateScope().ServiceProvider;
    }

    /// <summary>Signed in, maybe with something that is not an ID.</summary>
    private sealed class Someone(Guid? id) : ICurrentUser
    {
        public bool IsAuthenticated => true;

        public TId Id<TId>() where TId : struct, IId<TId> => id is { } value ? TId.From(value) : throw new AccessDeniedException();

        public bool HasClaim(string type, string value) => false;

        public IReadOnlyList<string> Claims(string type) => [];
    }
}
