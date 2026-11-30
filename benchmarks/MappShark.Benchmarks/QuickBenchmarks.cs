// QuickBenchmarks.cs – comparative benchmark designed to finish in well under 30 s.
// Measures throughput, memory allocation, setup cost, and first-call latency
// for Manual, MappShark, Mapperly, Mapster, and AutoMapper.

using System.Diagnostics;
using System.Runtime.InteropServices;
using AutoMapper;
using Mapster;
using MappShark;
using MappSharkMapper = MappShark.Mapper;

using OE = MappingBenchmarks.OrderEntity;
using OD = MappingBenchmarks.OrderDto;
using CE = MappingBenchmarks.CustomerEntity;
using CD = MappingBenchmarks.CustomerDto;
using LE = MappingBenchmarks.OrderLineEntity;
using LD = MappingBenchmarks.OrderLineDto;

public static class QuickBenchmarks
{
    // ── Tuning ───────────────────────────────────────────────────────────────
    private const int Warmup       = 3_000;
    private const int MeasureIters = 80_000;
    private const int MemoryIters  = 10_000;
    private static readonly double TickToNs = 1e9 / Stopwatch.Frequency;

    // ── Baseline published in README.md (BenchmarkDotNet, net8.0) ──────────
    private const double ReadmeManualNs     = 427;
    private const double ReadmeMappSharkNs  = 456;
    private const double ReadmeMapperlyNs   = 443;
    private const double ReadmeMapsterNs    = 483;
    private const double ReadmeAutoMapperNs = 854;

    // ── Result record ────────────────────────────────────────────────────────
    private readonly record struct Result(
        string Library,
        double NsPerOp,
        long   BytesPerOp,
        double SetupMs,
        double FirstCallUs);

    // ═════════════════════════════════════════════════════════════════════════
    public static void Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Banner();

        var source = BuildSource();

        // ── 1. Setup cost ────────────────────────────────────────────────────
        Section("1/3 · Setup costs");

        var (autoMapper, autoSetupMs)     = TimeSetup(BuildAutoMapper);
        var (mapsterCfg, mapsterSetupMs)  = TimeSetup(BuildMapsterConfig);
        var (mapperly,   mapperlySetupMs) = TimeSetup(() => new MapperlyMapper());
        // MappShark registers its mappers in a [ModuleInitializer] that runs before Main(),
        // so that cost is not measured here (it is not zero).
        const double mappSharkSetupMs     = double.NaN;

        Console.WriteLine($"  AutoMapper  : {autoSetupMs,9:F3} ms  (config build + IMapper creation)");
        Console.WriteLine($"  Mapster     : {mapsterSetupMs,9:F3} ms  (config + Compile())");
        Console.WriteLine($"  Mapperly    : {mapperlySetupMs,9:F3} ms  (mapper instantiation)");
        Console.WriteLine($"  MappShark   :  not measured  ([ModuleInitializer] runs before Main)");
        Console.WriteLine($"  Manual      :      N/A");
        Console.WriteLine();

        // ── 2. Throughput + memory ───────────────────────────────────────────
        Section("2/3 · Throughput + memory  (warmup: 3k | measure: 80k)");
        Console.WriteLine($"  {"Library",-12}  {"ns/op",8}  {"B/op",7}  {"first-call",10}");
        Console.WriteLine($"  {new string('-', 12)}  {new string('-', 8)}  {new string('-', 7)}  {new string('-', 10)}");

        var results = new[]
        {
            Measure("Manual",     () => _ = ManualMap(source),                                                 double.NaN),
            Measure("MappShark",  () => _ = MappSharkMapper.Map<OE, OD>(source),                           mappSharkSetupMs),
            Measure("Mapperly",   () => _ = mapperly.MapOrder(source),                                      mapperlySetupMs),
            Measure("Mapster",    () => _ = source.Adapt<OD>(mapsterCfg),                                    mapsterSetupMs),
            Measure("AutoMapper", () => _ = autoMapper.Map<OD>(source),                                      autoSetupMs),
        };
        Console.WriteLine();

        // ── 3. Correctness ───────────────────────────────────────────────────
        Section("3/3 · Correctness");
        Verify(source, autoMapper, mapsterCfg, mapperly);
        Console.WriteLine("  ✓  All mappers produced identical, correct output.");
        Console.WriteLine();

        // ── Tables ───────────────────────────────────────────────────────────
        PrintThroughputTable(results);
        PrintReadmeBaseline(results);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Measurement helpers
    // ═════════════════════════════════════════════════════════════════════════

    private static Result Measure(string name, Action action, double setupMs)
    {
        // First-call latency (after setup, before any warmup)
        var t0 = Stopwatch.GetTimestamp();
        action();
        var firstCallUs = (Stopwatch.GetTimestamp() - t0) * TickToNs / 1_000.0;

        // Warmup (force JIT + steady state)
        for (var i = 0; i < Warmup; i++) action();

        // Throughput
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        var ts = Stopwatch.GetTimestamp();
        for (var i = 0; i < MeasureIters; i++) action();
        var nsPerOp = (Stopwatch.GetTimestamp() - ts) * TickToNs / MeasureIters;

        // Memory (smaller isolated batch)
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: false);
        for (var i = 0; i < MemoryIters; i++) action();
        var bytesPerOp = (long)((GC.GetTotalAllocatedBytes(precise: false) - allocBefore) / (double)MemoryIters);

        Console.WriteLine($"  {name,-12}  {nsPerOp,8:F1}  {bytesPerOp,7}  {firstCallUs,8:F1} µs");
        return new Result(name, nsPerOp, bytesPerOp, setupMs, firstCallUs);
    }

    private static (T Value, double Ms) TimeSetup<T>(Func<T> factory)
    {
        var t0 = Stopwatch.GetTimestamp();
        var v  = factory();
        return (v, (Stopwatch.GetTimestamp() - t0) * 1_000.0 / Stopwatch.Frequency);
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Mapping implementations
    // ═════════════════════════════════════════════════════════════════════════

    private static OD ManualMap(OE s) => new()
    {
        Code     = s.OrderNumber,
        Customer = s.Customer is null ? null : new CD { CustomerId = s.Customer.Id, DisplayName = s.Customer.Name },
        Items    = s.Lines?.ConvertAll(l => new LD { Sku = l.Product, Units = l.Quantity }),
    };

    private static OE BuildSource()
    {
        var lines = new List<LE>(25);
        for (var i = 0; i < 25; i++)
            lines.Add(new LE { Product = "SKU-" + i, Quantity = (i % 4) + 1 });

        return new OE
        {
            OrderNumber = "ORD-2026-0001",
            Customer    = new CE { Id = 1729, Name = "Grace Hopper" },
            Lines       = lines,
        };
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Library setup
    // ═════════════════════════════════════════════════════════════════════════

    private static IMapper BuildAutoMapper()
    {
        var cfg = new MapperConfiguration(c =>
        {
            c.CreateMap<OE, OD>()
             .ForMember(d => d.Code,     o => o.MapFrom(s => s.OrderNumber))
             .ForMember(d => d.Customer, o => o.MapFrom(s => s.Customer))
             .ForMember(d => d.Items,    o => o.MapFrom(s => s.Lines));
            c.CreateMap<CE, CD>()
             .ForMember(d => d.CustomerId,   o => o.MapFrom(s => s.Id))
             .ForMember(d => d.DisplayName,  o => o.MapFrom(s => s.Name));
            c.CreateMap<LE, LD>()
             .ForMember(d => d.Sku,   o => o.MapFrom(s => s.Product))
             .ForMember(d => d.Units, o => o.MapFrom(s => s.Quantity));
        });
        return cfg.CreateMapper();
    }

    private static TypeAdapterConfig BuildMapsterConfig()
    {
        var cfg = new TypeAdapterConfig();
        cfg.NewConfig<OE, OD>()
           .Map(d => d.Code,     s => s.OrderNumber)
           .Map(d => d.Customer, s => s.Customer)
           .Map(d => d.Items,    s => s.Lines);
        cfg.NewConfig<CE, CD>()
           .Map(d => d.CustomerId,  s => s.Id)
           .Map(d => d.DisplayName, s => s.Name);
        cfg.NewConfig<LE, LD>()
           .Map(d => d.Sku,   s => s.Product)
           .Map(d => d.Units, s => s.Quantity);
        cfg.Compile();
        return cfg;
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Correctness
    // ═════════════════════════════════════════════════════════════════════════

    private static void Verify(OE src, IMapper am, TypeAdapterConfig mc, MapperlyMapper mp)
    {
        var manual = ManualMap(src);
        AssertEqual("MappShark",  MappSharkMapper.Map<OE, OD>(src), manual);
        AssertEqual("Mapperly",   mp.MapOrder(src),                   manual);
        AssertEqual("Mapster",    src.Adapt<OD>(mc),                  manual);
        AssertEqual("AutoMapper", am.Map<OD>(src),                    manual);
    }

    private static void AssertEqual(string name, OD actual, OD expected)
    {
        if (actual.Code != expected.Code
            || actual.Customer?.CustomerId   != expected.Customer?.CustomerId
            || actual.Customer?.DisplayName  != expected.Customer?.DisplayName
            || actual.Items?.Count           != expected.Items?.Count)
            throw new Exception($"{name}: output mismatch – check mapping configuration.");

        for (var i = 0; actual.Items != null && i < actual.Items.Count; i++)
        {
            if (actual.Items[i].Sku   != expected.Items![i].Sku ||
                actual.Items[i].Units != expected.Items![i].Units)
                throw new Exception($"{name}: Items[{i}] mismatch.");
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Output tables
    // ═════════════════════════════════════════════════════════════════════════

    private static void PrintThroughputTable(Result[] r)
    {
        var manual = r.First(x => x.Library == "Manual");
        Heading("Throughput – steady state (80 000 iterations, Release, net8.0)");
        Console.WriteLine($"  {"Library",-12} {"ns/op",9} {"vs Manual",10} {"B/op",8} {"First call",11} {"Setup",8}");
        Console.WriteLine($"  {Dash(12)} {Dash(9)} {Dash(10)} {Dash(8)} {Dash(11)} {Dash(8)}");
        foreach (var x in r)
        {
            var ratio = x.NsPerOp / manual.NsPerOp;
            var setup = double.IsNaN(x.SetupMs) ? "     n/a" : $"{x.SetupMs,6:F2} ms";
            Console.WriteLine(
                $"  {x.Library,-12} {x.NsPerOp,9:F1} {ratio,10:F2}x {x.BytesPerOp,8} {x.FirstCallUs,9:F1} µs {setup}");
        }
        Console.WriteLine();
    }

    // Compares this run with the numbers published in README.md, to spot MappShark regressions.
    // This harness uses a Stopwatch loop, not BenchmarkDotNet, so compare ratios rather than raw ns.
    private static void PrintReadmeBaseline(Result[] r)
    {
        Heading("README baseline  vs  this run");
        Console.WriteLine($"  {"Library",-12} {"README (ns/op)",15} {"This run (ns/op)",17} {"Delta",8}");
        Console.WriteLine($"  {Dash(12)} {Dash(15)} {Dash(17)} {Dash(8)}");

        (string lib, double baseline)[] baselines =
        [
            ("Manual",     ReadmeManualNs),
            ("MappShark",  ReadmeMappSharkNs),
            ("Mapperly",   ReadmeMapperlyNs),
            ("Mapster",    ReadmeMapsterNs),
            ("AutoMapper", ReadmeAutoMapperNs),
        ];

        foreach (var (lib, baseline) in baselines)
        {
            var current = r.First(x => x.Library == lib).NsPerOp;
            var delta   = current - baseline;
            var sign    = delta <= 0 ? "▲ faster" : "▼ slower";
            Console.WriteLine($"  {lib,-12} {baseline,15:F1} {current,17:F1} {delta,+7:F1} ns  {sign}");
        }

        // MappShark relative to hand-written code, which cancels out most machine differences.
        var manual       = r.First(x => x.Library == "Manual").NsPerOp;
        var mappShark    = r.First(x => x.Library == "MappShark").NsPerOp;
        var readmeRatio  = ReadmeMappSharkNs / ReadmeManualNs;
        var currentRatio = mappShark / manual;
        var change       = (currentRatio - readmeRatio) / readmeRatio * 100.0;
        var verdict      = Math.Abs(change) < 3.0 ? "unchanged (within noise)" :
                           change < 0             ? $"improved ({-change:F1}%)" :
                                                    $"regressed ({change:F1}%)";

        Console.WriteLine();
        Console.WriteLine($"  MappShark vs manual: README {readmeRatio:F2}x, this run {currentRatio:F2}x → {verdict}");
        Console.WriteLine();
    }

    // ═════════════════════════════════════════════════════════════════════════
    // Display helpers
    // ═════════════════════════════════════════════════════════════════════════

    private static void Banner()
    {
        Console.WriteLine();
        Console.WriteLine("  ╔══════════════════════════════════════════════════════════════╗");
        Console.WriteLine("  ║   MappShark · Comparative Quick Benchmark                  ║");
        Console.WriteLine("  ╚══════════════════════════════════════════════════════════════╝");
        Console.WriteLine($"  Runtime : {RuntimeInformation.FrameworkDescription}");
        Console.WriteLine($"  OS      : {RuntimeInformation.OSDescription}");
        Console.WriteLine($"  Date    : {DateTime.Now:yyyy-MM-dd HH:mm}");
        Console.WriteLine();
    }

    private static void Section(string title)
    {
        Console.WriteLine($"  ── {title} ──");
        Console.WriteLine();
    }

    private static void Heading(string title)
    {
        Console.WriteLine($"  ┌── {title}");
        Console.WriteLine();
    }

    private static string Dash(int n) => new('-', n);
}
