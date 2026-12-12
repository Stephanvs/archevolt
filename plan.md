# Archevolt review follow-ups

## 1. Protect the world while a schedule binds

A custom `SystemFactory` can call `world.Dispose()` and return a valid body.
In a local reproduction, [BoundSchedule.Bind](src/Archevolt/Execution/BoundSchedule.cs)
succeeded, then the first `Run()` threw `ObjectDisposedException`.
The world registers the schedule only after [SystemInstance](src/Archevolt/Systems/Systems.cs) has invoked the factories.

Define which operations a factory can perform on its world. At minimum, block disposal
until binding finishes. Decide whether factories may inspect resources or bind another
schedule before reusing the execution guard, which would block those operations too.

Test both system and condition factories. Verify that a failed bind releases its hold,
that a later bind can run, and that disposing the last schedule permits world disposal.

## 2. Keep generated identifiers separate from user names

Two valid C# names caused compiler errors in generated files during the review.

- An `[EcsSystem]` method with a `scoped Res<Frame> run` parameter conflicts with
  the generated execution token in [SystemGeneration.cs](src/Archevolt.Generators/SystemGeneration.cs).
  The compiler reports CS0136 and CS0841.
- A query with `Read<Position>(Name = "_row")` conflicts with the private row index in
  [QueryGeneration.cs](src/Archevolt.Generators/QueryGeneration.cs). The compiler reports CS0102.

Generate internal names independently of parameter names. Preserve public query aliases
by choosing unused names for private fields. Check the same names in scalar callbacks,
inlined callbacks, and SIMD kernels. Compile and run consumers that use the colliding
names and verify the resulting component values.

## 3. Measure planning cost for large schedules

[SchedulePlanner.Plan](shared/Scheduling/SchedulePlanner.cs) computes graph reachability
twice. The second pass clones a square matrix and computes paths for command barriers,
even when no system emits commands. The nested loops can take cubic time on dense graphs.
The cost in real schedules is unmeasured.

Benchmark binding with 32, 128, and 512 systems in independent and chained schedules.
Include a command producer in half the cases. Compare elapsed time and allocated bytes
with a version that skips the second pass when there are no producers. Keep the change
only if it improves binding and preserves order, barriers, diagnostics, and fingerprints.
