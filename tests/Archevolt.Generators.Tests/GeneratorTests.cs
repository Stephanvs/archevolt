using System.Reflection;
using System.Runtime.Loader;
using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Archevolt.Generators.Tests;

[Trait("Category", "Generator")]
public sealed class GeneratorTests
{
    [Theory]
    [InlineData("Each", false, 1)]
    [InlineData("Each(Partitioned = false)", false, 1)]
    [InlineData("Each(Partitioned = true)", true, 4)]
    public void Each_partitioning_requires_explicit_opt_in(string attribute, bool requireOverlap, int expectedThreads)
    {
        var assembly = CompileAndLoad($$"""
            using Archevolt;
            using System;
            using System.Collections.Concurrent;
            using System.Threading;
            [Component] public readonly record struct Position(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            public static partial class Systems
            {
                public static readonly ConcurrentDictionary<int, byte> Threads = new();
                public static readonly Barrier Together = new(4);
                public static bool RequireOverlap;
                public static int Calls;
                [{{attribute}}]
                public static void Increment(scoped ref Position position)
                {
                    bool firstOnThread = Threads.TryAdd(Environment.CurrentManagedThreadId, 0);
                    if (RequireOverlap && firstOnThread && !Together.SignalAndWait(TimeSpan.FromSeconds(10)))
                        throw new InvalidOperationException("The requested partitions did not overlap.");
                    Interlocked.Increment(ref Calls);
                    position = new(position.Value + 1);
                }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Increment))] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    Systems.RequireOverlap = {{(requireOverlap ? "true" : "false")}};
                    using var world = new WorldBuilder().UseParallelExecution(4).AddModule(Game.Module).Build();
                    var entities = new Entity[10000];
                    for (int index = 0; index < entities.Length; index++) entities[index] = world.Spawn(new Particle(new(index)));
                    using var simulation = Simulation.Create(world); simulation.Run();
                    if (Systems.Calls != entities.Length) return -1;
                    for (int index = 0; index < entities.Length; index++) if (world.Get<Position>(entities[index]).Value != index + 1) return -2;
                    return Systems.Threads.Count;
                }
            }
            """);
        Execute(assembly).Should().Be(expectedThreads);
    }

    [Theory]
    [InlineData("EachBlock", false, 1)]
    [InlineData("EachBlock(Partitioned = false)", false, 1)]
    [InlineData("EachBlock(Partitioned = true)", true, 4)]
    public void EachBlock_partitioning_requires_explicit_opt_in(string attribute, bool requireOverlap, int expectedThreads)
    {
        var assembly = CompileAndLoad($$"""
            using Archevolt;
            using System;
            using System.Collections.Concurrent;
            using System.Threading;
            [Component] public readonly record struct Position(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            public static partial class Systems
            {
                public static readonly ConcurrentDictionary<int, byte> Threads = new();
                public static readonly Barrier Together = new(4);
                public static bool RequireOverlap;
                public static int Rows;
                [{{attribute}}]
                public static void Increment(scoped Span<Position> positions)
                {
                    bool firstOnThread = Threads.TryAdd(Environment.CurrentManagedThreadId, 0);
                    if (RequireOverlap && firstOnThread && !Together.SignalAndWait(TimeSpan.FromSeconds(10)))
                        throw new InvalidOperationException("The requested partitions did not overlap.");
                    Interlocked.Add(ref Rows, positions.Length);
                    for (int index = 0; index < positions.Length; index++) positions[index] = new(positions[index].Value + 1);
                }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Increment))] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    Systems.RequireOverlap = {{(requireOverlap ? "true" : "false")}};
                    using var world = new WorldBuilder().UseParallelExecution(4).AddModule(Game.Module).Build();
                    var entities = new Entity[10000];
                    for (int index = 0; index < entities.Length; index++) entities[index] = world.Spawn(new Particle(new(index)));
                    using var simulation = Simulation.Create(world); simulation.Run();
                    if (Systems.Rows != entities.Length) return -1;
                    for (int index = 0; index < entities.Length; index++) if (world.Get<Position>(entities[index]).Value != index + 1) return -2;
                    return Systems.Threads.Count;
                }
            }
            """);
        Execute(assembly).Should().Be(expectedThreads);
    }

    [Fact]
    public void Generated_declarations_preserve_global_file_block_and_nested_namespaces()
    {
        const string declarations = """
            [Archevolt.Component] public readonly record struct Position(int Value);
            [Archevolt.Bundle] public readonly partial record struct Particle(Position Position);
            [Archevolt.Query, Archevolt.Write<Position>] public readonly ref partial struct Moving { }
            public static partial class Systems
            {
                [Archevolt.EcsSystem] private static void Increment(scoped Moving moving)
                { foreach (var row in moving) row.Position = new(row.Position.Value + 1); }
            }
            [Archevolt.EcsModule, Archevolt.IncludeSystems(typeof(Systems)), Archevolt.IncludeBundle<Particle>]
            public static partial class Game { }
            [Archevolt.Schedule, Archevolt.Run(typeof(Systems), "Increment")] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new Archevolt.WorldBuilder().AddModule(Game.Module).Build();
                    var entity = world.Spawn(new Particle(new(10)));
                    using var schedule = Simulation.Create(world); schedule.Run();
                    return world.Get<Position>(entity).Value;
                }
            }
            """;
        var assembly = CompileAndLoad(declarations, "namespace File;\n" + declarations,
            "namespace Block {\n" + declarations + "\n}",
            "namespace @class { public static partial class Outer {\n" + declarations + "\n} }");
        foreach (var type in new[] { "Acceptance", "File.Acceptance", "Block.Acceptance", "class.Outer+Acceptance" })
            Execute(assembly, type).Should().Be(11);
    }

    [Fact]
    public void Optional_reads_and_change_filters_observe_independent_system_intervals()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Component, TrackChanges] public readonly record struct Position(int Value);
            [Component] public readonly record struct Velocity(int Value);
            [Bundle] public readonly partial record struct Single(Position Position);
            [Bundle] public readonly partial record struct Pair(Position Position, Velocity Velocity);
            [Query, Read<Position>, Optional<Velocity>, Changed<Position>] public readonly ref partial struct Changes { }
            public static partial class Systems
            {
                public static int Count, Sum;
                [EcsSystem] public static void Observe(scoped Changes changes)
                { foreach (var row in changes) { Count++; Sum += row.Position.Value + (row.HasVelocity ? row.Velocity.Value : 0); } }
                [Each] public static void Write(scoped ref Position position) => position = new(position.Value + 1);
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Single>, IncludeBundle<Pair>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Observe))] public partial class Observer { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Write))] public partial class Writer { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    world.Spawn(new Single(new(1))); world.Spawn(new Pair(new(2), new(10)));
                    using var observer = Observer.Create(world); using var writer = Writer.Create(world);
                    observer.Run(); observer.Run();
                    if (Systems.Count != 2 || Systems.Sum != 13) return -1;
                    writer.Run(); writer.Run(); observer.Run();
                    return Systems.Count * 100 + Systems.Sum;
                }
            }
            """);
        Execute(assembly).Should().Be(430);
    }

    [Fact]
    public void Semantic_aliases_allow_components_with_the_same_simple_name()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            using FirstPosition = First.Position;
            namespace First { [Component] public readonly record struct Position(int Value); }
            namespace Second { [Component] public readonly record struct Position(int Value); }
            [Bundle] public readonly partial record struct Pair(FirstPosition First, Second.Position Second);
            [Query, Read<FirstPosition>(Name = "First"), Read<Second.Position>(Name = "Second")] public readonly ref partial struct Both { }
            public static partial class Systems
            {
                public static int Sum;
                [EcsSystem] public static void Read(scoped Both rows) { foreach (var row in rows) Sum += row.First.Value + row.Second.Value; }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Pair>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Read))] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build(); world.Spawn(new Pair(new(5), new(7)));
                    using var simulation = Simulation.Create(world); simulation.Run(); return Systems.Sum;
                }
            }
            """);
        Execute(assembly).Should().Be(12);
    }

    [Fact]
    public void Query_aliases_keep_their_public_names_when_they_match_private_row_fields()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Component, TrackChanges] public readonly record struct Position(int Value);
            [Component] public readonly record struct Velocity(int Value);
            [Component] public readonly record struct Offset(int Value);
            [Query, Write<Position>(Name = "_row"), Optional<Velocity>(Name = "__row"), Read<Offset>(Name = "_value0")]
            public readonly ref partial struct Moving;
            public static partial class Systems
            {
                public static Entity Seen;
                [EcsSystem] public static void Move(scoped Moving moving)
                {
                    foreach (var row in moving)
                    {
                        Seen = row.Entity;
                        row._row = new(row._row.Value + (row.Has__row ? row.__row.Value : 0) + row._value0.Value);
                    }
                }
            }
            [EcsModule, IncludeSystems(typeof(Systems))] public static partial class Game;
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var entity = world.Spawn();
                    world.Insert(entity, new Position(7));
                    world.Insert(entity, new Offset(1));
                    using var schedule = BoundSchedule.Bind(world, Systems.Move_Descriptor);
                    schedule.Run();
                    world.Insert(entity, new Velocity(3));
                    schedule.Run();
                    return Systems.Seen == entity ? world.Get<Position>(entity).Value : -1;
                }
            }
            """);
        Execute(assembly).Should().Be(12);
    }

    [Fact]
    public void Message_resources_and_local_state_bind_independent_parameter_slots()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Message] public readonly record struct Ping(int Value);
            [Resource] public readonly record struct Total(int Value);
            public static partial class Systems
            {
                [EcsSystem] public static void Produce(scoped Local<int> sequence, scoped MessageWriter<Ping> writer)
                { sequence.Value++; writer.Send(new Ping(sequence.Value)); }
                [EcsSystem] public static void Consume(scoped MessageReader<Ping> reader, scoped ResMut<Total> total)
                { foreach (var message in reader) total.Value = new Total(total.Value.Value + message.Value); }
            }
            [EcsModule, IncludeSystems(typeof(Systems))] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Produce), Order = 0),
             Run(typeof(Systems), nameof(Systems.Consume), Order = 1, AfterOwner = typeof(Systems), After = nameof(Systems.Produce))]
            public partial class Simulation { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Consume))] public partial class OtherReader { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build(); world.InsertResource(new Total(0));
                    using var schedule = Simulation.Create(world); schedule.Run(); schedule.Run();
                    if (world.GetResource<Total>().Value != 3) return -1;
                    using var other = OtherReader.Create(world); other.Run(); return world.GetResource<Total>().Value;
                }
            }
            """);
        Execute(assembly).Should().Be(6);
    }

    [Fact]
    public void Generated_schedules_preserve_instance_keys_ordinals_and_explicit_edges()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            public static partial class Systems
            {
                public static int Result;
                [EcsSystem] public static void Step(scoped Local<int> local) { local.Value++; Result = Result * 10 + local.Value; }
            }
            [EcsModule, IncludeSystems(typeof(Systems))] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Step), Instance = "first", Order = 0, After = "second"),
             Run(typeof(Systems), nameof(Systems.Step), Instance = "second", Order = 1)] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build(); using var simulation = Simulation.Create(world);
                    if (simulation.Plan.NodeOrder[0] != 1) return -1;
                    simulation.Run(); simulation.Run(); return Systems.Result;
                }
            }
            """);
        Execute(assembly).Should().Be(1122);
    }

    [Fact]
    public void Readonly_conditions_keep_the_skipped_body_change_cursor_and_private_invocation()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Component, TrackChanges] public readonly record struct Position(int Value);
            [Resource] public readonly record struct Enabled(bool Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            [Query, Read<Position>, Changed<Position>] public readonly ref partial struct Changes { }
            public static partial class Systems
            {
                public static int Seen;
                [RunCondition] private static bool EnabledNow(scoped Res<Enabled> enabled, scoped Local<int> evaluations)
                { evaluations.Value++; return enabled.Value.Value && evaluations.Value >= 2; }
                [EcsSystem] public static void Observe(scoped Changes changes) { foreach (var row in changes) Seen += row.Position.Value; }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Observe), ConditionOwner = typeof(Systems), Condition = "EnabledNow")]
            public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build(); world.InsertResource(new Enabled(false));
                    var entity = world.Spawn(new Particle(new(1))); using var simulation = Simulation.Create(world); simulation.Run();
                    world.Insert(entity, new Position(7)); world.InsertResource(new Enabled(true)); simulation.Run(); simulation.Run();
                    return Systems.Seen;
                }
            }
            """);
        Execute(assembly).Should().Be(7);
    }

    [Fact]
    public void Commands_publish_spawned_bundles_before_explicitly_ordered_queries()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Component, TrackChanges] public readonly record struct Position(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            [Query, Read<Position>, Added<Position>] public readonly ref partial struct AddedRows { }
            public static partial class Systems
            {
                public static int Seen;
                [EcsSystem] public static void Spawn(scoped Commands commands, scoped Local<int> sequence)
                { sequence.Value++; commands.Spawn(new Particle(new Position(sequence.Value))); }
                [EcsSystem] public static void Observe(scoped AddedRows rows) { foreach (var row in rows) Seen += row.Position.Value; }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Spawn), Order = 0),
             Run(typeof(Systems), nameof(Systems.Observe), Order = 1, AfterOwner = typeof(Systems), After = nameof(Systems.Spawn))]
            public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build(); using var simulation = Simulation.Create(world);
                    simulation.Run(); simulation.Run(); return Systems.Seen;
                }
            }
            """);
        Execute(assembly).Should().Be(3);
    }

    [Fact]
    public void Stages_and_sets_expand_to_dependency_edges_before_conflict_planning()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            public static partial class Systems
            {
                public static int Order;
                [EcsSystem] public static void First() => Order = Order * 10 + 1;
                [EcsSystem] public static void Second() => Order = Order * 10 + 2;
                [EcsSystem] public static void Third() => Order = Order * 10 + 3;
            }
            [EcsModule, IncludeSystems(typeof(Systems))] public static partial class Game { }
            [Schedule, Stage("update", Order = 0), Stage("finish", Order = 1), SystemSet("early", Order = 0), SystemSet("late", Order = 1),
             Run(typeof(Systems), nameof(Systems.Third), Order = 0, Stage = "finish", Set = "late"),
             Run(typeof(Systems), nameof(Systems.Second), Order = 1, Stage = "update", Set = "late"),
             Run(typeof(Systems), nameof(Systems.First), Order = 2, Stage = "update", Set = "early")]
            public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build(); using var simulation = Simulation.Create(world);
                    simulation.Run(); return Systems.Order;
                }
            }
            """);
        Execute(assembly).Should().Be(123);
    }

    [Fact]
    public void Optional_resources_and_managed_resources_use_their_declared_capabilities()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Resource] public readonly record struct OptionalValue(int Value);
            [Resource] public sealed class Owner { public int Value; }
            public static partial class Systems
            {
                [EcsSystem] public static void Read(scoped OptionalRes<OptionalValue> optional, scoped ManagedRes<Owner> owner)
                { owner.Value.Value += optional.HasValue ? optional.Value.Value : 1; }
            }
            [EcsModule, IncludeSystems(typeof(Systems))] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Read))] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build(); var owner = new Owner(); world.InsertResource(owner);
                    using var simulation = Simulation.Create(world); simulation.Run(); world.InsertResource(new OptionalValue(7)); simulation.Run();
                    world.RemoveResource<OptionalValue>(); simulation.Run(); return owner.Value;
                }
            }
            """);
        Execute(assembly).Should().Be(9);
    }

    [Fact]
    public void Included_modules_and_removed_readers_register_component_only_capabilities()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Component] public readonly record struct Position(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            public static partial class Systems
            {
                public static int Seen;
                [ EcsSystem ] public static void Read(scoped RemovedComponents<Position> removed) { foreach (var removal in removed) Seen++; }
            }
            [EcsModule, IncludeBundle<Particle>] public static partial class BaseGame { }
            [EcsModule, IncludeModule(typeof(BaseGame)), IncludeSystems(typeof(Systems))] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Read))] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build(); var entity = world.Spawn(new Particle(new(4)));
                    using var simulation = Simulation.Create(world); world.Remove<Position>(entity); simulation.Run(); simulation.Run(); return Systems.Seen;
                }
            }
            """);
        Execute(assembly).Should().Be(1);
    }

    [Fact]
    public void Referenced_assembly_private_systems_use_exported_descriptors_and_access_metadata()
    {
        var library = Generate("""
            using Archevolt;
            namespace Library;
            [Component] public readonly record struct Position(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            public static partial class Systems
            {
                [Each] private static void Hidden(scoped ref Position position) => position = new(position.Value + 1);
                [RunCondition] private static bool Enabled() => true;
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            """);
        library.Diagnostics.Should().BeEmpty();
        using var stream = new MemoryStream();
        var emission = library.Output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        emission.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var reference = MetadataReference.CreateFromImage(stream.ToArray());
        stream.Position = 0;
        AssemblyLoadContext.Default.LoadFromStream(stream);
        var consumer = GenerateCore(["""
            using Archevolt;
            using Library;
            [Schedule, Run(typeof(Systems), "Hidden", Condition = "Enabled")] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build(); var entity = world.Spawn(new Particle(new(10)));
                    using var simulation = Simulation.Create(world); simulation.Run(); return world.Get<Position>(entity).Value;
                }
            }
            """], [reference]);
        consumer.Diagnostics.Should().BeEmpty();
        Execute(LoadCompilation(consumer.Output)).Should().Be(11);

        var invalid = GenerateCore(["""
            using Archevolt;
            [Schedule, Run(typeof(Library.Systems), "Enabled")] public partial class Simulation { }
            """], [reference]);
        invalid.Diagnostics.Select(static diagnostic => diagnostic.Id).Should().Contain("AV007");
    }

    [Fact]
    public void Unrelated_method_edits_preserve_equatable_generated_query_models()
    {
        var result = Generate("""
            using Archevolt;
            [Component] public readonly record struct Position(int Value);
            [Query, Read<Position>] public readonly ref partial struct Moving { }
            public static class Other { public static int Value() => 1; }
            """);
        var original = result.Input.SyntaxTrees.Single();
        var replacement = CSharpSyntaxTree.ParseText(original.GetText(TestContext.Current.CancellationToken).ToString().Replace("=> 1", "=> 2"),
            (CSharpParseOptions)original.Options, cancellationToken: TestContext.Current.CancellationToken);
        var modified = result.Input.ReplaceSyntaxTree(original, replacement);
        var driver = result.Driver.RunGeneratorsAndUpdateCompilation(modified, out _, out var diagnostics, TestContext.Current.CancellationToken);
        diagnostics.Should().BeEmpty();
        driver.GetRunResult().Results.Single().TrackedSteps["QueryAttributeModel"].SelectMany(static step => step.Outputs)
            .Select(static output => output.Reason).Should().OnlyContain(static reason => reason == IncrementalStepRunReason.Unchanged || reason == IncrementalStepRunReason.Cached);
    }

    [Fact]
    public void Each_moves_100000_entities_and_refreshes_membership_after_tag_changes()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Component] public readonly record struct Position(int Value);
            [Component] public readonly record struct Velocity(int Value);
            [Component] public readonly struct Frozen { }
            [Bundle] public readonly partial record struct Particle(Position Position, Velocity Velocity);
            public static partial class Motion
            {
                [Each, Without<Frozen>]
                private static void Integrate(scoped ref Position position, scoped in Velocity velocity) => position = new(position.Value + velocity.Value);
            }
            [EcsModule, IncludeSystems(typeof(Motion)), IncludeBundle<Particle>]
            public static partial class Game { }
            [Schedule, Run(typeof(Motion), "Integrate", Order = 0)]
            public sealed partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var entities = new Entity[100000];
                    for (int i = 0; i < entities.Length; i++) entities[i] = world.Spawn(new Particle(new(i), new(2)));
                    using var simulation = Simulation.Create(world);
                    simulation.Run();
                    for (int i = 0; i < entities.Length; i++) if (world.Get<Position>(entities[i]).Value != i + 2) return -1;
                    world.Insert(entities[0], new Frozen());
                    simulation.Run();
                    if (world.Get<Position>(entities[0]).Value != 2 || world.Get<Position>(entities[99999]).Value != 100003) return -2;
                    world.Remove<Frozen>(entities[0]);
                    simulation.Run();
                    return world.Get<Position>(entities[0]).Value + world.Get<Position>(entities[99999]).Value;
                }
            }
            """);
        Execute(assembly).Should().Be(100009);
    }

    [Fact]
    public void EachBlock_moves_every_block_and_skips_excluded_archetypes()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            using System;
            [Component] public readonly record struct Position(int Value);
            [Component] public readonly record struct Velocity(int Value);
            [Component] public readonly struct Frozen { }
            [Component] public readonly struct Marked { }
            [Bundle] public readonly partial record struct Particle(Position Position, Velocity Velocity);
            public static partial class Motion
            {
                public static int Blocks;
                [EachBlock, Without<Frozen>]
                private static void Integrate(scoped Span<Position> positions, scoped ReadOnlySpan<Velocity> velocities)
                {
                    Blocks++;
                    for (int i = 0; i < positions.Length; i++) positions[i] = new(positions[i].Value + velocities[i].Value);
                }
            }
            [EcsModule, IncludeSystems(typeof(Motion)), IncludeBundle<Particle>, IncludeComponent<Marked>] public static partial class Game { }
            [Schedule, Run(typeof(Motion), "Integrate")] public sealed partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var entities = new Entity[10000];
                    for (int i = 0; i < entities.Length; i++) entities[i] = world.Spawn(new Particle(new(i), new(i % 7 + 1)));
                    world.Insert(entities[5000], new Frozen());
                    world.Insert(entities[7000], new Marked());
                    using var simulation = Simulation.Create(world); simulation.Run();
                    if (Motion.Blocks != 2) return -1;
                    if (world.Get<Position>(entities[5000]).Value != 5000) return -2;
                    int checksum = 0;
                    for (int i = 0; i < entities.Length; i++) checksum += world.Get<Position>(entities[i]).Value;
                    return checksum;
                }
            }
            """);
        Execute(assembly).Should().Be(50034991);
    }

    [Theory]
    [InlineData("EachBlock", 2)]
    [InlineData("EachBlock(Partitioned = true)", 5)]
    public void EachBlock_skips_retained_empty_tables_and_splits_partitions_at_table_boundaries(string attribute, int expectedCalls)
    {
        var assembly = CompileAndLoad($$"""
            using Archevolt;
            using System;
            using System.Threading;
            [Component] public readonly record struct Position(int Value);
            [Component] public readonly record struct Velocity(int Value);
            [Component] public readonly struct Marked { }
            [Component] public readonly struct Other { }
            [Bundle] public readonly partial record struct Particle(Position Position, Velocity Velocity);
            public static partial class Motion
            {
                public static int Calls, Rows, Failure;
                [{{attribute}}]
                public static void Integrate(scoped Span<Position> positions, scoped ReadOnlySpan<Velocity> velocities, scoped EntityColumn entities)
                {
                    Interlocked.Increment(ref Calls);
                    Interlocked.Add(ref Rows, positions.Length);
                    if (positions.Length == 0) Interlocked.CompareExchange(ref Failure, -1, 0);
                    if (velocities.Length != positions.Length || entities.Length != positions.Length) Interlocked.CompareExchange(ref Failure, -2, 0);
                    for (int i = 0; i < positions.Length; i++) positions[i] = new(positions[i].Value + velocities[i].Value);
                }
            }
            [EcsModule, IncludeSystems(typeof(Motion)), IncludeBundle<Particle>, IncludeComponent<Marked>, IncludeComponent<Other>] public static partial class Game { }
            [Schedule, Run(typeof(Motion), nameof(Motion.Integrate))] public sealed partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().UseParallelExecution(4).AddModule(Game.Module).Build();
                    var entities = new Entity[80500];
                    for (int i = 0; i < entities.Length; i++) entities[i] = world.Spawn(new Particle(new(i), new(i % 7 + 1)));
                    for (int i = 30000; i < 30500; i++) world.Insert(entities[i], new Marked());
                    for (int i = 30500; i < entities.Length; i++) world.Insert(entities[i], new Other());
                    for (int i = 30000; i < 30500; i++) world.Despawn(entities[i]);
                    using var simulation = Simulation.Create(world); simulation.Run();
                    if (Motion.Failure != 0) return Motion.Failure;
                    if (Motion.Rows != 80000) return -3;
                    for (int i = 0; i < entities.Length; i++)
                        if ((i < 30000 || i >= 30500) && world.Get<Position>(entities[i]).Value != i + i % 7 + 1) return -4;
                    return Motion.Calls;
                }
            }
            """);
        Execute(assembly).Should().Be(expectedCalls);
    }

    [Fact]
    public void System_and_condition_arguments_cannot_shadow_their_generated_wrappers()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Resource] public readonly record struct Delta(int Value);
            [Component] public readonly record struct Position(int Value);
            [Query, Write<Position>] public readonly ref partial struct Positions;
            public static partial class Systems
            {
                [RunCondition] public static bool Evaluate(scoped Res<Delta> run) => run.Value.Value > 0;
                [EcsSystem] public static void Run(scoped Res<Delta> run, scoped Positions _query0)
                {
                    foreach (var row in _query0) row.Position = new(row.Position.Value + run.Value.Value);
                }
            }
            [EcsModule, IncludeSystems(typeof(Systems))] public static partial class Game;
            [Schedule, Run(typeof(Systems), "Run", Condition = "Evaluate")] public partial class Simulation;
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var entity = world.Spawn();
                    world.Insert(entity, new Position(7));
                    world.InsertResource(new Delta(5));
                    using var simulation = Simulation.Create(world);
                    simulation.Run();
                    world.InsertResource(new Delta(-1));
                    simulation.Run();
                    return world.Get<Position>(entity).Value;
                }
            }
            """);
        Execute(assembly).Should().Be(12);
    }

    [Theory]
    [InlineData("block", "Move")]
    [InlineData("cursor", "Move")]
    [InlineData("run", "Move")]
    [InlineData("_resource0", "Move")]
    [InlineData("Move", "Move")]
    [InlineData("__argument0", "Run")]
    [InlineData("delta", "__argument1")]
    public void EachBlock_capability_names_do_not_collide_with_generated_locals(string parameterName, string methodName)
    {
        var assembly = CompileAndLoad($$"""
            using Archevolt;
            using System;
            [Component] public readonly record struct Position(int Value);
            [Resource] public readonly record struct Delta(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            public static partial class Systems
            {
                [EachBlock] public static void {{methodName}}(scoped Span<Position> positions, scoped Res<Delta> {{parameterName}})
                {
                    for (int i = 0; i < positions.Length; i++) positions[i] = new(positions[i].Value + {{parameterName}}.Value.Value);
                }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>, IncludeResource<Delta>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.{{methodName}}))] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    world.InsertResource(new Delta(5));
                    var entity = world.Spawn(new Particle(new(7)));
                    using var simulation = Simulation.Create(world);
                    simulation.Run();
                    return world.Get<Position>(entity).Value;
                }
            }
            """);
        Execute(assembly).Should().Be(12);
    }

    [Fact]
    public void EachBlock_writable_tracked_spans_mark_every_row_changed_and_readonly_spans_mark_none()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            using System;
            [Component, TrackChanges] public readonly record struct Position(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            [Query, Read<Position>, Changed<Position>] public readonly ref partial struct Changes { }
            public static partial class Systems
            {
                public static int Seen;
                [EachBlock] public static void Touch(scoped Span<Position> positions) { }
                [EachBlock] public static void Look(scoped ReadOnlySpan<Position> positions) { }
                [EcsSystem] public static void Observe(scoped Changes changes) { foreach (var row in changes) Seen++; }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Touch))] public partial class Toucher { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Look))] public partial class Looker { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Observe))] public partial class Observer { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    for (int i = 0; i < 1000; i++) world.Spawn(new Particle(new(i)));
                    using var toucher = Toucher.Create(world); using var looker = Looker.Create(world); using var observer = Observer.Create(world);
                    observer.Run(); Systems.Seen = 0;
                    looker.Run(); observer.Run();
                    if (Systems.Seen != 0) return -1;
                    toucher.Run(); observer.Run();
                    return Systems.Seen;
                }
            }
            """);
        Execute(assembly).Should().Be(1000);
    }

    [Fact]
    public void EachBlock_change_filters_skip_blocks_whose_table_has_no_change_since_the_last_run()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            using System;
            [Component, TrackChanges] public readonly record struct Position(int Value);
            [Component] public readonly struct Marked { }
            [Bundle] public readonly partial record struct Particle(Position Position);
            [Query, Write<Position>] public readonly ref partial struct Positions { }
            public static partial class Systems
            {
                public static int Blocks, Rows, Target;
                [Each, With<Marked>] public static void Nudge(scoped ref Position position) => position = new(position.Value + 1);
                [EcsSystem] public static void Poke(scoped Positions positions) { foreach (var row in positions) if (row.Entity.Index == Target) row.Position = new(-1); }
                [EachBlock, Changed<Position>] public static void Observe(scoped ReadOnlySpan<Position> positions) { Blocks++; Rows += positions.Length; }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>, IncludeComponent<Marked>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Nudge))] public partial class Nudger { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Poke))] public partial class Poker { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Observe))] public partial class Observer { }
            public static class Acceptance
            {
                static int Observed(BoundSchedule observer) { Systems.Blocks = Systems.Rows = 0; observer.Run(); return Systems.Blocks * 1000 + Systems.Rows; }
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var entities = new Entity[100];
                    for (int i = 0; i < entities.Length; i++) entities[i] = world.Spawn(new Particle(new(i)));
                    for (int i = 0; i < 10; i++) world.Insert(entities[i], default(Marked));
                    using var nudger = Nudger.Create(world); using var poker = Poker.Create(world); using var observer = Observer.Create(world);
                    if (Observed(observer) != 2100) return -1;
                    if (Observed(observer) != 0) return -2;
                    nudger.Run();
                    if (Observed(observer) != 1010) return -3;
                    Systems.Target = entities[50].Index;
                    poker.Run();
                    if (Observed(observer) != 1090) return -4;
                    // The moved row carries its change into a table whose summary predates the observer's last run.
                    nudger.Run();
                    world.Remove<Marked>(entities[0]);
                    if (Observed(observer) != 2100) return -5;
                    return Observed(observer);
                }
            }
            """);
        Execute(assembly).Should().Be(0);
    }

    [Fact]
    public void EachBlock_failure_preserves_partial_writes_and_marks_untouched_rows_changed()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            using System;
            [Component, TrackChanges] public readonly record struct Position(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            [Query, Read<Position>, Changed<Position>] public readonly ref partial struct Changes { }
            public static partial class Systems
            {
                public static int Seen;
                [EachBlock] public static void Fail(scoped Span<Position> positions)
                {
                    positions[0] = new(positions[0].Value + 1);
                    throw new InvalidOperationException("partial write");
                }
                [EcsSystem] public static void Observe(scoped Changes changes) { foreach (var row in changes) Seen++; }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Fail))] public partial class Writer { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Observe))] public partial class Observer { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var first = world.Spawn(new Particle(new(10)));
                    var second = world.Spawn(new Particle(new(20)));
                    using var writer = Writer.Create(world); using var observer = Observer.Create(world);
                    observer.Run(); Systems.Seen = 0;
                    try { writer.Run(); return -1; }
                    catch (AggregateException failure)
                    {
                        if (failure.InnerExceptions.Count != 1 ||
                            failure.InnerExceptions[0].InnerException is not InvalidOperationException { Message: "partial write" }) return -2;
                    }
                    if (world.Get<Position>(first).Value != 11 || world.Get<Position>(second).Value != 20) return -3;
                    observer.Run();
                    return Systems.Seen;
                }
            }
            """);
        Execute(assembly).Should().Be(2);
    }

    [Fact]
    public void EachBlock_writes_through_tracked_spans_reach_storage()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            using System;
            [Component, TrackChanges] public readonly record struct Position(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            [Query, Read<Position>, Changed<Position>] public readonly ref partial struct Changes { }
            public static partial class Systems
            {
                public static int Sum;
                [EachBlock] public static void Drift(scoped Span<Position> positions) { for (int i = 0; i < positions.Length; i++) positions[i] = new(positions[i].Value + 1); }
                [EcsSystem] public static void Observe(scoped Changes changes) { foreach (var row in changes) Sum += row.Position.Value; }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Drift))] public partial class Drifter { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Observe))] public partial class Observer { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    for (int i = 0; i < 1000; i++) world.Spawn(new Particle(new(i)));
                    using var drifter = Drifter.Create(world); using var observer = Observer.Create(world);
                    observer.Run(); Systems.Sum = 0;
                    drifter.Run(); observer.Run();
                    return Systems.Sum;
                }
            }
            """);
        Execute(assembly).Should().Be(500500);
    }

    [Fact]
    public void EachBlock_vector_body_matches_each_bit_for_bit()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            using System;
            using System.Runtime.InteropServices;
            using System.Runtime.Intrinsics;
            [Component] public readonly record struct Position(float X, float Y, float Z);
            [Component] public readonly record struct Velocity(float X, float Y, float Z);
            [Resource] public readonly record struct FrameTime(float Delta);
            [Bundle] public readonly partial record struct Particle(Position Position, Velocity Velocity);
            public static partial class Motion
            {
                [Each]
                public static void Row(scoped ref Position position, scoped in Velocity velocity, scoped Res<FrameTime> time)
                {
                    var delta = time.Value.Delta;
                    position = new Position(position.X + velocity.X * delta, position.Y + velocity.Y * delta, position.Z + velocity.Z * delta);
                }
                [EachBlock]
                public static void Block(scoped Span<Position> positions, scoped ReadOnlySpan<Velocity> velocities, scoped Res<FrameTime> time)
                {
                    var p = MemoryMarshal.Cast<Position, float>(positions);
                    var v = MemoryMarshal.Cast<Velocity, float>(velocities)[..p.Length];
                    var delta = time.Value.Delta;
                    var d = Vector256.Create(delta);
                    ref var pr = ref MemoryMarshal.GetReference(p);
                    ref var vr = ref MemoryMarshal.GetReference(v);
                    var i = 0;
                    for (; i <= p.Length - Vector256<float>.Count; i += Vector256<float>.Count)
                        (Vector256.LoadUnsafe(ref pr, (nuint)i) + Vector256.LoadUnsafe(ref vr, (nuint)i) * d).StoreUnsafe(ref pr, (nuint)i);
                    for (; i < p.Length; i++) p[i] += v[i] * delta;
                }
            }
            [EcsModule, IncludeSystems(typeof(Motion)), IncludeBundle<Particle>, IncludeResource<FrameTime>] public static partial class Game { }
            [Schedule, Run(typeof(Motion), nameof(Motion.Row))] public partial class RowMovement { }
            [Schedule, Run(typeof(Motion), nameof(Motion.Block))] public partial class BlockMovement { }
            public static class Acceptance
            {
                static World Populate(out Entity[] entities)
                {
                    var world = new WorldBuilder().AddModule(Game.Module).Build();
                    world.InsertResource(new FrameTime(1f / 60));
                    entities = new Entity[10001];
                    for (int i = 0; i < entities.Length; i++)
                        entities[i] = world.Spawn(new Particle(new(i * 0.001f, i * 0.5f, i % 13), new(1 + i * 0.001f, i % 101 * 0.1f, -(i % 17) * 0.3f)));
                    return world;
                }
                static bool Same(Position left, Position right) => BitConverter.SingleToInt32Bits(left.X) == BitConverter.SingleToInt32Bits(right.X) &&
                    BitConverter.SingleToInt32Bits(left.Y) == BitConverter.SingleToInt32Bits(right.Y) && BitConverter.SingleToInt32Bits(left.Z) == BitConverter.SingleToInt32Bits(right.Z);
                public static int Run()
                {
                    using var rowWorld = Populate(out var rowEntities);
                    using var blockWorld = Populate(out var blockEntities);
                    using var rows = RowMovement.Create(rowWorld); using var blocks = BlockMovement.Create(blockWorld);
                    for (int step = 0; step < 3; step++) { rows.Run(); blocks.Run(); }
                    for (int i = 0; i < rowEntities.Length; i++) if (!Same(rowWorld.Get<Position>(rowEntities[i]), blockWorld.Get<Position>(blockEntities[i]))) return -1;
                    return BitConverter.SingleToInt32Bits(blockWorld.Get<Position>(blockEntities[513]).X);
                }
            }
            """);
        Execute(assembly).Should().Be(BitConverter.SingleToInt32Bits(0.5886501f));
    }

    [Fact]
    public void EachBlock_entity_column_records_commands_per_row()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            using System;
            [Component] public readonly record struct Position(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            public static partial class Systems
            {
                [EachBlock]
                public static void Cull(scoped ReadOnlySpan<Position> positions, scoped EntityColumn entities, scoped Commands commands)
                {
                    for (int i = 0; i < positions.Length; i++) if (positions[i].Value % 3 == 0) commands.Despawn(entities[i]);
                }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Cull))] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var entities = new Entity[1000];
                    for (int i = 0; i < entities.Length; i++) entities[i] = world.Spawn(new Particle(new(i)));
                    using var simulation = Simulation.Create(world); simulation.Run();
                    int survivors = 0;
                    for (int i = 0; i < entities.Length; i++)
                    {
                        if (world.Contains(entities[i]) == (i % 3 == 0)) return -1;
                        if (world.Contains(entities[i])) survivors++;
                    }
                    return survivors;
                }
            }
            """);
        Execute(assembly).Should().Be(666);
    }

    [Fact]
    public void Named_query_rows_stamp_only_accessed_tracked_rows_and_report_their_entities_across_tables()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            using System.Collections.Generic;
            [Component, TrackChanges] public readonly record struct Position(int Value);
            [Component] public readonly record struct Velocity(int Value);
            [Component] public readonly struct Tag { }
            [Bundle] public readonly partial record struct Mover(Position Position, Velocity Velocity);
            [Bundle] public readonly partial record struct Still(Position Position);
            [Query, Write<Position>, Read<Velocity>] public readonly ref partial struct Movers { }
            [Query, Read<Position>, Changed<Position>] public readonly ref partial struct Changes { }
            public static partial class Systems
            {
                public static readonly List<Entity> Visited = new();
                public static int Count, Sum;
                [EcsSystem] public static void Step(scoped Movers movers)
                {
                    foreach (var row in movers)
                    {
                        Visited.Add(row.Entity);
                        if (row.Velocity.Value % 2 != 0) row.Position = new(row.Position.Value + row.Velocity.Value);
                    }
                }
                [EcsSystem] public static void Observe(scoped Changes changes) { foreach (var row in changes) { Count++; Sum += row.Position.Value; } }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Mover>, IncludeBundle<Still>, IncludeComponent<Tag>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Step))] public partial class Stepper { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Observe))] public partial class Observer { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var movers = new HashSet<Entity>();
                    for (int i = 1; i <= 6; i++)
                    {
                        var entity = world.Spawn(new Mover(new(10 * i), new(i)));
                        if (i % 3 == 0) world.Insert(entity, default(Tag));
                        movers.Add(entity);
                    }
                    world.Spawn(new Still(new(1000)));
                    using var stepper = Stepper.Create(world); using var observer = Observer.Create(world);
                    observer.Run();
                    Systems.Count = 0; Systems.Sum = 0;
                    stepper.Run(); observer.Run();
                    if (Systems.Visited.Count != 6 || !movers.SetEquals(Systems.Visited)) return -1;
                    return Systems.Count * 1000 + Systems.Sum;
                }
            }
            """);
        Execute(assembly).Should().Be(3099);
    }

    [Fact]
    public void Named_query_resources_and_nested_bundles_execute_the_plan_programming_model()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            using System.Numerics;
            namespace Game;
            [Component] public readonly record struct Position(Vector3 Value);
            [Component] public readonly record struct Velocity(Vector3 Value);
            [Component] public readonly struct Frozen { }
            [Resource] public readonly record struct FrameTime(float DeltaSeconds);
            [Bundle] public readonly partial record struct MotionBundle(Position Position, Velocity Velocity);
            [Bundle] public readonly partial record struct Particle(MotionBundle Motion);
            [Query, Write<Position>, Read<Velocity>, Without<Frozen>]
            public readonly ref partial struct Moving { }
            public static partial class Motion
            {
                [EcsSystem]
                public static void Integrate(scoped Moving moving, scoped Res<FrameTime> time)
                {
                    foreach (var row in moving) { ref var position = ref row.Position; position = position with { Value = position.Value + row.Velocity.Value * time.Value.DeltaSeconds }; }
                }
            }
            [EcsModule, IncludeSystems(typeof(Motion)), IncludeBundle<Particle>, IncludeResource<FrameTime>]
            public static partial class GameEcs { }
            [Schedule, Run(typeof(Motion), nameof(Motion.Integrate), Order = 0)] public sealed partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(GameEcs.Module).Build();
                    world.InsertResource(new FrameTime(0.5f));
                    var entity = world.Spawn(new Particle(new(new(Vector3.Zero), new(Vector3.UnitX))));
                    using var simulation = Simulation.Create(world); simulation.Run(); simulation.Run();
                    return (int)world.Get<Position>(entity).Value.X;
                }
            }
            """);
        Execute(assembly, "Game.Acceptance").Should().Be(1);
    }

    [Fact]
    public void Default_queries_reject_enumeration()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Component] public readonly record struct Position(int Value);
            [Query, Read<Position>] public readonly ref partial struct Moving { }
            public static class Acceptance
            {
                public static int Run()
                {
                    try { var query = default(Moving); query.GetEnumerator(); return 0; }
                    catch (System.InvalidOperationException) { return 1; }
                }
            }
            """);
        Execute(assembly).Should().Be(1);
    }

    [Theory]
    [InlineData("[Component] public readonly record struct Position(string Value);", "AV002")]
    [InlineData("[Query] public readonly ref struct Moving { }", "AV001")]
    [InlineData("[Component] public readonly record struct P(int Value); [Query, Read<P>, Write<P>] public readonly ref partial struct Moving { }", "AV003")]
    [InlineData("[Component] public readonly record struct P(int Value); [Query, Read<P>(Name = \"Row\")] public readonly ref partial struct Moving { }", "AV003")]
    [InlineData("[Component] public readonly record struct P(int Value); [Component] public readonly record struct Q(int Value); [Query, Read<Q>(Name = \"HasP\"), Optional<P>] public readonly ref partial struct Moving { }", "AV003")]
    [InlineData("[Component] public readonly record struct P(int Value); public static partial class S { [Each, Without<P>] public static void Run(scoped ref P value) {} }", "AV003")]
    [InlineData("[Component] public readonly record struct P(int Value); public static partial class S { [Each, Without<P>] public static void Run(Entity entity, scoped in P value) {} }", "AV003")]
    [InlineData("[Component] public readonly record struct P(int Value); [Query, Write<P>] public readonly ref partial struct Moving { } public static partial class S { [EcsSystem] public static void Run(scoped Moving a, scoped Moving b) {} }", "AV004")]
    [InlineData("[Component] public readonly record struct P(int Value); public static partial class S { [Each] public static void Run(P value) {} }", "AV005")]
    [InlineData("[Component] public readonly record struct P(int Value); [Query, Changed<P>] public readonly ref partial struct Moving { }", "AV006")]
    [InlineData("public static partial class S { } [Schedule, Run(typeof(S), \"Missing\")] public partial class ScheduleType { }", "AV007")]
    [InlineData("[Component] public readonly struct Tag { } [Query, Read<Tag>] public readonly ref partial struct Moving { }", "AV005")]
    [InlineData("[EcsModule, IncludeResource<int>] public static partial class Game { }", "AV002")]
    [InlineData("[Component] public readonly record struct P(int Value); [Bundle] public readonly partial record struct Invalid(P First, P Second);", "AV003")]
    [InlineData("[Component] public readonly record struct P(int Value); [Query, Read<P>] public readonly ref partial struct Rows { } public static partial class S { [EcsSystem] public static void Run(Rows rows) {} }", "AV005")]
    [InlineData("public static partial class S { [EcsSystem] public static async System.Threading.Tasks.Task Run() { await System.Threading.Tasks.Task.Yield(); } }", "AV005")]
    [InlineData("public static partial class S { [EcsSystem] public static void Run<T>() {} }", "AV005")]
    [InlineData("public static partial class S { [EcsSystem] public static void Run() {} public static void Run(int value) {} }", "AV005")]
    [InlineData("public readonly record struct P(int Value); [Query, Read<P>] public readonly ref partial struct Rows { }", "AV009")]
    [InlineData("[Component] public readonly record struct P(int Value); public static partial class S { [Each(Partitioned = true)] public static void Run(scoped ref P value, scoped Local<int> local) {} }", "AV010")]
    [InlineData("[Resource] public readonly record struct R(int Value); public static partial class S { [RunCondition] public static bool Enabled(scoped ResMut<R> value) => true; }", "AV010")]
    [InlineData("public static partial class S { [EcsSystem] public static void A() {} [EcsSystem] public static void B() {} } [Schedule, Run(typeof(S), \"A\", Order = 0, After = \"B\"), Run(typeof(S), \"B\", Order = 1, After = \"A\")] public partial class Simulation { }", "AV007")]
    [InlineData("[Resource] public readonly record struct R(int Value); public static partial class S { [EcsSystem] public static void A(scoped ResMut<R> value) {} [EcsSystem] public static void B(scoped ResMut<R> value) {} } [Schedule, Run(typeof(S), \"A\", Order = 0), Run(typeof(S), \"B\", Order = 1)] public partial class Simulation { }", "AV008")]
    [InlineData("public static partial class S { [EcsSystem] public static void A() {} } [Schedule, Stage(\"update\"), Run(typeof(S), \"A\")] public partial class Simulation { }", "AV007")]
    [InlineData("public static partial class S { [EcsSystem] public static void A() {} } [Schedule, Run(typeof(S), \"A\", Set = \"missing\")] public partial class Simulation { }", "AV007")]
    [InlineData("[Schedule, Stage(\"same\", Order = 0), Stage(\"same\", Order = 1)] public partial class Simulation { }", "AV007")]
    [InlineData("[Component] public readonly record struct P(int Value); [Component] public readonly record struct Q(int Value); public static partial class S { [EachBlock] public static void Run(scoped System.Span<P> values, scoped ref Q other) {} }", "AV005")]
    [InlineData("[Component] public readonly record struct P(int Value); public static partial class S { [EachBlock] public static void Run(System.Span<P> values) {} }", "AV005")]
    [InlineData("[Component] public readonly record struct P(int Value); public static partial class S { [EachBlock] public static void Run(scoped System.Span<P> values, EntityColumn entities) {} }", "AV005")]
    [InlineData("[Component] public readonly record struct P(int Value); public static partial class S { [EachBlock(Partitioned = true)] public static void Run(scoped System.Span<P> values, scoped Commands commands) {} }", "AV010")]
    [InlineData("[Component] public readonly record struct P(int Value); public static partial class S { [EachBlock] public static void Run(scoped System.Span<P> values, scoped System.ReadOnlySpan<P> same) {} }", "AV004")]
    [InlineData("[Resource] public readonly record struct R(int Value); public static partial class S { [EachBlock] public static void Run(scoped Res<R> value) {} }", "AV005")]
    [InlineData("[Component] public readonly record struct P(int Value); public static partial class S { [Each, EachBlock] public static void Run(scoped ref P value) {} }", "AV005")]
    public void Invalid_declarations_report_actionable_diagnostics(string declaration, string expectedDiagnostic)
    {
        var result = Generate("using Archevolt;\n" + declaration);
        result.Diagnostics.Select(static diagnostic => diagnostic.Id).Should().Contain(expectedDiagnostic);
    }

    [Fact]
    public void Each_entity_parameter_allows_excluding_a_different_component()
    {
        var assembly = CompileAndLoad("""
            using Archevolt;
            [Component] public readonly record struct P(int Value);
            [Component] public readonly struct Hidden { }
            [Bundle] public readonly partial record struct Particle(P P);
            public static partial class Systems
            {
                [Each, Without<Hidden>]
                public static void Increment(Entity entity, scoped ref P value) => value = new(value.Value + 1);
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Increment))] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var visible = world.Spawn(new Particle(new(4)));
                    var hidden = world.Spawn(new Particle(new(8)));
                    world.Insert(hidden, new Hidden());
                    using var simulation = Simulation.Create(world);
                    simulation.Run();
                    return world.Get<P>(visible).Value * 10 + world.Get<P>(hidden).Value;
                }
            }
            """);
        Execute(assembly).Should().Be(58);
    }

    [Fact]
    public void Readonly_query_values_cannot_be_replaced()
    {
        var result = Generate("""
            using Archevolt;
            [Component] public readonly record struct Position(int Value);
            [Query, Read<Position>] public readonly ref partial struct Moving { }
            public static partial class Systems
            {
                [EcsSystem] public static void Invalid(scoped Moving moving) { foreach (var row in moving) row.Position = new Position(2); }
            }
            """);
        result.Diagnostics.Should().BeEmpty();
        result.Output.GetDiagnostics(TestContext.Current.CancellationToken).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id).Should().Contain("CS8331");
    }

    [Theory]
    [InlineData("static void Invalid(scoped Moving moving) { foreach (var row in moving) row.Position.Value = 2; }", "CS8852")]
    [InlineData("static (Moving, int) Invalid() => default;", "CS9244")]
    [InlineData("static Moving Invalid(scoped Moving moving) => moving;", "CS8352")]
    public void Generated_queries_preserve_csharp_initialization_tuple_and_scoped_escape_rules(string method, string diagnostic)
    {
        var result = Generate($$"""
            using Archevolt;
            [Component] public readonly record struct Position(int Value);
            [Query, Write<Position>] public readonly ref partial struct Moving { }
            public static class InvalidCode { {{method}} }
            """);
        result.Diagnostics.Should().BeEmpty();
        result.Output.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static item => item.Severity == DiagnosticSeverity.Error)
            .Select(static item => item.Id).Should().Contain(diagnostic);
    }

    public static TheoryData<string, string, string> KernelCallbacks => new()
    {
        {
            "[Component] public readonly record struct Position(float X, float Y, float Z); [Component] public readonly record struct Velocity(float X, float Y, float Z);",
            "",
            "var delta = time.Value.Delta; position = new Position(position.X + velocity.X * delta, position.Y + velocity.Y * delta, position.Z + velocity.Z * delta);"
        },
        {
            "[Component] public readonly record struct Position(Vector3 Value); [Component] public readonly record struct Velocity(Vector3 Value);",
            "",
            "position = position with { Value = position.Value + velocity.Value * time.Value.Delta };"
        },
        {
            "[Component, TrackChanges] public readonly record struct Position(float X, float Y, float Z); [Component] public readonly record struct Velocity(float X, float Y, float Z);",
            "[Each, Changed<Position>] public static void Count(scoped in Position position) => ChangedRows++;",
            "const float delta = 1f / 60; position = new Position(position.X + velocity.X * delta, position.Y + velocity.Y * delta, position.Z + velocity.Z * delta);"
        },
        {
            "[Component] public struct Position { public float X; public float Y; public float Z; } [Component] public struct Velocity { public float X; public float Y; public float Z; }",
            "",
            "var scale = time.Value.Delta; position.X = -position.X / 3f; position.Y = -position.Y / 3f; position.Z = -position.Z / 3f; position.X += velocity.X * scale - 2f; position.Y += velocity.Y * scale - 2f; position.Z += velocity.Z * scale - 2f;"
        },
        {
            "[Component] public readonly record struct Position(Vector2 Value); [Component] public readonly record struct Velocity(Vector2 Value);",
            "",
            "position = new(position.Value - 0.5f * velocity.Value * time.Value.Delta);"
        },
        {
            "[Component] public readonly record struct Position(float Angle, float Speed); [Component] public readonly record struct Velocity(float X, float Y);",
            "",
            "position = position with { Angle = position.Angle + position.Speed * time.Value.Delta };"
        },
        {
            "[Component] public readonly record struct Position(float X, float Y, float Z); [Component] public readonly record struct Velocity(float X, float Y, float Z);",
            "",
            "float x = position.X + velocity.X * time.Value.Delta; float y = position.Y + velocity.Y; if (x >= 100f) x -= 100f; if (y < -50f) { y += 50f; } else if (y > 50f) y -= 50f; position = new Position(x, y, position.Z);"
        },
        {
            "[Component] public readonly record struct Position(float X, float Y); [Component] public readonly record struct Velocity(float X, float Y);",
            "",
            "position = new Position(position.X < 0f || position.X >= 640f ? -velocity.X : velocity.X, !(position.Y <= velocity.Y) && position.Y != 3f ? position.Y - velocity.Y : position.Y == velocity.Y ? 1f : position.Y);"
        },
        {
            "[Component] public readonly record struct Position(float X, float Y, float Z, float W); [Component] public readonly record struct Velocity(float X, float Y, float Z, float W);",
            "",
            "position = new Position(MathF.Max(-10f, MathF.Min(10f, position.X + velocity.X)), MathF.Abs(position.Y) + MathF.Sqrt(MathF.Abs(velocity.Y)), Math.Max(position.Z, velocity.Z), float.Min(position.W, velocity.W * time.Value.Delta));"
        },
        {
            """
            [Component] public readonly record struct Position(float X, float Y); [Component] public readonly record struct Velocity(float X, float Y);
            public static class Helpers
            {
                public static float Wrap(float value, float size) => value >= size ? value - size : value;
                public static float Decay(float value, float rate) { value *= rate; if (value < 0.001f) value = 0f; return value; }
                public static void Step(ref Position position, in Velocity velocity, float delta)
                    => position = new Position(Wrap(position.X + velocity.X * delta, 100f), Decay(Wrap(position.Y + velocity.Y * delta, 50f), 0.5f));
            }
            """,
            "",
            "Helpers.Step(ref position, in velocity, time.Value.Delta);"
        },
        {
            "[Component] public readonly record struct Position(Vector3 Value); [Component] public readonly record struct Velocity(Vector3 Value);",
            "",
            "position = new(new Vector3(position.Value.Y, position.Value.Z + velocity.Value.X, position.Value.X));"
        },
        {
            "[Component] public struct Position { public float A; public float B; public float C; public float D; public float E; } [Component] public struct Velocity { public float A; public float B; public float C; public float D; public float E; }",
            "",
            "position.A = position.B + velocity.A; position.E = -position.A; position.C *= 2f;"
        },
        {
            "[Component] public readonly record struct Position(float X, float Y, float Z); [Component] public readonly record struct Velocity(float X, float Y, float Z);",
            "",
            "position = position with { X = 1.5f, Y = time.Value.Delta };"
        },
        {
            """
            [Component] public readonly record struct Position(Vector2 Value); [Component] public readonly record struct Velocity(Vector2 Value);
            public static class Limits { public static readonly float Top = 10f; public const float Bottom = -10f; public static readonly Vector2 Scale = new(1f, 2f); }
            """,
            "",
            "Vector2 next = position.Value + Limits.Scale * velocity.Value; next.X -= 3f; if (next.Y > next.X) next.Y = next.X; position = new(new Vector2(next.X > Limits.Top ? Limits.Bottom : next.X, next.Y));"
        },
        {
            """
            [Component] public readonly record struct Position(Vector2 Value); [Component] public readonly record struct Velocity(Vector2 Value);
            public static class Steps { public static Position Advance(ref Position position, in Velocity velocity) { position = new(position.Value + velocity.Value); return position; } }
            """,
            "",
            "float x = Steps.Advance(ref position, in velocity).Value.X; position = new(new Vector2(position.Value.X, position.Value.Y + x));"
        },
        {
            """
            [Component] public readonly record struct Position(Vector2 Value); [Component] public readonly record struct Velocity(Vector2 Value);
            public static class Steps { public static float Half(float value) { float half = value * 0.5f; if (half < 1f) half = 1f; return half; } }
            """,
            "",
            "position = new(new Vector2(Steps.Half(position.Value.X), position.Value.Y > 0f ? Steps.Half(velocity.Value.Y) : Steps.Half(position.Value.Y)));"
        }
    };

    [Theory]
    [MemberData(nameof(KernelCallbacks))]
    public void Each_callbacks_with_a_formula_per_float_run_as_kernels_that_match_the_callback_bit_for_bit(string components, string observer, string body)
    {
        var assembly = CompileAndLoad($$"""
            using Archevolt;
            using System;
            using System.Numerics;
            using System.Reflection;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            {{components}}
            [Resource] public readonly record struct FrameTime(float Delta);
            public readonly struct FrameTimeValue(FrameTime value) { public readonly FrameTime Value = value; }
            [Component] public readonly struct Marker;
            [Bundle] public readonly partial record struct Body(Position Position, Velocity Velocity);
            [Bundle] public readonly partial record struct MarkedBody(Position Position, Velocity Velocity, Marker Marker);
            public static partial class Systems
            {
                public static int ChangedRows;
                [Each(Partitioned = true)]
                public static void Move(scoped ref Position position, scoped in Velocity velocity, scoped Res<FrameTime> time) { {{body}} }
                public static void Reference(ref Position position, in Velocity velocity, FrameTimeValue time) { {{body}} }
                {{observer}}
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Body>, IncludeBundle<MarkedBody>, IncludeResource<FrameTime>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Move))] public partial class Simulation { }
            {{(observer.Length == 0 ? "" : "[Schedule, Run(typeof(Systems), nameof(Systems.Count))] public partial class Observe { }")}}
            public static class Acceptance
            {
                static readonly Random Random = new(17);
                static float Next() => Random.Next(12) switch
                {
                    0 => float.NaN, 1 => float.PositiveInfinity, 2 => float.NegativeInfinity, 3 => -0f, 4 => float.Epsilon * Random.Next(1, 1000),
                    5 => -float.Epsilon * Random.Next(1, 1000), 6 => float.MaxValue, _ => (float)(Random.NextDouble() * 2000 - 1000)
                };
                static T Fill<T>() where T : unmanaged
                {
                    T value = default;
                    foreach (ref float lane in MemoryMarshal.CreateSpan(ref Unsafe.As<T, float>(ref value), Unsafe.SizeOf<T>() / sizeof(float))) lane = Next();
                    return value;
                }
                static bool Same<T>(T left, T right) where T : unmanaged
                {
                    var a = MemoryMarshal.CreateSpan(ref Unsafe.As<T, float>(ref left), Unsafe.SizeOf<T>() / sizeof(float));
                    var b = MemoryMarshal.CreateSpan(ref Unsafe.As<T, float>(ref right), Unsafe.SizeOf<T>() / sizeof(float));
                    for (int lane = 0; lane < a.Length; lane++)
                        if (BitConverter.SingleToInt32Bits(a[lane]) != BitConverter.SingleToInt32Bits(b[lane]) && !(float.IsNaN(a[lane]) && float.IsNaN(b[lane]))) return false;
                    return true;
                }
                public static int Run()
                {
                    var kernel = typeof(Systems).GetNestedType("__Archevolt_MoveBody", BindingFlags.NonPublic)!.GetField("__kernel", BindingFlags.NonPublic | BindingFlags.Static)!;
                    // A row kernel over more than four floats needs 256-bit vectors. Without them the system keeps the row
                    // loop and there is nothing to compare.
                    if (!(bool)kernel.GetValue(null)!) return Unsafe.SizeOf<Position>() > 16 && !System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated ? 0 : -1;
                    using var world = new WorldBuilder().UseParallelExecution(4).AddModule(Game.Module).Build();
                    var entities = new Entity[2051];
                    var expected = new Position[entities.Length];
                    for (int index = 0; index < entities.Length; index++)
                    {
                        var position = Fill<Position>();
                        var velocity = Fill<Velocity>();
                        entities[index] = index % 3 == 0 ? world.Spawn(new MarkedBody(position, velocity, default)) : world.Spawn(new Body(position, velocity));
                        expected[index] = position;
                    }
                    world.InsertResource(new FrameTime(1)); using var simulation = Simulation.Create(world);
                    {{(observer.Length == 0 ? "" : "using var observe = Observe.Create(world); observe.Run();")}}
                    for (int step = 0; step < 3; step++)
                    {
                        var time = new FrameTime(step == 2 ? float.NaN : Next());
                        world.InsertResource(time);
                        for (int index = 0; index < entities.Length; index++) Systems.Reference(ref expected[index], world.Get<Velocity>(entities[index]), new FrameTimeValue(time));
                        simulation.Run();
                        for (int index = 0; index < entities.Length; index++) if (!Same(world.Get<Position>(entities[index]), expected[index])) return -2 - index;
                        {{(observer.Length == 0 ? "" : "Systems.ChangedRows = 0; observe.Run(); if (Systems.ChangedRows != entities.Length) return 1;")}}
                    }
                    return 0;
                }
            }
            """);
        Execute(assembly).Should().Be(0);
    }

    [Theory]
    [InlineData("position = new(Wrap(position.Value + velocity.Value * time.Value.Delta));")]
    [InlineData("position = new(new Vector3(Twice(position.Value.X), position.Value.Y, position.Value.Z));")]
    [InlineData("Mix(ref position, in position);")]
    [InlineData("position = new(new Vector3(position.Value.X % 3f, position.Value.Y, position.Value.Z));")]
    [InlineData("position = new(new Vector3(MathF.Sin(position.Value.X), position.Value.Y, position.Value.Z));")]
    [InlineData("position = new(new Vector3((int)position.Value.X, position.Value.Y, position.Value.Z));")]
    [InlineData("if (position.Value.X < 0f) return; position = new(position.Value + velocity.Value);")]
    [InlineData("for (int step = 0; step < 2; step++) position = new(position.Value + velocity.Value);")]
    [InlineData("position = new(position.Value / time.Value.Delta);")]
    [InlineData("position = new(position.Value + velocity.Value * (float)(time.Value.Delta * 0.5));")]
    [InlineData("position = new(position.Value + velocity.Value * time.Value.Scaled);")]
    [InlineData("float x = position.Value.X > 0f ? Bump(ref position) : 0f; position = new(position.Value + new Vector3(x));")]
    [InlineData("if (position.Value.X > 0f && Check(ref position)) position = new(position.Value + velocity.Value);")]
    [InlineData("float x = Sum(in position, Bump(ref position)); position = new(position.Value + new Vector3(x));")]
    [InlineData("position = new(position.Value + Pick(in velocity).Value);")]
    [InlineData("Reset(ref position); position = new(position.Value + velocity.Value);")]
    public void Each_callbacks_outside_the_kernel_subset_keep_the_row_loop(string body)
    {
        var result = Generate($$"""
            using System;
            using Archevolt;
            using System.Numerics;
            [Component] public readonly record struct Position(Vector3 Value);
            [Component] public readonly record struct Velocity(Vector3 Value);
            [Resource] public readonly record struct FrameTime(float Delta) { public float Scaled => Delta * 2; }
            public static partial class Systems
            {
                static Vector3 Wrap(Vector3 value) { while (value.X > 1f) value.X -= 1f; return value; }
                static float Twice(float value) => value > 100f ? value : Twice(value * 2f);
                static void Mix(ref Position target, in Position source) { target = new(target.Value + new Vector3(1f)); target = new(target.Value + source.Value); }
                static float Bump(ref Position target) { target = new(target.Value + new Vector3(1f)); return 1f; }
                static bool Check(ref Position target) { target = new(target.Value + new Vector3(1f)); return target.Value.Y > 0f; }
                static float Sum(in Position source, float extra) => source.Value.X + extra;
                static ref readonly Velocity Pick(in Velocity source) => ref source;
                [System.Diagnostics.Conditional("NEVER_DEFINED")] static void Reset(ref Position target) => target = new(new Vector3(0f));
                [Each] public static void Move(scoped ref Position position, scoped in Velocity velocity, scoped Res<FrameTime> time) { {{body}} }
            }
            """);
        result.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        GeneratedSource(result.Output, ".Each.g.cs").Should().NotContain("__Kernel(");
    }

    [Fact]
    public void Conditional_Each_callbacks_keep_the_row_loop()
    {
        var result = Generate("""
            using Archevolt;
            using System.Numerics;
            [Component] public readonly record struct Position(Vector3 Value);
            [Component] public readonly record struct Velocity(Vector3 Value);
            public static partial class Systems
            {
                [Each, System.Diagnostics.Conditional("NEVER_DEFINED")]
                public static void Move(scoped ref Position position, scoped in Velocity velocity) => position = new(position.Value + velocity.Value);
            }
            """);
        result.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        GeneratedSource(result.Output, ".Each.g.cs").Should().NotContain("__Kernel(");
    }

    [Theory]
    [InlineData(OptimizationLevel.Release, true)]
    [InlineData(OptimizationLevel.Debug, false)]
    public void Each_kernels_are_generated_only_for_optimized_builds(OptimizationLevel optimization, bool expected)
    {
        var result = GenerateCore(["""
            using Archevolt;
            using System.Numerics;
            [Component] public readonly record struct Position(Vector3 Value);
            [Component] public readonly record struct Velocity(Vector3 Value);
            [Resource] public readonly record struct Frame(float Delta);
            [Bundle] public readonly partial record struct Particle(Position Position, Velocity Velocity);
            public static partial class Systems
            {
                [Each] public static void Move(scoped ref Position position, scoped in Velocity velocity, scoped Res<Frame> run)
                    => position = new(position.Value + velocity.Value * run.Value.Delta);
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game;
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    world.InsertResource(new Frame(3));
                    var entities = new Entity[17];
                    for (int i = 0; i < entities.Length; i++)
                        entities[i] = world.Spawn(new Particle(new(new Vector3(i)), new(Vector3.One)));
                    using var schedule = BoundSchedule.Bind(world, Systems.Move_Descriptor);
                    schedule.Run();
                    for (int i = 0; i < entities.Length; i++)
                        if (world.Get<Position>(entities[i]).Value != new Vector3(i + 3)) return -1;
                    return entities.Length;
                }
            }
            """], [], optimization);
        result.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        GeneratedSource(result.Output, ".Each.g.cs").Contains("__Kernel(").Should().Be(expected);
        Execute(LoadCompilation(result.Output)).Should().Be(17);
    }

    [Theory]
    [InlineData("block", "Move")]
    [InlineData("cursor", "Move")]
    [InlineData("run", "Move")]
    [InlineData("count", "Move")]
    [InlineData("row", "Move")]
    [InlineData("entities", "Move")]
    [InlineData("_column0", "Move")]
    [InlineData("__input0", "Move")]
    [InlineData("Move", "Move")]
    [InlineData("__argument0", "Run")]
    [InlineData("delta", "__Rows")]
    public void Each_capability_names_do_not_collide_with_generated_locals(string parameterName, string methodName)
    {
        string source = $$"""
            using Archevolt;
            [Component] public readonly record struct Position(int Value);
            [Resource] public readonly record struct Delta(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            public static partial class Systems
            {
                [Each] public static void {{methodName}}(Entity entity, scoped ref Position position, scoped Res<Delta> {{parameterName}})
                    => position = new(position.Value + {{parameterName}}.Value.Value);
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>, IncludeResource<Delta>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.{{methodName}}))] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    world.InsertResource(new Delta(5));
                    var entity = world.Spawn(new Particle(new(7)));
                    using var simulation = Simulation.Create(world);
                    simulation.Run();
                    return world.Get<Position>(entity).Value;
                }
            }
            """;
        foreach (var optimization in new[] { OptimizationLevel.Release, OptimizationLevel.Debug })
        {
            var result = GenerateCore([source], [], optimization);
            result.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
            Execute(LoadCompilation(result.Output)).Should().Be(12, optimization.ToString());
        }
    }

    // The world starts with one entity at 7 and one at 200. Run returns the first value times 1000 plus the second.
    static string CallbackConsumer(string prelude, string members, string modifiers = "", string postlude = "") => $$"""
        {{prelude}}
        [Archevolt.Component] public struct Position { public int Value; }
        [Archevolt.Bundle] public readonly partial record struct Particle(Position Position);
        public static {{modifiers}}partial class Systems
        {
        {{members}}
        }
        [Archevolt.EcsModule, Archevolt.IncludeSystems(typeof(Systems)), Archevolt.IncludeBundle<Particle>] public static partial class Game { }
        [Archevolt.Schedule, Archevolt.Run(typeof(Systems), "Step")] public partial class Simulation { }
        public static class Acceptance
        {
            public static int Run()
            {
                using var world = new Archevolt.WorldBuilder().AddModule(Game.Module).Build();
                var low = world.Spawn(new Particle(new Position { Value = 7 }));
                var high = world.Spawn(new Particle(new Position { Value = 200 }));
                using var simulation = Simulation.Create(world);
                simulation.Run();
                return world.Get<Position>(low).Value * 1000 + world.Get<Position>(high).Value;
            }
        }
        {{postlude}}
        """;

    public static TheoryData<string, string, int> CallbackBindingHazards => new()
    {
        {
            "a using alias",
            CallbackConsumer("using Archevolt;\nusing Place = Position;",
                "[Each] public static void Step(scoped ref Place place) => place = new Place { Value = place.Value + 1 };"),
            8201
        },
        {
            "a using static",
            CallbackConsumer("using Archevolt;\nusing static System.Math;",
                "[Each] public static void Step(scoped ref Position position) => position.Value = Max(position.Value, 10) + Abs(-2);"),
            12202
        },
        {
            "usings inside a file-scoped namespace",
            CallbackConsumer("namespace Arena;\nusing Archevolt;\nusing System.Numerics;",
                "[Each] public static void Step(Entity entity, scoped ref Position position) => position.Value += (int)new Vector2(3, 4).Length();"),
            12205
        },
        {
            "siblings named Run and Equals",
            CallbackConsumer("using Archevolt;", """
                static int Run(int value) => value * 2;
                static bool Equals(int left, int right) => left + 1 == right;
                [Each] public static void Step(scoped ref Position position) => position.Value = Equals(position.Value, 8) ? Run(position.Value) : -1;
                """),
            13999
        },
        {
            "a private nested type",
            CallbackConsumer("using Archevolt;", """
                private readonly struct Scale(int factor) { public int Apply(int value) => value * factor; }
                [Each] public static void Step(scoped ref Position position) => position.Value = new Scale(3).Apply(position.Value);
                """),
            21600
        },
        {
            "code that warns under nullable analysis in a file that disables it",
            CallbackConsumer("#nullable disable\nusing Archevolt;", """
                [Each] public static void Step(scoped ref Position position)
                {
                    string text = null;
                    position.Value += text == null ? 2 : text.Length;
                }
                """),
            9202
        },
        {
            "an unsafe callback",
            CallbackConsumer("using Archevolt;", """
                [Each] public static unsafe void Step(scoped ref Position position)
                {
                    fixed (Position* pointer = &position) pointer->Value += 4;
                }
                """),
            11204
        },
        {
            "a callback in an unsafe type",
            CallbackConsumer("using Archevolt;", """
                [Each] public static void Step(scoped ref Position position)
                {
                    fixed (Position* pointer = &position) pointer->Value += 4;
                }
                """, modifiers: "unsafe "),
            11204
        },
        {
            "a local function and an early return",
            CallbackConsumer("using Archevolt;", """
                [Each] public static void Step(scoped ref Position position)
                {
                    if (position.Value > 100) return;
                    position.Value = Twice(position.Value) + 1;
                    static int Twice(int value) => value * 2;
                }
                """),
            15200
        }
    };

    [Theory]
    [MemberData(nameof(CallbackBindingHazards))]
    public void Inlined_Each_callbacks_bind_every_name_as_the_callback_does(string hazard, string source, int expected)
    {
        var assembly = CompileWithoutWarnings(source);
        InlinedCopy(assembly).Should().NotBeNull(hazard);
        Execute(assembly, Named(assembly, "Acceptance").FullName!).Should().Be(expected, hazard);
    }

    public static TheoryData<string, string, int> CallbacksWithoutAnInlinedCopy => new()
    {
        {
            "a preprocessor directive that tests a symbol the file defines",
            CallbackConsumer("#define DOUBLE\nusing Archevolt;", """
                [Each] public static void Step(scoped ref Position position)
                {
                #if DOUBLE
                    position.Value *= 2;
                #else
                    position.Value += 1;
                #endif
                }
                """),
            14400
        },
        {
            "a file-local type",
            CallbackConsumer("using Archevolt;\nfile static class Tuning { public const int Step = 3; }",
                "[Each] public static void Step(scoped ref Position position) => position.Value += Tuning.Step;"),
            10203
        },
        {
            "a callback marked NoInlining",
            CallbackConsumer("using Archevolt;\nusing System.Runtime.CompilerServices;",
                "[Each, MethodImpl(MethodImplOptions.NoInlining)] public static void Step(scoped ref Position position) => position.Value += 1;"),
            8201
        },
        {
            "a conditional callback whose symbol is not defined",
            CallbackConsumer("using Archevolt;",
                "[Each, System.Diagnostics.Conditional(\"NEVER\")] public static void Step(scoped ref Position position) => position.Value += 1;"),
            7200
        },
        {
            "caller information",
            CallbackConsumer("using Archevolt;", """
                static int Length([System.Runtime.CompilerServices.CallerMemberName] string member = "") => member.Length;
                [Each] public static void Step(scoped ref Position position) => position.Value += Length();
                """),
            11204
        },
        {
            "usings on an outer namespace declaration",
            CallbackConsumer("namespace Outer\n{\nusing Archevolt;\nnamespace Inner\n{",
                "[Each] public static void Step(Entity entity, scoped ref Position position) => position.Value += 1;", postlude: "}\n}"),
            8201
        },
        {
            "an extern alias",
            CallbackConsumer("extern alias Linq;\nusing Archevolt;",
                "[Each] public static void Step(scoped ref Position position) => position.Value += Linq::System.Linq.Enumerable.Count(Linq::System.Linq.Enumerable.Range(0, 3));"),
            10203
        },
        {
            "an attribute on a partial declaration without a body",
            CallbackConsumer("using Archevolt;", """
                [Each] public static partial void Step(scoped ref Position position);
                public static partial void Step(scoped ref Position position) => position.Value += 1;
                """),
            8201
        }
    };

    [Theory]
    [MemberData(nameof(CallbacksWithoutAnInlinedCopy))]
    public void Each_callbacks_that_cannot_be_copied_exactly_run_as_written(string reason, string source, int expected)
    {
        var assembly = CompileWithoutWarnings(source, MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location).WithAliases(new[] { "global", "Linq" }));
        InlinedCopy(assembly).Should().BeNull(reason);
        Execute(assembly, Named(assembly, "Acceptance").FullName!).Should().Be(expected, reason);
    }

    [Theory]
    [InlineData(OptimizationLevel.Release, "__Archevolt_Step_Inlined")]
    [InlineData(OptimizationLevel.Debug, "Step")]
    public void Each_rows_run_in_their_own_method_and_call_the_inlined_copy_only_in_optimized_builds(OptimizationLevel optimization, string expectedCallback)
    {
        var result = GenerateCore(["""
            using Archevolt;
            using System.Diagnostics;
            using System.Reflection;
            [Component] public readonly record struct Position(int Value);
            [Bundle] public readonly partial record struct Particle(Position Position);
            public static partial class Systems
            {
                public static string Callback = "", Caller = "";
                [Each] public static void Step(scoped ref Position position)
                {
                    Callback = MethodBase.GetCurrentMethod().Name;
                    var caller = new StackFrame(1).GetMethod();
                    Caller = caller.Name + " " + (caller.MethodImplementationFlags & MethodImplAttributes.NoInlining);
                    position = new(position.Value + 1);
                }
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Particle>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Step))] public partial class Simulation { }
            public static class Acceptance
            {
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var entity = world.Spawn(new Particle(new(7)));
                    using var simulation = Simulation.Create(world);
                    simulation.Run();
                    return world.Get<Position>(entity).Value;
                }
            }
            """], [], optimization);
        result.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        var assembly = LoadCompilation(result.Output);
        Execute(assembly).Should().Be(8);
        // A method that calls GetCurrentMethod is never inlined, so the names are those of the methods that ran.
        Named(assembly, "Systems").GetField("Callback")!.GetValue(null).Should().Be(expectedCallback);
        Named(assembly, "Systems").GetField("Caller")!.GetValue(null).Should().Be("__Rows NoInlining");
    }

    [Theory]
    [InlineData(OptimizationLevel.Release)]
    [InlineData(OptimizationLevel.Debug)]
    public void Change_filtered_Each_stamps_passing_rows_and_records_commands_for_their_entities(OptimizationLevel optimization)
    {
        var result = GenerateCore(["""
            using Archevolt;
            [Component, TrackChanges] public readonly record struct Health(int Value);
            [Component, TrackChanges] public readonly record struct Damage(int Value);
            [Bundle] public readonly partial record struct Unit(Health Health, Damage Damage);
            public static partial class Systems
            {
                public static int Seen;
                [Each, Changed<Damage>]
                public static void Apply(Entity entity, scoped ref Health health, scoped in Damage damage, scoped Commands commands)
                {
                    health = new(health.Value - damage.Value);
                    if (health.Value <= 0) commands.Despawn(entity);
                }
                [Each, Changed<Health>] public static void Observe(scoped in Health health) => Seen++;
            }
            [EcsModule, IncludeSystems(typeof(Systems)), IncludeBundle<Unit>] public static partial class Game { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Apply))] public partial class Simulation { }
            [Schedule, Run(typeof(Systems), nameof(Systems.Observe))] public partial class Observer { }
            public static class Acceptance
            {
                static int Observed(BoundSchedule observer) { Systems.Seen = 0; observer.Run(); return Systems.Seen; }
                public static int Run()
                {
                    using var world = new WorldBuilder().AddModule(Game.Module).Build();
                    var entities = new Entity[300];
                    for (int i = 0; i < entities.Length; i++) entities[i] = world.Spawn(new Unit(new(10), new(i % 3 == 0 ? 10 : 1)));
                    using var simulation = Simulation.Create(world); using var observer = Observer.Create(world);
                    if (Observed(observer) != 300) return -1;
                    simulation.Run();
                    for (int i = 0; i < entities.Length; i++) if (world.Contains(entities[i]) == (i % 3 == 0)) return -2;
                    if (Observed(observer) != 200) return -3;
                    simulation.Run();
                    if (Observed(observer) != 0) return -4;
                    world.Insert(entities[1], new Damage(4));
                    world.Insert(entities[2], new Damage(5));
                    simulation.Run();
                    if (Observed(observer) != 2) return -5;
                    return world.Get<Health>(entities[1]).Value * 100 + world.Get<Health>(entities[2]).Value * 10 + world.Get<Health>(entities[4]).Value;
                }
            }
            """], [], optimization);
        result.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        Execute(LoadCompilation(result.Output)).Should().Be(549);
    }

    static Assembly CompileWithoutWarnings(string source, params MetadataReference[] references)
    {
        var result = GenerateCore([source], references, warnings: ReportDiagnostic.Error);
        result.Diagnostics.Should().BeEmpty();
        return LoadCompilation(result.Output);
    }

    static Type Named(Assembly assembly, string name) => assembly.GetTypes().Single(type => type.Name == name);

    static MethodInfo? InlinedCopy(Assembly assembly) => Named(assembly, "Systems").GetMethod("__Archevolt_Step_Inlined", BindingFlags.NonPublic | BindingFlags.Static);

    static string GeneratedSource(Compilation output, string suffix) => output.SyntaxTrees.Single(tree => tree.FilePath.EndsWith(suffix, StringComparison.Ordinal)).ToString();

    static int Execute(Assembly assembly, string type = "Acceptance") => (int)assembly.GetType(type)!.GetMethod("Run")!.Invoke(null, null)!;

    static Assembly CompileAndLoad(params string[] sources)
    {
        var result = Generate(sources);
        result.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        return LoadCompilation(result.Output);
    }

    static Assembly LoadCompilation(Compilation output)
    {
        using var stream = new MemoryStream();
        var emit = output.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        emit.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        emit.Success.Should().BeTrue();
        stream.Position = 0;
        return AssemblyLoadContext.Default.LoadFromStream(stream);
    }

    static (Compilation Output, IReadOnlyList<Diagnostic> Diagnostics, GeneratorDriver Driver, Compilation Input) Generate(params string[] sources) => GenerateCore(sources, []);

    static (Compilation Output, IReadOnlyList<Diagnostic> Diagnostics, GeneratorDriver Driver, Compilation Input) GenerateCore(string[] sources, MetadataReference[] additionalReferences,
        OptimizationLevel optimization = OptimizationLevel.Release, ReportDiagnostic warnings = ReportDiagnostic.Default)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp14);
        var compilation = CSharpCompilation.Create("Consumer_" + Guid.NewGuid().ToString("N"),
            sources.Select(source => CSharpSyntaxTree.ParseText(source, parseOptions, cancellationToken: cancellationToken)), References().Concat(additionalReferences),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimization, allowUnsafe: true, generalDiagnosticOption: warnings));
        var driver = CSharpGeneratorDriver.Create([new ArchevoltGenerator().AsSourceGenerator()], parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true))
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, cancellationToken);
        return (output, diagnostics, driver, compilation);
    }

    static IEnumerable<MetadataReference> References()
    {
        var frameworkDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location);
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetDirectoryName(path) == frameworkDirectory).Append(typeof(ComponentAttribute).Assembly.Location)
            .Select(static path => MetadataReference.CreateFromFile(path));
    }
}
