using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using MappShark.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MappShark.Tests;

internal sealed record GeneratorResult(
    ImmutableArray<Diagnostic> GeneratorDiagnostics,
    ImmutableArray<SyntaxTree> GeneratedTrees,
    string GeneratedSource,
    IReadOnlyList<Diagnostic> OutputErrors)
{
    public IEnumerable<Diagnostic> Errors(string id)
        => GeneratorDiagnostics.Where(d => d.Id == id && d.Severity == DiagnosticSeverity.Error);

    public IEnumerable<Diagnostic> Warnings(string id)
        => GeneratorDiagnostics.Where(d => d.Id == id && d.Severity == DiagnosticSeverity.Warning);
}

/// <summary>
/// Runs <see cref="IndexedMapSourceGenerator"/> over in-memory source and compiles the result, so tests can
/// assert both on generator diagnostics and on the validity of the generated code.
/// </summary>
internal static class GeneratorHarness
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(() =>
        (((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            ?.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>())
        .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
        .Append(MetadataReference.CreateFromFile(typeof(Mapper).Assembly.Location))
        .ToList());

    public static GeneratorResult Run(string sourceCode, LanguageVersion languageVersion = LanguageVersion.Latest)
    {
        var parseOptions = new CSharpParseOptions(languageVersion);
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode, parseOptions);

        var compilation = CSharpCompilation.Create(
            assemblyName: "GeneratorHarness",
            syntaxTrees: new[] { syntaxTree },
            references: References.Value,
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
