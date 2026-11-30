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

public enum TicketPriority { Low, High }

public sealed class Ticket
{
    public string Title { get; set; } = string.Empty;
    public TicketPriority Priority { get; set; }
}

public sealed class TicketDto
{
    public string Title { get; set; } = string.Empty;
    public bool IsUrgent { get; set; }
    public string Slug { get; set; } = string.Empty;
}

public static class TicketTextExtensions
{
    public static string ToSlug(this string value) => value.Trim().ToLowerInvariant().Replace(' ', '-');
}

// The generated resolver lives in namespace MappShark.Generated, where neither TicketPriority nor the
// ToSlug extension are in scope: this profile only compiles if ForMember resolvers are fully qualified.
public sealed class TicketMappingProfile : MappSharkProfile
{
    public const string SlugPrefix = "t-";

    public TicketMappingProfile()
    {
        CreateMap<Ticket, TicketDto>()
            .ForMember(d => d.IsUrgent, (Ticket t) => t.Priority == TicketPriority.High)
            .ForMember(d => d.Slug, t =>
            {
                return SlugPrefix + t.Title.ToSlug();
            });
    }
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

    // ── 8. ForMember ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ForMember_WithConsumerTypesExtensionsAndConstants_IsGenerated()
    {
        var dto = Mapper.Map<Ticket, TicketDto>(new Ticket { Title = " Disk Full ", Priority = TicketPriority.High });

        Assert.True(MapperRegistry.TryGetMapper<Ticket, TicketDto>(out _));
        Assert.True(dto.IsUrgent);
        Assert.Equal("t-disk-full", dto.Slug);
        Assert.Equal(" Disk Full ", dto.Title);
    }

    private const string ForMemberModels = @"
namespace App.Models
{
    public enum Kind { A, B }
    public sealed class Src { public int Id { get; set; } public Kind K { get; set; } public string First { get; set; } = """"; public int x { get; set; } }
    public sealed class Dst { public int Id { get; set; } public bool IsA { get; set; } public string Display { get; set; } = """"; public int Y { get; set; } public string ReadOnly { get; } = """"; }
}
namespace App.Text
{
    public static class TextExtensions { public static string Shout(this string value) => value.ToUpperInvariant() + ""!""; }
}
";

    private static GeneratorResult RunProfile(string profileBody, string extraMembers = "")
        => GeneratorHarness.Run(ForMemberModels + $@"
namespace App.Profiles
{{
    using App.Models;
    using App.Text;
    using MappShark;

    public sealed class P : MappSharkProfile
    {{
        {extraMembers}
        public P()
        {{
            {profileBody}
        }}
    }}
}}
");

    [Theory]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.IsA, s => s.K == Kind.A);", "global::App.Models.Kind.A")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.Display, s => s.First.Shout());", "global::App.Text.TextExtensions.Shout(source.First)")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.Display, (Src s) => s.First + \"!\");", "destination.Display = (source.First + \"!\")")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.Display, s => { return s.First; });", "destination.Display = (source.First)")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.Y, x => x.x);", "destination.Y = (source.x)")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.Display, s => Prefix + s.First);", "global::App.Profiles.P.Prefix + source.First")]
    public void ForMember_SupportedForms_GenerateCompilableCode(string profileBody, string expectedFragment)
    {
        var result = RunProfile(profileBody, extraMembers: "public const string Prefix = \"p\";");

        Assert.Empty(result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains(expectedFragment, result.GeneratedSource);
        Assert.Empty(result.OutputErrors);
    }

    [Theory]
    [InlineData("var suffix = \"!\"; CreateMap<Src, Dst>().ForMember(d => d.Display, s => s.First + suffix);", "", "captures 'suffix'")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.Display, s => s.First + _suffix);", "private readonly string _suffix = \"!\";", "instance member")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.Display, s => this._suffix);", "private readonly string _suffix = \"!\";", "'this'")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.Display, s => Decorate(s.First));", "private static string Decorate(string v) => v;", "not accessible")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.Display, Resolve);", "private static string Resolve(Src s) => s.First;", "must be a lambda")]
    [InlineData("var map = CreateMap<Src, Dst>(); map.ForMember(d => d.Display, s => s.First);", "", "chained directly to CreateMap")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.ReadOnly, s => s.First);", "", "no public setter")]
    [InlineData("CreateMap<Src, Dst>().ForMember(d => d.Display, s => s.First.Select(source => source).First().ToString());", "", "conflicts with the generated mapper parameter")]
    public void ForMember_UnsupportedForms_ReportMsp020InsteadOfBrokenOrMissingCode(string profileBody, string extraMembers, string expectedReason)
    {
        var result = RunProfile(profileBody, extraMembers);

        var error = Assert.Single(result.Errors("MSP020"));
        Assert.Contains(expectedReason, error.GetMessage());
        // The pair is not generated with a missing or uncompilable member; no CS errors leak from generated code.
        Assert.DoesNotContain(result.OutputErrors, d => d.Location.SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) == true);
    }
}
