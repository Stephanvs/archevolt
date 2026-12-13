using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Archevolt.Scheduling;

namespace Archevolt.Benchmarks;

internal static class BindingMeasurement
{
    private sealed class EmptyBody : SystemBody
    {
        protected override void Run(SystemRun run) { }
    }

    internal static void Run()
    {
        Console.WriteLine("systems,graph,commands,us_per_bind,bytes_per_bind,plan_sha256");
        foreach (int count in new[] { 32, 128, 512 })
            foreach (bool chain in new[] { false, true })
                foreach (bool commands in new[] { false, true })
                    Measure(count, chain, commands);
    }

    private static void Measure(int count, bool chain, bool commands)
    {
        using var world = new WorldBuilder().Build();
        var systems = new SystemDescriptor[count];
        for (int i = 0; i < count; i++)
        {
            var builder = SystemDescriptor.Create($"node{i}", static _ => new EmptyBody());
            if (commands && i == 0) builder.Commands();
            systems[i] = builder.Build();
        }
        EdgeInput[] edges = chain ? Enumerable.Range(1, count - 1).Select(i => new EdgeInput(i - 1, i)).ToArray() : [];
        string digest;
        using (var schedule = BoundSchedule.Bind(world, systems, edges))
            digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(schedule.Plan)));

        int repetitions = count switch { 32 => 128, 128 => 8, _ => 1 };
        var times = new double[7];
        long bytes = 0;
        for (int sample = -1; sample < times.Length; sample++)
        {
            long ticks = 0;
            long allocated = 0;
            for (int i = 0; i < repetitions; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                using var schedule = BoundSchedule.Bind(world, systems, edges);
                ticks += Stopwatch.GetTimestamp() - start;
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            if (sample < 0) continue;
            times[sample] = ticks * (1_000_000d / Stopwatch.Frequency) / repetitions;
            bytes += allocated;
        }
        Array.Sort(times);
        string graph = chain ? "chain" : "independent";
        Console.WriteLine(FormattableString.Invariant($"{count},{graph},{commands},{times[times.Length / 2]:F3},{bytes / times.Length / repetitions},{digest}"));
    }
}
