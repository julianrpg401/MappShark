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
}
