using System;
using System.Collections.Generic;
using System.Linq;
using MappShark.Internal;
using Microsoft.CodeAnalysis;
using Xunit;

namespace MappShark.Tests;

// ─── Fixtures (public so the source generator emits code for them) ─────────────────────────────

public sealed class SignUpRequest
{
    public string Email { get; set; } = string.Empty;
    public bool IsAdmin { get; set; }
    public string PasswordHash { get; set; } = string.Empty;
}

public sealed class AccountEntity
{
    public string Email { get; set; } = string.Empty;
    [MapIgnore] public bool IsAdmin { get; set; }
    [MapIgnore] public string PasswordHash { get; set; } = string.Empty;
}

public sealed class AccountProfileDto
{
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = "not-mapped";
}

public sealed record AccountSummary(string Email, [MapIgnore] string? PasswordHash);

public sealed record AccountCard(string Email)
{
    public string? Nickname { get; init; }
}

public sealed class AccountWithNickname
{
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
}

/// <summary>Regression tests for block 3: [MapIgnore], cycle protection and profile registry safety.</summary>
public sealed class Block3SafetyTests
{
    // ── [MapIgnore] ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void MapIgnore_OnDestination_PreventsOverPosting()
    {
        var entity = Mapper.Map<SignUpRequest, AccountEntity>(
            new SignUpRequest { Email = "a@x.com", IsAdmin = true, PasswordHash = "injected" });

        Assert.True(MapperRegistry.TryGetMapper<SignUpRequest, AccountEntity>(out _));
        Assert.Equal("a@x.com", entity.Email);
        Assert.False(entity.IsAdmin);
        Assert.Equal(string.Empty, entity.PasswordHash);
    }

    [Fact]
    public void MapIgnore_OnSource_PreventsLeakingIntoOutputModels()
    {
        var dto = Mapper.Map<AccountEntity, AccountProfileDto>(
            new AccountEntity { Email = "a@x.com", PasswordHash = "secret" });

        Assert.Equal("a@x.com", dto.Email);
        Assert.Equal("not-mapped", dto.PasswordHash);

        var projected = new[] { new AccountEntity { Email = "b@x.com", PasswordHash = "secret" } }
            .AsQueryable()
            .Select(Mapper.Projection<AccountEntity, AccountProfileDto>())
            .Single();
        Assert.Equal("not-mapped", projected.PasswordHash);
    }

    [Fact]
    public void MapIgnore_OnPositionalParameter_ReceivesDefault_InGeneratedCode()
    {
        var summary = Mapper.Map<AccountWithNickname, AccountSummary>(
            new AccountWithNickname { Email = "a@x.com", PasswordHash = "secret" });

        // Ignored / orphan constructor parameters used to send the whole pair to the reflection fallback.
        Assert.True(MapperRegistry.TryGetMapper<AccountWithNickname, AccountSummary>(out _));
        Assert.Equal(new AccountSummary("a@x.com", null), summary);
    }

    [Fact]
    public void PositionalRecord_WithExtraInitProperty_IsGenerated()
    {
        // Properties declared outside the parameter list used to be emitted as constructor arguments (CS1739).
        var card = Mapper.Map<AccountWithNickname, AccountCard>(
            new AccountWithNickname { Email = "a@x.com", Nickname = "ana" });

        Assert.True(MapperRegistry.TryGetMapper<AccountWithNickname, AccountCard>(out _));
        Assert.Equal("a@x.com", card.Email);
        Assert.Equal("ana", card.Nickname);
    }

    private sealed class PrivateRequest
    {
        public string Name { get; set; } = string.Empty;
        public bool IsAdmin { get; set; }
    }

    private sealed class PrivateEntity
    {
        public string Name { get; set; } = string.Empty;
        [MapIgnore] public bool IsAdmin { get; set; }
    }

    [Fact]
    public void MapIgnore_IsRespectedByTheReflectionFallback()
    {
        var entity = Mapper.Map<PrivateRequest, PrivateEntity>(new PrivateRequest { Name = "n", IsAdmin = true });

        Assert.Equal("n", entity.Name);
        Assert.False(entity.IsAdmin);
    }

    [Fact]
    public void MapIgnore_SilencesNameBasedMismatchWarning()
    {
        var result = GeneratorHarness.Run(@"
using MappShark;
public sealed class SourceModel { public int Id { get; set; } public string Code { get; set; } = """"; }
public sealed class DestinationModel { public int Id { get; set; } [MapIgnore] public int Code { get; set; } }
public static class Usage { public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }
");

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.OutputErrors);
    }

    [Theory]
    [InlineData("public string Secret { get; set; } = \"\";", "[MapIgnore][MapIndex(0)] public string Secret { get; set; } = \"\";", "is also annotated with [MapIndex]")]
    [InlineData("public string Secret { get; set; } = \"\";", "[MapIgnore][MapFrom(\"Secret\")] public string Other { get; set; } = \"\";", "is also annotated with [MapFrom]")]
    [InlineData("[MapIgnore] public string Secret { get; set; } = \"\";", "[MapFrom(\"Secret\")] public string Other { get; set; } = \"\";", "is referenced by [MapFrom(\"Secret\")]")]
    [InlineData("[MapIgnore][MapTo(\"Other\")] public string Secret { get; set; } = \"\";", "public string Other { get; set; } = \"\";", "is also annotated with [MapTo]")]
    [InlineData("[MapTo(\"Other\")] public string Secret { get; set; } = \"\";", "[MapIgnore] public string Other { get; set; } = \"\";", "is the target of [MapTo(\"Other\")]")]
    [InlineData("public Inner Child { get; set; } = new();", "[MapFrom(\"Child.Hidden\")] public string Other { get; set; } = \"\";", "is referenced by [MapFrom(\"Child.Hidden\")]")]
    public void MapIgnore_ConflictingWithExplicitMapping_ReportsMsp021(string sourceMember, string destinationMember, string expectedReason)
    {
        var result = GeneratorHarness.Run($@"
using MappShark;
public sealed class Inner {{ [MapIgnore] public string Hidden {{ get; set; }} = """"; }}
public sealed class SourceModel {{ {sourceMember} }}
public sealed class DestinationModel {{ {destinationMember} }}
public static class Usage {{ public static DestinationModel Map(SourceModel s) => Mapper.Map<SourceModel, DestinationModel>(s); }}
");

        var error = Assert.Single(result.Errors("MSP021"));
        Assert.Contains(expectedReason, error.GetMessage());
    }

    [Fact]
    public void MapIgnore_TargetOfForMember_ReportsMsp021()
    {
        var result = GeneratorHarness.Run(@"
using MappShark;
public sealed class SourceModel { public string Name { get; set; } = """"; }
public sealed class DestinationModel { [MapIgnore] public string Display { get; set; } = """"; }
public sealed class P : MappSharkProfile
{
    public P() { CreateMap<SourceModel, DestinationModel>().ForMember(d => d.Display, s => s.Name); }
}
");

        var error = Assert.Single(result.Errors("MSP021"));
        Assert.Contains("is the target of a ForMember override", error.GetMessage());
    }
}
