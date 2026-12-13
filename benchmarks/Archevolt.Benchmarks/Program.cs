using BenchmarkDotNet.Running;

if (args is ["--binding"])
    Archevolt.Benchmarks.BindingMeasurement.Run();
else if (args.Contains("--single-item", StringComparer.Ordinal))
    Archevolt.Benchmarks.SingleItemMeasurement.Run(args);
else if (args.Contains("--partition-matrix", StringComparer.Ordinal))
    Archevolt.Benchmarks.PartitionMeasurement.Run();
else if (args.Contains("--quick", StringComparer.Ordinal))
    Archevolt.Benchmarks.QuickMeasurement.Run();
else if (args.Contains("--matrix", StringComparer.Ordinal))
    Archevolt.Benchmarks.PerformanceMeasurement.Run();
else
    BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
