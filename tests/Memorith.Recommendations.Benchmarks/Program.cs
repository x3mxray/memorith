using BenchmarkDotNet.Running;
using Memorith.Recommendations.Benchmarks;

// dotnet run -c Release --project tests/Memorith.Recommendations.Benchmarks [-- --filter *Pipeline*]
BenchmarkSwitcher.FromAssembly(typeof(EngineBenchmarks).Assembly).Run(args);
