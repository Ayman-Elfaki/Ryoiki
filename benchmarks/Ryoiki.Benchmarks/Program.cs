using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using Perfolizer.Horology;
using Ryoiki.Benchmarks;

try
{
    if (args is ["queues", .. var only])
    {
        await Queues.Run(only);
        return;
    }

    // In this process, because all benchmarks share one database server, and it saves building a project for each.
    BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, ManualConfig.Create(DefaultConfig.Instance)
        .AddJob(Job.Default.WithToolchain(InProcessEmitToolchain.Instance)
            .WithIterationTime(TimeInterval.FromMilliseconds(150)).WithMinIterationCount(10).WithMaxIterationCount(15).WithWarmupCount(5))
        .AddDiagnoser(MemoryDiagnoser.Default)
        .WithArtifactsPath(Path.Combine("artifacts", "benchmarks")));
}
finally
{
    await Server.Stop();
}
