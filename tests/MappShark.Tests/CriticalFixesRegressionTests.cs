using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using MappShark.Consumer.NetStandard;
using MappShark.Generator;
using MappShark.Internal;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace MappShark.Tests;

// ─── Fixtures (public so the source generator emits code for them) ─────────────────────────────

public sealed class NullableQuantities
{
    public int? Quantity { get; set; }
    public int? Missing { get; set; }
    public List<int?> Values { get; set; } = new();
    public Dictionary<string, int?> Scores { get; set; } = new();
}

public sealed class Quantities
{
    public int Quantity { get; set; }
    public long Missing { get; set; } = -1;
    public List<int> Values { get; set; } = new();
    public Dictionary<string, int> Scores { get; set; } = new();
}

public sealed class TreeTag
{
    public string Label { get; set; } = string.Empty;
}

public sealed class TreeTagDto
{
    public string Label { get; set; } = string.Empty;
}

public sealed class TreeNode
{
    public string Name { get; set; } = string.Empty;
    public TreeNode? Parent { get; set; }
    public List<TreeNode>? Children { get; set; }
    public List<TreeTag>? Tags { get; set; }
}

public sealed class TreeNodeDto
{
    public string Name { get; set; } = string.Empty;
    public TreeNodeDto? Parent { get; set; }
    public List<TreeNodeDto>? Children { get; set; }
    public List<TreeTagDto>? Tags { get; set; }
}

public sealed class StaffMember
{
    public string Name { get; set; } = string.Empty;
    public Team? Team { get; set; }
}

public sealed class Team
{
    public string Title { get; set; } = string.Empty;
    public StaffMember? Lead { get; set; }
}

public sealed class StaffMemberDto
{
    public string Name { get; set; } = string.Empty;
    public TeamDto? Team { get; set; }
}

public sealed class TeamDto
{
    public string Title { get; set; } = string.Empty;
    public StaffMemberDto? Lead { get; set; }
}

public sealed class ChartPoint
{
    public int X { get; set; }
}

public sealed class ChartPointDto
{
    public int X { get; set; }
}

public sealed class ChartWidget
{
    // Lower-case "source." inside the identifier used to be corrupted by the nested-projection rewrite.
    public List<ChartPoint>? Datasource { get; set; }
}

public sealed class ChartWidgetDto
{
    public List<ChartPointDto>? Datasource { get; set; }
}

public sealed class ChartReport
{
    public ChartWidget? Widget { get; set; }
}

public sealed class ChartReportDto
{
    public ChartWidgetDto? Widget { get; set; }
}

/// <summary>
/// Regression tests for the critical generator fixes:
/// lossy primitive/struct "nested" mappings, Nullable&lt;T&gt; → T, recursive projections and
/// .NET Standard 2.0 consumers.
/// </summary>
public sealed class CriticalFixesRegressionTests
{
    // Private types are skipped by the generator → they exercise the reflection fallback.
    private sealed class PrivateNullableSource
    {
        public int? Quantity { get; set; }
        public List<int?> Values { get; set; } = new();
    }

    private sealed class PrivateNonNullableDestination
    {
        public int Quantity { get; set; } = -1;
        public List<int> Values { get; set; } = new();
    }

    private sealed class PrivateWideningSource
    {
        public string Name { get; set; } = string.Empty;
        public long Count { get; set; }
        public DateTimeOffset When { get; set; }
    }

    private sealed class PrivateNarrowingDestination
    {
        public string Name { get; set; } = string.Empty;
        public int Count { get; set; }
        public DateTime When { get; set; }
    }

    // ── 1. Lossy primitive / System struct conversions ──────────────────────────────────────

    [Theory]
    [InlineData("long", "int")]
    [InlineData("System.DateTimeOffset", "System.DateTime")]
    [InlineData("double", "decimal")]
    [InlineData("System.Guid", "System.TimeSpan")]
    public void IndexedPropertiesWithExplicitOnlyConversion_ReportMsp004_InsteadOfEmptyNestedMapper(string sourceType, string destinationType)
    {
        var result = RunGenerator($@"
using MappShark;
public sealed class SourceModel {{ [MapIndex(0)] public {sourceType} Value {{ get; set; }} }}
public sealed class DestinationModel {{ [MapIndex(0)] public {destinationType} Value {{ get; set; }} }}
public static class Usage {{ public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }}
");

        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "MSP004");
    }

    [Fact]
    public void SameNamePropertiesWithExplicitOnlyConversion_DoNotGenerateEmptyPrimitiveMappers()
    {
        var result = RunGenerator(@"
using System;
using MappShark;
public sealed class SourceModel { public string Name { get; set; } = """"; public long Count { get; set; } public DateTimeOffset When { get; set; } }
public sealed class DestinationModel { public string Name { get; set; } = """"; public int Count { get; set; } public DateTime When { get; set; } }
public static class Usage { public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }
");

        // Previously the generator registered System.Int64 → System.Int32 and DateTimeOffset → DateTime
        // "nested" mappers that returned new int() / new DateTime(): silent data loss.
        Assert.DoesNotContain("global::System.Int64, global::System.Int32", result.GeneratedSource);
        Assert.DoesNotContain("global::System.DateTimeOffset, global::System.DateTime", result.GeneratedSource);
        Assert.DoesNotContain("new global::System.Int32()", result.GeneratedSource);
    }

    [Fact]
    public void ReflectionFallback_ExplicitOnlyConversion_SkipsPropertyInsteadOfThrowing()
    {
        var result = Mapper.Map<PrivateWideningSource, PrivateNarrowingDestination>(
            new PrivateWideningSource { Name = "n", Count = 42, When = DateTimeOffset.UnixEpoch });

        // Previously: TypeInitializationException ("No suitable public constructor found for type 'System.Int32'").
        Assert.Equal("n", result.Name);
        Assert.Equal(0, result.Count);
        Assert.Equal(default, result.When);
    }

    // ── 2. Nullable<T> → T ──────────────────────────────────────────────────────────────────

    [Fact]
    public void NullableToNonNullable_GeneratedMapper_UsesValueOrDefault()
    {
        var source = new NullableQuantities
        {
            Quantity = 7,
            Missing = null,
            Values = new List<int?> { 1, null, 3 },
            Scores = new Dictionary<string, int?> { ["a"] = 5, ["b"] = null },
        };

        var result = Mapper.Map<NullableQuantities, Quantities>(source);

        Assert.True(MapperRegistry.TryGetMapper<NullableQuantities, Quantities>(out _));
        Assert.Equal(7, result.Quantity);
        Assert.Equal(0L, result.Missing);
        Assert.Equal(new[] { 1, 0, 3 }, result.Values);
        Assert.Equal(5, result.Scores["a"]);
        Assert.Equal(0, result.Scores["b"]);
    }

    [Fact]
    public void NullableToNonNullable_GeneratedCode_Compiles()
    {
        var result = RunGenerator(@"
using MappShark;
public sealed class SourceModel { [MapIndex(0)] public int? A { get; set; } public int? B { get; set; } }
public sealed class DestinationModel { [MapIndex(0)] public int A { get; set; } public long B { get; set; } }
public static class Usage { public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }
");

        Assert.Empty(result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Empty(result.OutputErrors);
        Assert.Contains("source.A.GetValueOrDefault()", result.GeneratedSource);
    }

    [Fact]
    public void NullableToNonNullable_Projection_UsesValueOrDefault()
    {
        var projected = new[] { new NullableQuantities { Quantity = 4, Missing = null } }
            .AsQueryable()
            .Select(Mapper.Projection<NullableQuantities, Quantities>())
            .Single();

        Assert.Equal(4, projected.Quantity);
        Assert.Equal(0L, projected.Missing);
    }

    [Fact]
    public void NullableToNonNullable_ReflectionFallback_MapsValueAndDefault()
    {
        var withValue = Mapper.Map<PrivateNullableSource, PrivateNonNullableDestination>(
            new PrivateNullableSource { Quantity = 9, Values = new List<int?> { 2, null } });
        var withNull = Mapper.Map<PrivateNullableSource, PrivateNonNullableDestination>(
            new PrivateNullableSource { Quantity = null });

        Assert.Equal(9, withValue.Quantity);
        Assert.Equal(new[] { 2, 0 }, withValue.Values);
        Assert.Equal(0, withNull.Quantity);
    }

    // ── 3. Self-referencing / mutually-referencing types ─────────────────────────────────────

    [Fact]
    public void SelfReferencingType_Map_MapsWholeGraph()
    {
        // Acyclic on purpose: object graphs with cycles are not supported yet (no reference tracking).
        var root = new TreeNode { Name = "root" };
        var child = new TreeNode { Name = "child", Parent = root, Tags = new List<TreeTag> { new() { Label = "t" } } };
        var grandChild = new TreeNode { Name = "grand", Parent = child };

        var dto = Mapper.Map<TreeNode, TreeNodeDto>(grandChild);

        Assert.Equal("grand", dto.Name);
        Assert.Equal("child", dto.Parent!.Name);
        Assert.Equal("root", dto.Parent.Parent!.Name);
        Assert.Equal("t", dto.Parent.Tags!.Single().Label);
    }

    [Fact]
    public void SelfReferencingType_Projection_IsTruncatedOneLevelDeep()
    {
        var root = new TreeNode { Name = "root" };
        var child = new TreeNode
        {
            Name = "child",
            Parent = root,
            Tags = new List<TreeTag> { new() { Label = "child-tag" } },
            Children = new List<TreeNode> { new() { Name = "grand" } },
        };
        var node = new TreeNode { Name = "node", Parent = child, Children = new List<TreeNode> { child } };

        var dto = new[] { node }
            .AsQueryable()
            .Select(Mapper.Projection<TreeNode, TreeNodeDto>())
            .Single();

        Assert.Equal("node", dto.Name);
        Assert.Equal("child", dto.Parent!.Name);
        Assert.Null(dto.Parent.Parent);          // recursion truncated
        Assert.Null(dto.Parent.Children);        // recursion truncated
        Assert.Equal("child-tag", dto.Parent.Tags!.Single().Label); // non-recursive members still projected
        var projectedChild = Assert.Single(dto.Children!);
        Assert.Equal("child", projectedChild.Name);
        Assert.Null(projectedChild.Children);
        Assert.Equal("child-tag", projectedChild.Tags!.Single().Label);
    }

    [Fact]
    public void MutuallyReferencingTypes_Projection_IsTruncated()
    {
        var staff = new StaffMember { Name = "ana" };
        var team = new Team { Title = "core", Lead = new StaffMember { Name = "lead", Team = new Team { Title = "other" } } };
        staff.Team = team;

        // Mapper.Projection alone does not trigger generation yet; a Map call registers the pair.
        Assert.Equal("lead", Mapper.Map<StaffMember, StaffMemberDto>(staff).Team!.Lead!.Name);

        var dto = new[] { staff }
            .AsQueryable()
            .Select(Mapper.Projection<StaffMember, StaffMemberDto>())
            .Single();

        Assert.Equal("core", dto.Team!.Title);
        Assert.Equal("lead", dto.Team.Lead!.Name);
        Assert.Null(dto.Team.Lead.Team);
    }

    [Fact]
    public void SelfReferencingType_GeneratedCode_CompilesWithoutDanglingProjectKnown()
    {
        var result = RunGenerator(@"
using System.Collections.Generic;
using MappShark;
public sealed class Category { public string Name { get; set; } = """"; public Category? Parent { get; set; } public List<Category>? Children { get; set; } }
public sealed class CategoryDto { public string Name { get; set; } = """"; public CategoryDto? Parent { get; set; } public List<CategoryDto>? Children { get; set; } }
public static class Usage { public static CategoryDto Map(Category s) => Mapper.Map<Category, CategoryDto>(s); }
");

        Assert.DoesNotContain("ProjectKnown<", result.GeneratedSource);
        Assert.Empty(result.OutputErrors);
    }

    [Fact]
    public void NestedProjection_PropertyNameContainingLowercaseSource_IsNotCorrupted()
    {
        var report = new ChartReport { Widget = new ChartWidget { Datasource = new List<ChartPoint> { new() { X = 3 } } } };

        // Mapper.Projection alone does not trigger generation yet; a Map call registers the pair.
        Assert.Equal(3, Mapper.Map<ChartReport, ChartReportDto>(report).Widget!.Datasource!.Single().X);

        var dto = new[] { report }
            .AsQueryable()
            .Select(Mapper.Projection<ChartReport, ChartReportDto>())
            .Single();

        Assert.Equal(3, dto.Widget!.Datasource!.Single().X);
    }

    // ── 5. .NET Standard 2.0 / C# < 9 consumers ──────────────────────────────────────────────

    [Fact]
    public void NetStandard20Consumer_UsesGeneratedMapper()
    {
        // The consumer project only compiles if the ModuleInitializerAttribute polyfill is emitted.
        var result = ConsumerMappings.Map(new ConsumerSource { Id = 1, Name = "x", Quantity = null });

        Assert.Equal(1, result.Id);
        Assert.Equal("x", result.Name);
        Assert.Equal(0, result.Quantity);
        // Registered by the consumer assembly's module initializer, i.e. generated code, not reflection.
        Assert.True(MapperRegistry.TryGetMapper<ConsumerSource, ConsumerDestination>(out _));
    }

    [Fact]
    public void LanguageVersionBelowCSharp9_ReportsMsp018AndGeneratesNothing()
    {
        var result = RunGenerator(SimpleUsage, LanguageVersion.CSharp7_3);

        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "MSP018" && d.Severity == DiagnosticSeverity.Warning);
        Assert.Empty(result.GeneratedTrees);
        Assert.Empty(result.OutputErrors);
    }

    [Fact]
    public void ModuleInitializerPolyfill_IsNotEmitted_WhenFrameworkProvidesAttribute()
    {
        var result = RunGenerator(SimpleUsage);

        Assert.DoesNotContain(result.GeneratedTrees, t => t.FilePath.EndsWith("ModuleInitializerAttribute.g.cs", StringComparison.Ordinal));
        Assert.Empty(result.OutputErrors);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────────────────

    private const string SimpleUsage = @"
using MappShark;
public sealed class SourceModel { public int Id { get; set; } }
public sealed class DestinationModel { public int Id { get; set; } }
public static class Usage { public static DestinationModel Map(SourceModel s) { return Mapper.Map<SourceModel, DestinationModel>(s); } }
";

    private sealed record GeneratorResult(
        ImmutableArray<Diagnostic> GeneratorDiagnostics,
        ImmutableArray<SyntaxTree> GeneratedTrees,
        string GeneratedSource,
        IReadOnlyList<Diagnostic> OutputErrors);

    private static GeneratorResult RunGenerator(string sourceCode, LanguageVersion languageVersion = LanguageVersion.Latest)
    {
        var parseOptions = new CSharpParseOptions(languageVersion);
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode, parseOptions);

        var references = (((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
                ?.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>())
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(Mapper).Assembly.Location))
            .ToList();

        var compilation = CSharpCompilation.Create(
            assemblyName: "CriticalFixesRegressionTests",
            syntaxTrees: new[] { syntaxTree },
            references: references,
            options: new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: languageVersion.MapSpecifiedToEffectiveVersion() >= LanguageVersion.CSharp8
                    ? NullableContextOptions.Enable
                    : NullableContextOptions.Disable));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new[] { new IndexedMapSourceGenerator().AsSourceGenerator() },
            parseOptions: parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

        var runResult = driver.GetRunResult();
        var generatedTrees = runResult.GeneratedTrees;
        var generatedSource = string.Join("\n", generatedTrees.Select(t => t.ToString()));
        var outputErrors = outputCompilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToList();

        return new GeneratorResult(runResult.Diagnostics, generatedTrees, generatedSource, outputErrors);
    }
}
