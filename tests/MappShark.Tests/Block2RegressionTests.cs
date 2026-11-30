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

public sealed class BlogContact
{
    public string Email { get; set; } = string.Empty;
    public int? Floor { get; set; }
}

public sealed class BlogAuthor
{
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public BlogContact? Contact { get; set; }
}

public sealed class BlogPost
{
    public int Id { get; set; }
    public BlogAuthor? Author { get; set; }
}

public sealed class BlogPostDto
{
    public int Id { get; set; }
    [MapFrom("Author.Name")] public string? AuthorName { get; set; }
    [MapFrom("Author.Age")] public int AuthorAge { get; set; } = -1;
    [MapFrom("Author.Age")] public int? AuthorAgeOrNull { get; set; } = -1;
    [MapFrom("Author.Contact.Email")] public string? Email { get; set; }
    [MapFrom("Author.Contact.Floor")] public int Floor { get; set; } = -1;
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

    // ── 9. Dot-path ─────────────────────────────────────────────────────────────────────────

    private sealed class PrivateBlogPost
    {
        public BlogAuthor? Author { get; set; }
    }

    private sealed class PrivateBlogPostDto
    {
        [MapFrom("Author.Age")] public int AuthorAge { get; set; } = -1;
        [MapFrom("Author.Contact.Email")] public string? Email { get; set; } = "unset";
    }

    [Fact]
    public void DotPath_NullIntermediate_GeneratedMapperYieldsNullOrDefault()
    {
        var dto = Mapper.Map<BlogPost, BlogPostDto>(new BlogPost { Id = 1, Author = null });

        Assert.True(MapperRegistry.TryGetMapper<BlogPost, BlogPostDto>(out _));
        Assert.Equal(1, dto.Id);
        Assert.Null(dto.AuthorName);
        Assert.Equal(0, dto.AuthorAge);
        Assert.Null(dto.AuthorAgeOrNull);
        Assert.Null(dto.Email);
        Assert.Equal(0, dto.Floor);
    }

    [Fact]
    public void DotPath_FullGraph_GeneratedMapperNavigatesAllLevels()
    {
        var dto = Mapper.Map<BlogPost, BlogPostDto>(NewBlogPost());

        Assert.Equal("ana", dto.AuthorName);
        Assert.Equal(30, dto.AuthorAge);
        Assert.Equal(30, dto.AuthorAgeOrNull);
        Assert.Equal("ana@x.com", dto.Email);
        Assert.Equal(4, dto.Floor);
    }

    [Fact]
    public void DotPath_IsIncludedInProjections()
    {
        var dto = new[] { NewBlogPost() }.AsQueryable().Select(Mapper.Projection<BlogPost, BlogPostDto>()).Single();

        Assert.Equal("ana", dto.AuthorName);
        Assert.Equal(30, dto.AuthorAge);
        Assert.Equal(30, dto.AuthorAgeOrNull);
        Assert.Equal("ana@x.com", dto.Email);
        Assert.Equal(4, dto.Floor);
    }

    [Fact]
    public void DotPath_NullIntermediate_ReflectionFallbackYieldsNullOrDefault()
    {
        var dto = Mapper.Map<PrivateBlogPost, PrivateBlogPostDto>(new PrivateBlogPost { Author = null });

        Assert.Equal(0, dto.AuthorAge);
        Assert.Null(dto.Email);
    }

    [Fact]
    public void DotPath_IncompatibleFinalType_ReportsMsp004InsteadOfUncompilableCode()
    {
        var result = GeneratorHarness.Run(@"
using MappShark;
public sealed class Author { public string Name { get; set; } = """"; }
public sealed class SourceModel { public Author? Author { get; set; } }
public sealed class DestinationModel { [MapFrom(""Author.Name"")] public int AuthorName { get; set; } }
public static class Usage { public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }
");

        var error = Assert.Single(result.Errors("MSP004"));
        Assert.StartsWith("[MapFrom(\"Author.Name\")]", error.GetMessage());
        Assert.DoesNotContain(result.OutputErrors, d => d.Location.SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) == true);
    }

    private static BlogPost NewBlogPost() => new()
    {
        Id = 1,
        Author = new BlogAuthor { Name = "ana", Age = 30, Contact = new BlogContact { Email = "ana@x.com", Floor = 4 } },
    };

    // ── 10. Reflection fallback (private types are skipped by the generator) ────────────────

    private sealed record PrivateLine(string Sku, int Qty);
    private sealed record PrivateLineDto(string Sku, long Qty);

    private sealed class PrivateOrder
    {
        public PrivateLine? Main { get; set; }
        public List<PrivateLine> Lines { get; set; } = new();
    }

    private sealed class PrivateOrderDto
    {
        public PrivateLineDto? Main { get; set; }
        public List<PrivateLineDto> Lines { get; set; } = new();
    }

    private sealed class PrivateNumbers
    {
        public int Int { get; set; }
        public float Float { get; set; }
        public char Char { get; set; }
        public long? NullableLong { get; set; }
        public int? NullInt { get; set; }
        public DateTime When { get; set; }
        public List<int> Values { get; set; } = new();
    }

    private sealed class PrivateWideNumbers
    {
        public long Int { get; set; }
        public double Float { get; set; }
        public int Char { get; set; }
        public double NullableLong { get; set; } = -1;
        public double NullInt { get; set; } = -1;
        public DateTimeOffset When { get; set; }
        public List<decimal> Values { get; set; } = new();
    }

    private sealed class PrivateIndexed
    {
        public string Name { get; set; } = string.Empty;
        public string this[int index] { get => Name; set => Name = value; }
    }

    private class PrivateBase
    {
        public object? Value { get; set; }
    }

    private sealed class PrivateDerived : PrivateBase
    {
        public new string? Value { get; set; }
    }

    private sealed class PrivateDerivedDto
    {
        public string? Value { get; set; }
    }

    private sealed class PrivateDictionarySource
    {
        public int Id { get; set; }
        public Dictionary<string, int> Scores { get; set; } = new();
    }

    private sealed class PrivateDictionaryDestination
    {
        public int Id { get; set; }
        public Dictionary<object, int>? Scores { get; set; }
    }

    private sealed class PrivateIndexedSource
    {
        [MapIndex(0)] public int Id { get; set; }
    }

    private sealed class PrivateMissingIndexDestination
    {
        [MapIndex(0)] public int Id { get; set; }
        [MapIndex(1)] public int Missing { get; set; }
    }

    [Fact]
    public void ReflectionFallback_NestedPositionalRecords_AreMapped()
    {
        // Previously: "violates the constraint of type 'TDestination'" (stale `new()` constraint).
        var dto = Mapper.Map<PrivateOrder, PrivateOrderDto>(new PrivateOrder
        {
            Main = new PrivateLine("a", 1),
            Lines = { new PrivateLine("b", 2) },
        });

        Assert.Equal(new PrivateLineDto("a", 1), dto.Main);
        Assert.Equal(new PrivateLineDto("b", 2), Assert.Single(dto.Lines));
    }

    [Fact]
    public void ReflectionFallback_ImplicitConversions_MatchGeneratedCode()
    {
        var when = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var dto = Mapper.Map<PrivateNumbers, PrivateWideNumbers>(new PrivateNumbers
        {
            Int = 5,
            Float = 1.5f,
            Char = 'A',
            NullableLong = 7,
            NullInt = null,
            When = when,
            Values = { 1, 2 },
        });

        Assert.Equal(5L, dto.Int);              // int → long
        Assert.Equal(1.5d, dto.Float);          // float → double
        Assert.Equal(65, dto.Char);             // char → int
        Assert.Equal(7d, dto.NullableLong);     // long? → double
        Assert.Equal(0d, dto.NullInt);          // null int? → default(double)
        Assert.Equal(new DateTimeOffset(when), dto.When); // implicit operator
        Assert.Equal(new[] { 1m, 2m }, dto.Values);       // element conversion
    }

    [Fact]
    public void ReflectionFallback_ConfigurationError_ThrowsInvalidOperationExceptionEveryTime()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var exception = Assert.Throws<InvalidOperationException>(() =>
                Mapper.Map<PrivateIndexedSource, PrivateMissingIndexDestination>(new PrivateIndexedSource()));
            Assert.Contains("[MapIndex(1)]", exception.Message);
        }
    }

    [Fact]
    public void ReflectionFallback_IndexersAndHiddenProperties_AreHandled()
    {
        Assert.Equal("x", Mapper.Map<PrivateIndexed, PrivateIndexed>(new PrivateIndexed { Name = "x" }).Name);
        Assert.Equal("v", Mapper.Map<PrivateDerived, PrivateDerivedDto>(new PrivateDerived { Value = "v" }).Value);
    }

    [Fact]
    public void ReflectionFallback_DictionaryWithIncompatibleKeyType_IsSkipped()
    {
        var dto = Mapper.Map<PrivateDictionarySource, PrivateDictionaryDestination>(
            new PrivateDictionarySource { Id = 3, Scores = { ["a"] = 1 } });

        Assert.Equal(3, dto.Id);
        Assert.Null(dto.Scores);
    }

    [Fact]
    public void Generator_TypesWithIndexers_GenerateCompilableCode()
    {
        var result = GeneratorHarness.Run(@"
using MappShark;
public sealed class SourceModel { public string Name { get; set; } = """"; public string this[int i] { get => Name; set => Name = value; } }
public sealed class DestinationModel { public string Name { get; set; } = """"; public string this[int i] { get => Name; set => Name = value; } }
public static class Usage { public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }
");

        Assert.Empty(result.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.DoesNotContain("this[]", result.GeneratedSource);
        Assert.Empty(result.OutputErrors);
    }
}
