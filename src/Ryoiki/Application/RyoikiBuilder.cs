using Microsoft.Extensions.DependencyInjection;

namespace Ryoiki;

/// <summary>Configures Ryoiki in the host. Other packages add extension methods to it.</summary>
public sealed class RyoikiBuilder(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;
}
