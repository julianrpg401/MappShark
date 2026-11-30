using System;
using System.Collections.Generic;
using System.Linq;
using MappShark.Internal;
using Microsoft.CodeAnalysis;
using Xunit;

namespace MappShark.Tests;

// ─── Fixtures (public so the source generator emits code for them) ─────────────────────────────

public sealed class BulkItem
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public sealed class BulkItemDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

/// <summary>
/// Regression tests for block 2: generator entry points, name-based mismatches, ForMember,
/// dot-path null safety and the reflection fallback.
/// </summary>
public sealed class Block2RegressionTests
{
    // ── 6. MapMany / Projection trigger generation ───────────────────────────────────────────

    [Fact]
    public void MapManyOnly_PairIsGenerated()
    {
        // BulkItem → BulkItemDto is only ever used through MapMany in this assembly.
        var result = Mapper.MapMany<BulkItem, BulkItemDto>(new[] { new BulkItem { Id = 1, Name = "a" } });

        Assert.Equal("a", Assert.Single(result).Name);
        Assert.True(MapperRegistry.TryGetMapper<BulkItem, BulkItemDto>(out _));
    }

    [Theory]
    [InlineData("Mapper.MapMany<SourceModel, DestinationModel>(new SourceModel[0])")]
    [InlineData("Mapper.Projection<SourceModel, DestinationModel>()")]
    public void MapManyOrProjectionOnly_GeneratesMapperAndProjection(string call)
    {
        var result = GeneratorHarness.Run($@"
using MappShark;
public sealed class SourceModel {{ public int Id {{ get; set; }} }}
public sealed class DestinationModel {{ public int Id {{ get; set; }} }}
public static class Usage {{ public static object Run() => {call}; }}
");

        Assert.Contains("MapperRegistry.Register<global::SourceModel, global::DestinationModel>", result.GeneratedSource);
        Assert.Contains("MapperRegistry.RegisterProjection<global::SourceModel, global::DestinationModel>", result.GeneratedSource);
        Assert.Empty(result.OutputErrors);
    }

    // ── 7. Name-based mismatches are warnings; explicit ones name their origin ───────────────

    [Fact]
    public void SameNameIncompatibleProperties_ReportMsp019Warning_AndStillGenerateThePair()
    {
        var result = GeneratorHarness.Run(@"
using MappShark;
public enum Status { Active, Inactive }
public sealed class SourceModel { public int Id { get; set; } public string Code { get; set; } = """"; public Status State { get; set; } public long Count { get; set; } }
public sealed class DestinationModel { public int Id { get; set; } public int Code { get; set; } public int State { get; set; } public int Count { get; set; } }
public static class Usage { public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }
");

        Assert.Empty(result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Equal(new[] { "Code", "Count", "State" },
            result.Warnings("MSP019").Select(d => d.GetMessage()).Select(m => m.Split('\'')[1].Split('.')[1]).OrderBy(n => n));
        Assert.Contains("destination.Id = source.Id;", result.GeneratedSource);
        Assert.DoesNotContain("destination.Code", result.GeneratedSource);
        Assert.Empty(result.OutputErrors);
    }

    [Theory]
    [InlineData("[MapFrom(\"Code\")] public int Number { get; set; }", "public string Code { get; set; } = \"\";", "[MapFrom(\"Code\")]")]
    [InlineData("public int Number { get; set; }", "[MapTo(\"Number\")] public string Code { get; set; } = \"\";", "[MapTo(\"Number\")]")]
    public void ExplicitOverrideWithIncompatibleTypes_ReportsMsp004NamingTheAttribute(string destinationMember, string sourceMember, string expectedOrigin)
    {
        var result = GeneratorHarness.Run($@"
using MappShark;
public sealed class SourceModel {{ {sourceMember} }}
public sealed class DestinationModel {{ {destinationMember} }}
public static class Usage {{ public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }}
");

        var error = Assert.Single(result.Errors("MSP004"));
        Assert.StartsWith(expectedOrigin, error.GetMessage());
        Assert.DoesNotContain("MapIndex", error.GetMessage());
    }

    [Fact]
    public void FailingNameBasedCandidate_DoesNotClearEarlierErrors()
    {
        // MSP014 on the first property used to be wiped by `hasErrors = false` when a later same-name
        // property failed, so the pair was generated even though the configuration was invalid.
        var result = GeneratorHarness.Run(@"
using MappShark;
public sealed class SourceModel { public string Code { get; set; } = """"; }
public sealed class DestinationModel { [MapFrom(""DoesNotExist"")] public int Number { get; set; } public int Code { get; set; } }
public static class Usage { public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }
");

        Assert.Single(result.Errors("MSP014"));
        Assert.DoesNotContain("Register<global::SourceModel, global::DestinationModel>", result.GeneratedSource);
    }

    [Fact]
    public void FailingNameBasedCandidate_DoesNotRegisterItsNestedDependencies()
    {
        var result = GeneratorHarness.Run(@"
using System.Collections.Generic;
using System.Collections.ObjectModel;
using MappShark;
public sealed class Line { public int Qty { get; set; } }
public sealed class LineDto { public int Qty { get; set; } }
public sealed class SourceModel { public int Id { get; set; } public List<Line> Lines { get; set; } = new(); }
public sealed class DestinationModel { public int Id { get; set; } public ReadOnlyCollection<LineDto>? Lines { get; set; } }
public static class Usage { public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }
");

        Assert.Single(result.Warnings("MSP019"));
        Assert.Empty(result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.DoesNotContain("global::Line, global::LineDto", result.GeneratedSource);
        Assert.Empty(result.OutputErrors);
    }
}
