using BenchmarkDotNet.Running;

namespace Onisha.Benchmarks;

public static class Program
{
    public static void Main(string[] args)
    {
        if (args.Length > 0 && args[0].Equals("--compare", StringComparison.OrdinalIgnoreCase))
        {
            ComparisonRunner.Run(args);
            return;
        }

#if NET11_0_OR_GREATER
        // BenchmarkDotNet 0.15.x does not yet recognize net11.0 in CsProjCoreToolchain;
        // default to --inProcess so BDN runs natively on .NET 11.0 with full [MemoryDiagnoser] support.
        if (!Array.Exists(args, a => a.Equals("--inProcess", StringComparison.OrdinalIgnoreCase)
                                  || a.Equals("--inProcessNoEmit", StringComparison.OrdinalIgnoreCase)))
        {
            args = [.. args, "--inProcess"];
        }
#endif
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}
