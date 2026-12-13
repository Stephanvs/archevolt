# Archevolt review follow-ups

All three changes are complete.

## World lifetime during binding

A world now counts a schedule as a borrower before invoking its first factory.
If a factory throws, binding releases the borrow. Otherwise, disposing the schedule
releases it. Factories can still read resources and bind nested schedules.
[Runtime tests](tests/Archevolt.Tests/ScheduleExecutionTests.cs) cover system and
condition factories, nested binding, recovery after failure, and final disposal.

## Generated identifiers

System wrappers use numbered arguments and qualify calls with the declaring type.
Generated rows choose a private field prefix that no public alias uses.
[Consumer tests](tests/Archevolt.Generators.Tests/GeneratorTests.cs) compile and run
callbacks with names such as `run` and queries with aliases such as `_row` and `__row`.
They check component values in scalar, inlined, and SIMD-capable builds.

## Schedule binding measurements

The [planner](shared/Scheduling/SchedulePlanner.cs) reuses the explicit dependency
paths for command barriers. It recomputes paths only if conflict edges changed
the graph and a system emits commands.

For each of the twelve cases, the serialized public plan had the same SHA-256 hash
before and after the change. The hash covers node order, batches, steps, edges,
diagnostics, and the input fingerprint.
A [separate test](tests/Archevolt.Tests/SchedulePlannerTests.cs) checks barriers
through an implicit conflict followed by an explicit dependency.

Median binding time fell in all six chains. The independent schedules had overlapping
timing ranges. Every case saved one square Boolean matrix per bind.

| Systems | Graph | Producers | Before, µs | After, µs | Before, bytes | After, bytes |
| ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 32 | independent | 0 | 80.9 [79.5, 121.8] | 84.5 [78.5, 100.6] | 37312 | 36248 |
| 32 | independent | 1 | 74.4 [70.2, 115.8] | 78.5 [70.3, 109.6] | 46712 | 45648 |
| 32 | chain | 0 | 57.3 [56.7, 80.4] | 45.2 [41.3, 48.0] | 41464 | 40400 |
| 32 | chain | 1 | 60.9 [57.4, 73.8] | 45.7 [42.0, 48.6] | 52040 | 50976 |
| 128 | independent | 0 | 949.4 [896.6, 1187.2] | 920.5 [896.7, 1033.9] | 182512 | 166088 |
| 128 | independent | 1 | 1042.0 [902.2, 1515.2] | 1021.4 [887.3, 1031.7] | 191912 | 175488 |
| 128 | chain | 0 | 2399.4 [2097.5, 4126.3] | 1190.8 [1122.2, 1343.9] | 198664 | 182240 |
| 128 | chain | 1 | 2149.7 [2093.6, 2914.5] | 1171.6 [1124.5, 1379.0] | 212696 | 196272 |
| 512 | independent | 0 | 13709.9 [13396.6, 18092.0] | 13867.5 [13371.2, 17344.6] | 1323040 | 1060856 |
| 512 | independent | 1 | 13715.6 [13529.0, 16541.8] | 13403.9 [13320.3, 16319.9] | 1332440 | 1070256 |
| 512 | chain | 0 | 125720.0 [123252.5, 138172.4] | 64882.7 [62762.1, 72291.2] | 1386904 | 1124720 |
| 512 | chain | 1 | 126640.7 [123343.9, 162796.2] | 69804.6 [63110.0, 80721.2] | 1414760 | 1152576 |

### Reproduce the comparison

Build revisions `ada68a0` and `d7a7438` separately. Run the following in each checkout.

```powershell
dotnet build benchmarks/Archevolt.Benchmarks -c Release
$env:DOTNET_TieredCompilation = "0"
dotnet artifacts/bin/Archevolt.Benchmarks/release/Archevolt.Benchmarks.dll --binding
```

Measured on an AMD Ryzen 9 5950X with Windows x64, .NET SDK 11.0.101 and runtime
11.0.1. The initial unpinned runs varied widely, so the table uses five pairs of
fresh processes pinned to logical processor 12, alternating which build ran first.
Each timing cell shows the median of the five process medians and the range in brackets.

The [benchmark](benchmarks/Archevolt.Benchmarks/BindingMeasurement.cs) warms up
once and measures seven batches of 128, 8, or 1 binds for 32, 128, or 512 systems.
It measures elapsed time and calling-thread allocations inside `BoundSchedule.Bind`.
Descriptor construction, disposal, and plan hashing are outside the timed interval.
When present, the first system declares command access.
