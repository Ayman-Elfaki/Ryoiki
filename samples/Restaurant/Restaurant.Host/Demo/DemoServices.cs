using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Restaurant.Host.Demo;

/// <summary>
/// Real time, moved ahead on request, so that nobody has to wait for a hold to lapse or for the next evening. Timers are not affected. A
/// restart of the host returns to the present.
/// </summary>
public sealed class DemoClock : TimeProvider
{
    private long _ahead;

    public TimeSpan Ahead => new(Interlocked.Read(ref _ahead));

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Ahead;

    public void Advance(TimeSpan by) => Interlocked.Add(ref _ahead, by.Ticks);
}

internal static class DemoServices
{
    public static void AddDemo(this IServiceCollection services)
    {
        services.AddSingleton<DemoClock>();
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(provider => provider.GetRequiredService<DemoClock>()));
    }
}
