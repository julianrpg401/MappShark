using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace MappShark.Generator;

[Generator(LanguageNames.CSharp)]
public sealed partial class IndexedMapSourceGenerator : IIncrementalGenerator
{
    private const string MapperMetadataName = "MappShark.Mapper";
    private const string MapIndexAttributeMetadataName = "MappShark.MapIndexAttribute";
    private const string MapConverterAttributeMetadataName = "MappShark.MapConverterAttribute";
    private const string MapValueConverterInterfaceMetadataName = "MappShark.IMapValueConverter`2";
    private const string ListTypeMetadataName = "System.Collections.Generic.List`1";

    private static readonly DiagnosticDescriptor DuplicateSourceIndexDescriptor = new(
        id: "MSP001",
        title: "Duplicate source map index",
        messageFormat: "Type '{0}' contains duplicate [MapIndex({1})] in source properties.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Source types must not contain duplicated map indexes.");

    private static readonly DiagnosticDescriptor DuplicateDestinationIndexDescriptor = new(
        id: "MSP002",
        title: "Duplicate destination map index",
        messageFormat: "Type '{0}' contains duplicate [MapIndex({1})] in destination properties.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Destination types must not contain duplicated map indexes.");

    private static readonly DiagnosticDescriptor MissingSourceIndexDescriptor = new(
        id: "MSP003",
        title: "Destination index has no source counterpart",
        messageFormat: "Destination property '{0}.{1}' has [MapIndex({2})] but source type '{3}' does not define that index.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Every indexed destination property must have a compatible indexed source property.");

    private static readonly DiagnosticDescriptor IncompatibleTypeDescriptor = new(
        id: "MSP004",
        title: "Mapped properties are not type-compatible",
        messageFormat: "{0} is incompatible: source '{1}.{2}' ({3}) cannot map to destination '{4}.{5}' ({6})",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Properties mapped explicitly ([MapIndex], [MapFrom], [MapTo]) must be implicitly assignable or map-compatible. Use [MapConverter] or ForMember for other conversions.");

    private static readonly DiagnosticDescriptor SourceGetterDescriptor = new(
        id: "MSP005",
        title: "Indexed source property must be readable",
        messageFormat: "Source property '{0}.{1}' has [MapIndex({2})] but does not expose a public getter.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Indexed source properties require a public getter.");

    private static readonly DiagnosticDescriptor DestinationSetterDescriptor = new(
        id: "MSP006",
        title: "Indexed destination property must be writable",
        messageFormat: "Destination property '{0}.{1}' has [MapIndex({2})] but does not expose a public setter.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Indexed destination properties require a public setter.");

    private static readonly DiagnosticDescriptor StaticIndexedPropertyDescriptor = new(
        id: "MSP007",
        title: "Static indexed properties are not supported",
        messageFormat: "Property '{0}.{1}' has [MapIndex({2})] but is static. Only instance properties are supported.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "MapIndex can only be used on instance properties.");

    private static readonly DiagnosticDescriptor InvalidIndexDescriptor = new(
        id: "MSP008",
        title: "Map index must be non-negative",
        messageFormat: "Property '{0}.{1}' uses [MapIndex({2})]. Index must be zero or greater.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "MapIndex values must be greater than or equal to zero.");

    private static readonly DiagnosticDescriptor InvalidConverterDescriptor = new(
        id: "MSP009",
        title: "Invalid property converter",
        messageFormat: "Property '{0}.{1}' declares converter '{2}', but it must implement IMapValueConverter<{3}, {4}>.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Converters must implement IMapValueConverter<TSourceMember, TDestinationMember> with matching generic arguments.");

    private static readonly DiagnosticDescriptor ConverterInstantiationDescriptor = new(
        id: "MSP010",
        title: "Converter must be instantiable",
        messageFormat: "Converter '{0}' used by '{1}.{2}' must be a non-abstract type with a public parameterless constructor.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Converters must be instantiable to be used by generated mappers.");

    private static readonly DiagnosticDescriptor UnsupportedCollectionDestinationDescriptor = new(
        id: "MSP011",
        title: "Unsupported destination collection type",
        messageFormat: "Destination property '{0}.{1}' uses unsupported collection type '{2}'. Supported targets are arrays and list-compatible interfaces.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Collection mapping currently supports arrays and list-compatible destination types.");

    private static readonly DiagnosticDescriptor DestinationConstructionDescriptor = new(
        id: "MSP012",
        title: "Destination type must be constructible",
        messageFormat: "Type '{0}' used by {1} must expose a public parameterless constructor to be mapped",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Nested and element destination types must satisfy Mapper.Map generic constraints.");

    private static readonly DiagnosticDescriptor ProjectionConverterSkippedDescriptor = new(
        id: "MSP013",
        title: "Converter not supported in projection",
        messageFormat: "Property '{0}.{1}' uses [MapConverter] which is not supported in projections. The property will be excluded from the generated expression.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Properties with [MapConverter] cannot be translated to expression trees and are excluded from IQueryable projections.");

    private const string MapFromAttributeMetadataName = "MappShark.MapFromAttribute";
    private const string MapToAttributeMetadataName = "MappShark.MapToAttribute";
    private const string MappSharkProfileMetadataName = "MappShark.MappSharkProfile";

    private static readonly DiagnosticDescriptor MapFromSourceNotFoundDescriptor = new(
        id: "MSP014",
        title: "[MapFrom] source property not found",
        messageFormat: "Destination property '{0}' uses [MapFrom(\"{1}\")] but source type '{2}' has no accessible property with that name.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The property name in [MapFrom] must match a readable public property on the source type.");

    private static readonly DiagnosticDescriptor MapFromIndexConflictDescriptor = new(
        id: "MSP015",
        title: "[MapFrom] conflicts with [MapIndex]",
        messageFormat: "Property '{0}.{1}' has both [MapFrom] and [MapIndex]. Use only one — [MapIndex] for indexed mapping, [MapFrom] for name-override mapping.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A property cannot use both [MapIndex] and [MapFrom] simultaneously.");

    private static readonly DiagnosticDescriptor MapToIndexConflictDescriptor = new(
        id: "MSP016",
        title: "[MapTo] conflicts with [MapIndex]",
        messageFormat: "Property '{0}.{1}' has both [MapTo] and [MapIndex]. Use only one — [MapIndex] for indexed mapping, [MapTo] for name-override mapping.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A property cannot use both [MapIndex] and [MapTo] simultaneously.");

    private static readonly DiagnosticDescriptor MapFromDotPathNotFoundDescriptor = new(
        id: "MSP017",
        title: "[MapFrom] dot-path segment not found",
        messageFormat: "Destination property '{0}' uses [MapFrom(\"{1}\")] but the path segment '{2}' was not found as a readable public property on the expected type.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Each segment of a dot-path in [MapFrom] must resolve to a readable public property on the type returned by the previous segment.");

    private static readonly DiagnosticDescriptor LanguageVersionTooLowDescriptor = new(
        id: "MSP018",
        title: "C# 9 or later is required for generated mappers",
        messageFormat: "MappShark generated mappers require C# 9 or later (current: {0}). Set <LangVersion>9.0</LangVersion> or higher; until then all mappings use the reflection fallback.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Generated mappers rely on module initializers and other C# 9 features. Projects targeting .NET Standard 2.0 or .NET Framework default to C# 7.3 and must opt into a newer language version.");

    private static readonly DiagnosticDescriptor NameBasedTypeMismatchDescriptor = new(
        id: "MSP019",
        title: "Same-name property not mapped: incompatible types",
        messageFormat: "Property '{0}.{1}' ({2}) is not mapped: the property with the same name on '{3}' has type '{4}', which cannot be converted automatically. Add a [MapConverter] or a ForMember override, or rename one of the properties.",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Name-based mapping only applies when the types are compatible. Incompatible same-name properties are skipped (left at their default value) and reported so the omission is not silent.");

    private const string MapIgnoreAttributeMetadataName = "MappShark.MapIgnoreAttribute";

    private static readonly DiagnosticDescriptor MapIgnoreConflictDescriptor = new(
        id: "MSP021",
        title: "[MapIgnore] conflicts with an explicit mapping",
        messageFormat: "Property '{0}.{1}' has [MapIgnore] but {2}",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A property marked with [MapIgnore] is never read or written by MappShark. Remove [MapIgnore] or the explicit mapping ([MapIndex], [MapFrom], [MapTo] or ForMember) that references it.");

    /// <summary>Origin label for same-name matches; compared by reference to tell them apart from explicit overrides.</summary>
    private static readonly string NameBasedOrigin = "Name-based mapping";

    private const string ModuleInitializerAttributeMetadataName ="System.Runtime.CompilerServices.ModuleInitializerAttribute";

    private static readonly Regex SourceReceiverRegex = new(@"\bsource\.", RegexOptions.CultureInvariant);

    private static readonly SymbolDisplayFormat FullyQualifiedTypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var mapInvocations = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => IsCandidateInvocation(node),
                static (syntaxContext, cancellationToken) => GetMapInvocation(syntaxContext, cancellationToken))
            .Where(static invocation => invocation is not null)
            .Select(static (invocation, _) => invocation!.Value);

        var profileInvocations = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => IsCandidateProfileInvocation(node),
                static (syntaxContext, cancellationToken) => GetProfileInvocation(syntaxContext, cancellationToken))
            .Where(static invocation => invocation is not null)
            .Select(static (invocation, _) => invocation!.Value);

        var unchainedForMembers = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => IsCandidateForMemberInvocation(node),
                static (syntaxContext, cancellationToken) => GetUnchainedForMemberDiagnostic(syntaxContext, cancellationToken))
            .Where(static diagnostic => diagnostic is not null)
            .Select(static (diagnostic, _) => diagnostic!);

        context.RegisterSourceOutput(unchainedForMembers, static (productionContext, diagnostic) =>
            productionContext.ReportDiagnostic(diagnostic));

        var allInvocations = mapInvocations.Collect().Combine(profileInvocations.Collect());
        var combined = context.CompilationProvider.Combine(allInvocations);

        context.RegisterSourceOutput(combined, static (productionContext, source) =>
        {
            var mergedInvocations = source.Right.Left.AddRange(source.Right.Right);
            Execute(source.Left, mergedInvocations, productionContext);
        });
    }

    private static bool IsCandidateProfileInvocation(SyntaxNode node)
    {
        if (node is not InvocationExpressionSyntax invocation)
            return false;

        return invocation.Expression switch
        {
            MemberAccessExpressionSyntax { Name: GenericNameSyntax genericName } =>
                genericName.Identifier.ValueText == "CreateMap" && genericName.TypeArgumentList.Arguments.Count == 2,
            GenericNameSyntax genericName =>
                genericName.Identifier.ValueText == "CreateMap" && genericName.TypeArgumentList.Arguments.Count == 2,
            _ => false
        };
    }

    private static MapInvocationInfo? GetProfileInvocation(GeneratorSyntaxContext syntaxContext, CancellationToken cancellationToken)
    {
        var invocation = (InvocationExpressionSyntax)syntaxContext.Node;
        var symbolInfo = syntaxContext.SemanticModel.GetSymbolInfo(invocation, cancellationToken);
        var methodSymbol = symbolInfo.Symbol as IMethodSymbol
            ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();

        if (methodSymbol is null)
            return null;

        if (!string.Equals(methodSymbol.Name, "CreateMap", StringComparison.Ordinal) || methodSymbol.TypeArguments.Length != 2)
            return null;

        // Walk up the syntax tree to find the class that CONTAINS this invocation.
        // We cannot use methodSymbol.ContainingType here: that returns the *declaring* type
        // (MappSharkProfile), not the *calling* type (e.g. PostMappingProfile), so the
        // base-type check below would always fail.
        var classDeclaration = invocation.Ancestors().OfType<ClassDeclarationSyntax>().FirstOrDefault();
        if (classDeclaration is null)
            return null;

        var classSymbol = syntaxContext.SemanticModel.GetDeclaredSymbol(classDeclaration, cancellationToken) as INamedTypeSymbol;
        if (classSymbol is null)
            return null;

        // Check that the calling class inherits from MappSharkProfile.
        var baseType = classSymbol.BaseType;
        var isProfile = false;
        while (baseType is not null)
        {
            if (string.Equals(baseType.ToDisplayString(), MappSharkProfileMetadataName, StringComparison.Ordinal))
            {
                isProfile = true;
                break;
            }
            baseType = baseType.BaseType;
        }

        if (!isProfile)
            return null;

        if (ContainsTypeParameter(methodSymbol.TypeArguments[0]) || ContainsTypeParameter(methodSymbol.TypeArguments[1]))
            return null;

        if (!IsAccessibleForGeneration(methodSymbol.TypeArguments[0]) || !IsAccessibleForGeneration(methodSymbol.TypeArguments[1]))
            return null;

        return new MapInvocationInfo(
            sourceType: NormalizeTypeForPair(methodSymbol.TypeArguments[0]),
            destinationType: NormalizeTypeForPair(methodSymbol.TypeArguments[1]),
            invocationLocation: invocation.GetLocation(),
            bothWays: false,
            forMembers: CollectForMemberChain(invocation, syntaxContext.SemanticModel, cancellationToken));
    }

    private static bool IsCandidateInvocation(SyntaxNode node)
    {
        if (node is not InvocationExpressionSyntax invocation)
        {
            return false;
        }

        var genericName = invocation.Expression switch
        {
            MemberAccessExpressionSyntax { Name: GenericNameSyntax name } => name,
            GenericNameSyntax name => name,
            _ => null
        };

        return genericName is not null
            && genericName.TypeArgumentList.Arguments.Count == 2
            && IsMapperEntryPoint(genericName.Identifier.ValueText);
    }

    /// <summary>
    /// <see cref="MapperMetadataName"/> methods whose type arguments register a pair for generation.
    /// </summary>
    private static bool IsMapperEntryPoint(string methodName)
        => methodName is "Map" or "BothWays" or "MapMany" or "Projection";

    private static MapInvocationInfo? GetMapInvocation(GeneratorSyntaxContext syntaxContext, CancellationToken cancellationToken)
    {
        var invocation = (InvocationExpressionSyntax)syntaxContext.Node;
        var symbolInfo = syntaxContext.SemanticModel.GetSymbolInfo(invocation, cancellationToken);
        var methodSymbol = symbolInfo.Symbol as IMethodSymbol
            ?? symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();

        if (methodSymbol is null)
        {
            return null;
        }

        var isBothWays = string.Equals(methodSymbol.Name, "BothWays", StringComparison.Ordinal);

        if (!IsMapperEntryPoint(methodSymbol.Name) || methodSymbol.TypeArguments.Length != 2)
        {
            return null;
        }

        if (!string.Equals(methodSymbol.ContainingType.ToDisplayString(), MapperMetadataName, StringComparison.Ordinal))
        {
            return null;
        }

        if (ContainsTypeParameter(methodSymbol.TypeArguments[0])
            || ContainsTypeParameter(methodSymbol.TypeArguments[1]))
        {
            return null;
        }

        if (!IsAccessibleForGeneration(methodSymbol.TypeArguments[0])
            || !IsAccessibleForGeneration(methodSymbol.TypeArguments[1]))
        {
            return null;
        }

        return new MapInvocationInfo(
            sourceType: NormalizeTypeForPair(methodSymbol.TypeArguments[0]),
            destinationType: NormalizeTypeForPair(methodSymbol.TypeArguments[1]),
            invocationLocation: invocation.GetLocation(),
            bothWays: isBothWays);
    }

    private static bool ContainsTypeParameter(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.TypeParameter)
        {
            return true;
        }

        if (type is IArrayTypeSymbol arrayType)
        {
            return ContainsTypeParameter(arrayType.ElementType);
        }

        if (type is INamedTypeSymbol namedType && namedType.IsGenericType)
        {
            foreach (var typeArgument in namedType.TypeArguments)
            {
                if (ContainsTypeParameter(typeArgument))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns false if <paramref name="type"/> or any of its containing types is private or protected,
    /// meaning the generated code (which lives in a sibling file of the same assembly) cannot reference it.
    /// </summary>
    private static bool IsAccessibleForGeneration(ITypeSymbol type)
    {
        ISymbol? current = type;
        while (current is not null)
        {
            var acc = current.DeclaredAccessibility;
            if (acc == Accessibility.Private || acc == Accessibility.Protected || acc == Accessibility.ProtectedAndInternal)
                return false;
            current = current.ContainingType;
        }
        return true;
    }

    /// <summary>
    /// Builds the assignment for a <c>[MapFrom("A.B.C")]</c> dot-path.
    /// <list type="bullet">
    /// <item>Mapper: null-conditional navigation (<c>source.A?.B?.C</c>) wherever a receiver can be null, so a null
    /// intermediate yields <c>null</c> (or <c>default</c> for value-type destinations) — the same behaviour as the
    /// reflection fallback.</item>
    /// <item>Projection: plain member access (expression trees do not support <c>?.</c>); LINQ providers such as EF Core
    /// propagate nulls themselves. Value types reached through nullable receivers are cast to <c>T?</c> so the
    /// provider can materialize a missing row.</item>
    /// </list>
    /// Reports MSP017 for an unknown segment and MSP004 when the final type cannot be assigned to the destination.
    /// </summary>
    private static bool TryBuildDotPathAssignment(
        Compilation compilation,
        MapPairContext pair,
        IPropertySymbol destinationProperty,
        string dotPath,
        Func<IPropertySymbol, bool> isIgnored,
        Action<Diagnostic> report,
        out PropertyAssignment assignment)
    {
        assignment = default;

        var mapperPath = new StringBuilder("source");
        var projectionPath = new StringBuilder("source");
        var currentType = pair.SourceType;
        var lifted = false;
        var isFirstSegment = true;

        foreach (var segment in dotPath.Split('.'))
        {
            var receiverIsNullableValueType = TryGetNullableUnderlyingType(currentType, out var underlyingReceiverType);
            var lookupType = receiverIsNullableValueType ? underlyingReceiverType : currentType;

            var property = GetAllProperties(lookupType)
                .FirstOrDefault(p =>
                    !p.IsStatic
                    && !p.IsIndexer
                    && p.GetMethod is not null
                    && p.GetMethod.DeclaredAccessibility == Accessibility.Public
                    && string.Equals(p.Name, segment, StringComparison.Ordinal));

            if (property is null)
            {
                report(Diagnostic.Create(
                    MapFromDotPathNotFoundDescriptor,
                    GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
                    destinationProperty.Name,
                    dotPath,
                    segment));
                return false;
            }

            if (isIgnored(property))
            {
                report(Diagnostic.Create(
                    MapIgnoreConflictDescriptor,
                    GetLocationOrFallback(property, pair.InvocationLocation),
                    lookupType.ToDisplayString(),
                    property.Name,
                    $"is referenced by [MapFrom(\"{dotPath}\")] on '{pair.DestinationType.ToDisplayString()}.{destinationProperty.Name}'"));
                return false;
            }

            // The root receiver is the mapper's `source` parameter, which is never null.
            var receiverCanBeNull = !isFirstSegment && CanBeNull(currentType);
            var name = EscapeIdentifier(segment);

            mapperPath.Append(receiverCanBeNull ? "?." : ".").Append(name);
            projectionPath
                .Append(receiverIsNullableValueType && !isFirstSegment ? ".Value." : receiverCanBeNull ? "!." : ".")
                .Append(name);

            lifted |= receiverCanBeNull;
            currentType = property.Type;
            isFirstSegment = false;
        }

        var finalType = currentType;
        var destinationType = destinationProperty.Type;
        string mapperValue;
        string projectionValue;

        if (lifted && finalType.IsValueType && !TryGetNullableUnderlyingType(finalType, out _))
        {
            // `source.A?.Age` has type int? even though Age is int.
            var liftedType = compilation.GetSpecialType(SpecialType.System_Nullable_T).Construct(finalType);
            var liftedTypeName = liftedType.ToDisplayString(FullyQualifiedTypeFormat);

            if (IsImplicitConversion(compilation, liftedType, destinationType))
            {
                mapperValue = mapperPath.ToString();
                projectionValue = "(" + liftedTypeName + ")" + projectionPath;
            }
            else if (IsImplicitConversion(compilation, finalType, destinationType))
            {
                mapperValue = "(" + mapperPath + ").GetValueOrDefault()";
                projectionValue = "((" + liftedTypeName + ")" + projectionPath + " ?? default(" + finalType.ToDisplayString(FullyQualifiedTypeFormat) + "))";
            }
            else
            {
                return ReportIncompatible();
            }
        }
        else if (IsImplicitConversion(compilation, finalType, destinationType))
        {
            // Null-forgiving: a null intermediate deliberately produces null, as in the reflection fallback.
            mapperValue = mapperPath + (lifted && finalType.IsReferenceType ? "!" : string.Empty);
            projectionValue = projectionPath.ToString();
        }
        else if (IsNullableUnwrap(compilation, finalType, destinationType))
        {
            TryGetNullableUnderlyingType(finalType, out var underlyingFinalType);
            mapperValue = "(" + mapperPath + ").GetValueOrDefault()";
            projectionValue = "(" + projectionPath + " ?? default(" + underlyingFinalType.ToDisplayString(FullyQualifiedTypeFormat) + "))";
        }
        else
        {
            return ReportIncompatible();
        }

        assignment = new PropertyAssignment(
            destinationProperty.Name,
            mapperValue,
            destinationProperty.SetMethod?.IsInitOnly == true,
            projectionExpression: projectionValue);
        return true;

        bool ReportIncompatible()
        {
            report(Diagnostic.Create(
                IncompatibleTypeDescriptor,
                GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
                "[MapFrom(\"" + dotPath + "\")]",
                pair.SourceType.ToDisplayString(),
                dotPath,
                finalType.ToDisplayString(),
                pair.DestinationType.ToDisplayString(),
                destinationProperty.Name,
                destinationType.ToDisplayString()));
            return false;
        }
    }

    private static bool IsImplicitConversion(Compilation compilation, ITypeSymbol source, ITypeSymbol destination)
    {
        var conversion = compilation.ClassifyConversion(source, destination);
        return conversion.Exists && conversion.IsImplicit;
    }

    private static bool TryGetNullableUnderlyingType(ITypeSymbol type, out ITypeSymbol underlyingType)
    {
        if (type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            underlyingType = named.TypeArguments[0];
            return true;
        }

        underlyingType = type;
        return false;
    }

    private static void Execute(Compilation compilation, ImmutableArray<MapInvocationInfo> invocations, SourceProductionContext context)
    {
        if (invocations.IsDefaultOrEmpty)
        {
            return;
        }

        var mapIndexAttributeSymbol = compilation.GetTypeByMetadataName(MapIndexAttributeMetadataName);
        if (mapIndexAttributeSymbol is null)
        {
            return;
        }

        // Generated code uses module initializers, static lambdas and target-typed new (C# 9).
        // Projects on .NET Standard 2.0 / .NET Framework default to C# 7.3: emitting code there would
        // break the consumer's build, so warn and let every pair use the reflection fallback instead.
        if (compilation is CSharpCompilation csharpCompilation
            && csharpCompilation.LanguageVersion < LanguageVersion.CSharp9)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                LanguageVersionTooLowDescriptor,
                invocations[0].InvocationLocation,
                csharpCompilation.LanguageVersion.ToDisplayString()));
            return;
        }

        var mapConverterAttributeSymbol = compilation.GetTypeByMetadataName(MapConverterAttributeMetadataName);
        var mapValueConverterInterfaceSymbol = compilation.GetTypeByMetadataName(MapValueConverterInterfaceMetadataName);
        var listTypeSymbol = compilation.GetTypeByMetadataName(ListTypeMetadataName);
        var mapFromAttributeSymbol = compilation.GetTypeByMetadataName(MapFromAttributeMetadataName);
        var mapToAttributeSymbol = compilation.GetTypeByMetadataName(MapToAttributeMetadataName);
        var mapIgnoreAttributeSymbol = compilation.GetTypeByMetadataName(MapIgnoreAttributeMetadataName);

        var pairs = new Dictionary<TypePair, MapPairContext>(TypePairComparer.Instance);
        var pendingPairs = new Queue<MapPairContext>();

        foreach (var invocation in invocations)
        {
            AddPendingPair(pairs, pendingPairs, invocation.SourceType, invocation.DestinationType, invocation.InvocationLocation, invocation.ForMembers);
            if (invocation.BothWays)
            {
                AddPendingPair(pairs, pendingPairs, invocation.DestinationType, invocation.SourceType, invocation.InvocationLocation);
            }
        }

        var processedPairs = new HashSet<TypePair>(TypePairComparer.Instance);
        var validPairsByType = new Dictionary<TypePair, GeneratedPair>(TypePairComparer.Instance);
        var dependencyGraph = new Dictionary<TypePair, HashSet<TypePair>>(TypePairComparer.Instance);

        while (pendingPairs.Count > 0)
        {
            var pair = pendingPairs.Dequeue();
            var pairKey = new TypePair(pair.SourceType, pair.DestinationType);
            if (!processedPairs.Add(pairKey))
            {
                continue;
            }

            var discoveredDependencies = new HashSet<TypePair>(TypePairComparer.Instance);
            if (TryBuildGeneratedPair(
                compilation,
                mapIndexAttributeSymbol,
                mapConverterAttributeSymbol,
                mapValueConverterInterfaceSymbol,
                listTypeSymbol,
                mapFromAttributeSymbol,
                mapToAttributeSymbol,
                mapIgnoreAttributeSymbol,
                pair,
                context,
                discoveredDependencies,
                out var generatedPair))
            {
                validPairsByType[pairKey] = generatedPair;
            }

            dependencyGraph[pairKey] = discoveredDependencies;

            foreach (var dependency in discoveredDependencies)
            {
                AddPendingPair(pairs, pendingPairs, dependency.Source, dependency.Destination, pair.InvocationLocation);
            }
        }

        if (validPairsByType.Count == 0)
        {
            return;
        }

        // Pairs that can reach themselves through nested mappings get a depth guard (cyclic object graphs
        // throw instead of overflowing the stack). Acyclic pairs are emitted without any overhead.
        foreach (var entry in validPairsByType)
        {
            entry.Value.IsRecursive = IsReachableFromItself(entry.Key, dependencyGraph);
        }

        var validPairs = validPairsByType.Values.ToList();

        validPairs.Sort((x, y) => string.CompareOrdinal(x.Key, y.Key));
        for (var i = 0; i < validPairs.Count; i++)
        {
            validPairs[i].MethodName = "MapPair_" + i.ToString(CultureInfo.InvariantCulture);
        }

        var sourceText = GenerateResolverSource(validPairs);
        context.AddSource("IndexedMapResolver.g.cs", SourceText.From(sourceText, Encoding.UTF8));

        // ModuleInitializerAttribute only ships with .NET 5+. The compiler recognises it by name, so
        // targets such as .NET Standard 2.0 / .NET Framework get an internal polyfill.
        if (!HasAccessibleType(compilation, ModuleInitializerAttributeMetadataName))
        {
            context.AddSource("ModuleInitializerAttribute.g.cs", SourceText.From(ModuleInitializerPolyfillSource, Encoding.UTF8));
        }
    }

    private static bool IsReachableFromItself(TypePair start, Dictionary<TypePair, HashSet<TypePair>> graph)
    {
        if (!graph.TryGetValue(start, out var firstHops))
            return false;

        var visited = new HashSet<TypePair>(TypePairComparer.Instance);
        var pending = new Stack<TypePair>(firstHops);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (TypePairComparer.Instance.Equals(current, start))
                return true;

            if (!visited.Add(current) || !graph.TryGetValue(current, out var next))
                continue;

            foreach (var hop in next)
                pending.Push(hop);
        }

        return false;
    }

    private const string ModuleInitializerPolyfillSource =
        "// <auto-generated />\n" +
        "namespace System.Runtime.CompilerServices\n" +
        "{\n" +
        "    [global::System.AttributeUsage(global::System.AttributeTargets.Method, Inherited = false)]\n" +
        "    internal sealed class ModuleInitializerAttribute : global::System.Attribute\n" +
        "    {\n" +
        "    }\n" +
        "}\n";

    private static bool HasAccessibleType(Compilation compilation, string metadataName)
    {
        foreach (var type in compilation.GetTypesByMetadataName(metadataName))
        {
            if (compilation.IsSymbolAccessibleWithin(type, compilation.Assembly))
                return true;
        }

        return false;
    }

    private static void AddPendingPair(
        IDictionary<TypePair, MapPairContext> knownPairs,
        Queue<MapPairContext> pendingPairs,
        ITypeSymbol sourceType,
        ITypeSymbol destinationType,
        Location location,
        ImmutableArray<ForMemberInfo> forMembers = default)
    {
        var normalizedSourceType = NormalizeTypeForPair(sourceType);
        var normalizedDestinationType = NormalizeTypeForPair(destinationType);

        if (ContainsTypeParameter(normalizedSourceType) || ContainsTypeParameter(normalizedDestinationType))
        {
            return;
        }

        var key = new TypePair(normalizedSourceType, normalizedDestinationType);
        if (knownPairs.TryGetValue(key, out var existing))
        {
            // The pair is already queued (e.g. registered by a Mapper.Map/MapMany call). If this
            // invocation comes from a profile and carries ForMember overrides, merge them into the
            // existing context. Both the queue and the dictionary hold the same object reference, so
            // TryBuildGeneratedPair will see the merged ForMembers when it dequeues the context.
            existing.MergeForMembers(forMembers);
            return;
        }

        var pairContext = new MapPairContext(normalizedSourceType, normalizedDestinationType, location, forMembers);
        knownPairs[key] = pairContext;
        pendingPairs.Enqueue(pairContext);
    }

    private static ITypeSymbol NormalizeTypeForPair(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol namedType)
        {
            return namedType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }

        if (type is IArrayTypeSymbol arrayType)
        {
            return arrayType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }

        return type;
    }

    private static bool TryBuildGeneratedPair(
        Compilation compilation,
        INamedTypeSymbol mapIndexAttributeSymbol,
        INamedTypeSymbol? mapConverterAttributeSymbol,
        INamedTypeSymbol? mapValueConverterInterfaceSymbol,
        INamedTypeSymbol? listTypeSymbol,
        INamedTypeSymbol? mapFromAttributeSymbol,
        INamedTypeSymbol? mapToAttributeSymbol,
        INamedTypeSymbol? mapIgnoreAttributeSymbol,
        MapPairContext pair,
        SourceProductionContext context,
        HashSet<TypePair> discoveredDependencies,
        out GeneratedPair generatedPair)
    {
        generatedPair = null!;

        var hasErrors = false;
        Action<Diagnostic> report = context.ReportDiagnostic;

        bool IsIgnored(IPropertySymbol property)
            => mapIgnoreAttributeSymbol is not null && HasAttribute(property, mapIgnoreAttributeSymbol);

        void ReportIgnoreConflict(IPropertySymbol property, ITypeSymbol owner, string reason)
        {
            report(Diagnostic.Create(
                MapIgnoreConflictDescriptor,
                GetLocationOrFallback(property, pair.InvocationLocation),
                owner.ToDisplayString(),
                property.Name,
                reason));
            hasErrors = true;
        }

        var sourcePropertiesByIndex = CollectIndexedProperties(
            type: pair.SourceType,
            mapIndexAttributeSymbol: mapIndexAttributeSymbol,
            mapConverterAttributeSymbol: null,
            fallbackLocation: pair.InvocationLocation,
            duplicateDescriptor: DuplicateSourceIndexDescriptor,
            accessorDescriptor: SourceGetterDescriptor,
            isDestination: false,
            context: context,
            hasErrors: ref hasErrors);

        var destinationPropertiesByIndex = CollectIndexedProperties(
            type: pair.DestinationType,
            mapIndexAttributeSymbol: mapIndexAttributeSymbol,
            mapConverterAttributeSymbol: mapConverterAttributeSymbol,
            fallbackLocation: pair.InvocationLocation,
            duplicateDescriptor: DuplicateDestinationIndexDescriptor,
            accessorDescriptor: DestinationSetterDescriptor,
            isDestination: true,
            context: context,
            hasErrors: ref hasErrors);

        foreach (var (indexedProperties, owner) in new[] { (sourcePropertiesByIndex, pair.SourceType), (destinationPropertiesByIndex, pair.DestinationType) })
        {
            foreach (var entry in indexedProperties.Where(e => IsIgnored(e.Value.Property)).ToList())
            {
                ReportIgnoreConflict(entry.Value.Property, owner, "is also annotated with [MapIndex]");
                indexedProperties.Remove(entry.Key);
            }
        }

        var assignments = new List<PropertyAssignment>();

        // Track which destination property names are handled by indexed mappings
        var destinationMappedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var destinationEntry in destinationPropertiesByIndex.OrderBy(entry => entry.Key))
        {
            var index = destinationEntry.Key;
            var destinationIndexed = destinationEntry.Value;
            var destinationProperty = destinationIndexed.Property;

            if (!sourcePropertiesByIndex.TryGetValue(index, out var sourceIndexed))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    MissingSourceIndexDescriptor,
                    GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
                    pair.DestinationType.ToDisplayString(),
                    destinationProperty.Name,
                    index,
                    pair.SourceType.ToDisplayString()));

                hasErrors = true;
                continue;
            }

            if (!TryBuildPropertyAssignment(
                compilation,
                pair,
                "[MapIndex(" + index.ToString(CultureInfo.InvariantCulture) + ")]",
                sourceIndexed,
                destinationIndexed,
                mapValueConverterInterfaceSymbol,
                listTypeSymbol,
                report,
                discoveredDependencies,
                out var assignment))
            {
                hasErrors = true;
                continue;
            }

            assignments.Add(assignment);
            destinationMappedNames.Add(destinationProperty.Name);
        }

        // ForMember overrides declared in MappSharkProfile constructors.
        // Priority: above [MapFrom]/[MapTo]/name-fallback, below [MapIndex].
        // The verbatim source expression is emitted directly into the generated method body.
        foreach (var forMember in pair.ForMembers)
        {
            if (forMember.Error is not null || forMember.SourceExpression is null)
            {
                report(Diagnostic.Create(
                    ForMemberNotSupportedDescriptor,
                    forMember.Location,
                    forMember.DestinationPropertyName,
                    forMember.Error ?? "the resolver could not be extracted"));
                hasErrors = true;
                continue;
            }

            var destProp = GetAllProperties(pair.DestinationType)
                .FirstOrDefault(p => !p.IsStatic && !p.IsIndexer
                    && string.Equals(p.Name, forMember.DestinationPropertyName, StringComparison.Ordinal));

            if (destProp is null)
                continue;

            if (IsIgnored(destProp))
            {
                ReportIgnoreConflict(destProp, pair.DestinationType, "is the target of a ForMember override");
                continue;
            }

            // Skip if already covered by [MapIndex].
            if (destinationMappedNames.Contains(destProp.Name))
                continue;

            if (destProp.SetMethod is null || destProp.SetMethod.DeclaredAccessibility != Accessibility.Public)
            {
                report(Diagnostic.Create(
                    ForMemberNotSupportedDescriptor,
                    forMember.Location,
                    forMember.DestinationPropertyName,
                    $"'{pair.DestinationType.ToDisplayString()}.{destProp.Name}' has no public setter or init accessor"));
                hasErrors = true;
                continue;
            }

            var isInitOnly = destProp.SetMethod.IsInitOnly;
            assignments.Add(new PropertyAssignment(destProp.Name, forMember.SourceExpression, isInitOnly, excludeFromProjection: true));
            destinationMappedNames.Add(destProp.Name);
        }

        // Name-based fallback + [MapFrom]/[MapTo] overrides.
        // Priority: [MapFrom] on dest > [MapTo] on source > same-name fallback.
        // BothWays: each direction is a separate pair, so [MapFrom]/[MapTo] are resolved
        // per-direction without ambiguity.

        // mapFromOverrides: destPropName → sourcePropName (from [MapFrom] on destination properties)
        var mapFromOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mapFromAttributeSymbol is not null)
        {
            foreach (var destProp in GetAllProperties(pair.DestinationType)
                .Where(p => !p.IsStatic))
            {
                if (!TryGetStringAttributeArg(destProp, mapFromAttributeSymbol, out var sourceName))
                    continue;

                if (IsIgnored(destProp))
                {
                    ReportIgnoreConflict(destProp, pair.DestinationType, "is also annotated with [MapFrom]");
                }
                else if (destinationPropertiesByIndex.Values.Any(ip => SymbolEqualityComparer.Default.Equals(ip.Property, destProp)))
                {
                    report(Diagnostic.Create(
                        MapFromIndexConflictDescriptor,
                        GetLocationOrFallback(destProp, pair.InvocationLocation),
                        pair.DestinationType.ToDisplayString(),
                        destProp.Name));
                    hasErrors = true;
                }
                else
                {
                    mapFromOverrides[destProp.Name] = sourceName;
                }
            }
        }

        // mapToOverrides: destPropName → (source property, optional converter) (from [MapTo] on source properties)
        var mapToOverrides = new Dictionary<string, (IPropertySymbol Property, INamedTypeSymbol? ConverterType)>(StringComparer.Ordinal);
        if (mapToAttributeSymbol is not null)
        {
            foreach (var srcProp in GetAllProperties(pair.SourceType)
                .Where(p => !p.IsStatic && p.GetMethod is not null && p.GetMethod.DeclaredAccessibility == Accessibility.Public))
            {
                if (!TryGetStringAttributeArg(srcProp, mapToAttributeSymbol, out var destName))
                    continue;

                if (IsIgnored(srcProp))
                {
                    ReportIgnoreConflict(srcProp, pair.SourceType, "is also annotated with [MapTo]");
                }
                else if (sourcePropertiesByIndex.Values.Any(ip => SymbolEqualityComparer.Default.Equals(ip.Property, srcProp)))
                {
                    report(Diagnostic.Create(
                        MapToIndexConflictDescriptor,
                        GetLocationOrFallback(srcProp, pair.InvocationLocation),
                        pair.SourceType.ToDisplayString(),
                        srcProp.Name));
                    hasErrors = true;
                }
                else
                {
                    var srcConverterType = mapConverterAttributeSymbol is not null
                        ? TryGetMapConverterType(srcProp, mapConverterAttributeSymbol)
                        : null;
                    mapToOverrides[destName] = (srcProp, srcConverterType);
                }
            }
        }

        var readableSourceProperties = GetAllProperties(pair.SourceType)
            .Where(p => !p.IsStatic && p.GetMethod is not null && p.GetMethod.DeclaredAccessibility == Accessibility.Public
                        && !sourcePropertiesByIndex.Values.Any(sp => SymbolEqualityComparer.Default.Equals(sp.Property, p)))
            .ToList();

        // [MapIgnore] source properties never take part in name matching; they are kept aside only to
        // report MSP021 when an explicit [MapFrom] references them.
        var sourceByName = readableSourceProperties.Where(p => !IsIgnored(p)).ToDictionary(p => p.Name, StringComparer.Ordinal);
        var ignoredSourceByName = readableSourceProperties.Where(IsIgnored).ToDictionary(p => p.Name, StringComparer.Ordinal);

        foreach (var destProperty in GetAllProperties(pair.DestinationType)
            .Where(p => !p.IsStatic && p.SetMethod is not null && p.SetMethod.DeclaredAccessibility == Accessibility.Public
                        && !destinationMappedNames.Contains(p.Name)))
        {
            if (IsIgnored(destProperty))
            {
                // Never written. [MapFrom] on it was reported above; report a [MapTo] that targets it.
                if (mapToOverrides.TryGetValue(destProperty.Name, out var ignoredTarget))
                {
                    ReportIgnoreConflict(destProperty, pair.DestinationType,
                        $"is the target of [MapTo(\"{destProperty.Name}\")] on '{pair.SourceType.ToDisplayString()}.{ignoredTarget.Property.Name}'");
                }

                continue;
            }

            IPropertySymbol? srcProperty;
            INamedTypeSymbol? mapToConverterType = null;
            string origin;

            if (mapFromOverrides.TryGetValue(destProperty.Name, out var fromSourceName))
            {
                if (fromSourceName.Contains('.'))
                {
                    // Dot-notation path (e.g. "Author.UserName"): null-safe navigation, type-checked.
                    if (!TryBuildDotPathAssignment(compilation, pair, destProperty, fromSourceName, IsIgnored, report, out var dotAssignment))
                    {
                        hasErrors = true;
                        continue;
                    }

                    assignments.Add(dotAssignment);
                    destinationMappedNames.Add(destProperty.Name);
                    continue;
                }

                // [MapFrom("X")] — explicit simple name override on destination property
                if (ignoredSourceByName.TryGetValue(fromSourceName, out var ignoredSource))
                {
                    ReportIgnoreConflict(ignoredSource, pair.SourceType,
                        $"is referenced by [MapFrom(\"{fromSourceName}\")] on '{pair.DestinationType.ToDisplayString()}.{destProperty.Name}'");
                    continue;
                }

                if (!sourceByName.TryGetValue(fromSourceName, out srcProperty))
                {
                    report(Diagnostic.Create(
                        MapFromSourceNotFoundDescriptor,
                        GetLocationOrFallback(destProperty, pair.InvocationLocation),
                        destProperty.Name,
                        fromSourceName,
                        pair.SourceType.ToDisplayString()));
                    hasErrors = true;
                    continue;
                }

                origin = "[MapFrom(\"" + fromSourceName + "\")]";
            }
            else if (mapToOverrides.TryGetValue(destProperty.Name, out var mapToEntry))
            {
                // [MapTo("Y")] — explicit name override on source property
                srcProperty = mapToEntry.Property;
                mapToConverterType = mapToEntry.ConverterType;
                origin = "[MapTo(\"" + destProperty.Name + "\")]";
            }
            else if (sourceByName.TryGetValue(destProperty.Name, out srcProperty))
            {
                origin = NameBasedOrigin;
            }
            else
            {
                continue;
            }

            var isExplicitOverride = !ReferenceEquals(origin, NameBasedOrigin);

            // Explicit overrides report their diagnostics as errors. A same-name match is only a candidate:
            // if it cannot be mapped, its diagnostics and discovered dependencies are discarded and a single
            // MSP019 warning is reported instead, so one incompatible property never breaks the build.
            var candidateDiagnostics = new List<Diagnostic>();
            var candidateDependencies = new HashSet<TypePair>(TypePairComparer.Instance);

            if (!TryBuildPropertyAssignment(
                compilation,
                pair,
                origin,
                new IndexedProperty(srcProperty, null),
                new IndexedProperty(destProperty, mapToConverterType),
                mapValueConverterInterfaceSymbol,
                listTypeSymbol,
                isExplicitOverride ? report : candidateDiagnostics.Add,
                candidateDependencies,
                out var fallbackAssignment))
            {
                if (isExplicitOverride)
                {
                    hasErrors = true;
                }
                else
                {
                    report(Diagnostic.Create(
                        NameBasedTypeMismatchDescriptor,
                        GetLocationOrFallback(destProperty, pair.InvocationLocation),
                        pair.DestinationType.ToDisplayString(),
                        destProperty.Name,
                        destProperty.Type.ToDisplayString(),
                        pair.SourceType.ToDisplayString(),
                        srcProperty.Type.ToDisplayString()));
                }

                continue;
            }

            discoveredDependencies.UnionWith(candidateDependencies);
            assignments.Add(fallbackAssignment);
        }

        if (hasErrors)
        {
            return false;
        }

        var useObjectInitializer = assignments.Any(a => a.IsInitOnly);

        // Positional records have no public parameterless constructor: emit `new T(Param: value, ...)`,
        // followed by an object initializer for mapped properties that are not constructor parameters.
        if (!CanConstructDestinationType(pair.DestinationType))
        {
            if (pair.DestinationType is not INamedTypeSymbol positionalRecordType
                || GetPositionalRecordPrimaryConstructor(positionalRecordType) is not { } primaryCtor)
            {
                // Other constructor-only types are left to the reflection fallback, which picks a constructor at runtime.
                generatedPair = null!;
                return false;
            }

            // [MapFrom]/[MapTo]/name attributes are on the synthesized properties (C# forwards
            // property-targeted attributes from positional parameters to the generated property),
            // so the existing assignment resolution is already correct; only the order changes.
            var byDestName = assignments.ToDictionary(a => a.DestinationPropertyName, StringComparer.OrdinalIgnoreCase);
            var ctorAssignments = new List<PropertyAssignment>(primaryCtor.Parameters.Length + byDestName.Count);
            foreach (var param in primaryCtor.Parameters)
            {
                if (byDestName.TryGetValue(param.Name, out var ctorAssignment))
                {
                    ctorAssignments.Add(new PropertyAssignment(param.Name, ctorAssignment.ValueExpression, ctorAssignment.IsInitOnly));
                    byDestName.Remove(param.Name);
                }
                else
                {
                    // Orphan or [MapIgnore] parameter: CLR default, the same value the reflection fallback passes.
                    ctorAssignments.Add(new PropertyAssignment(param.Name, "default!"));
                }
            }

            var constructorArgumentCount = ctorAssignments.Count;

            // Remaining assignments are properties declared outside the parameter list (`{ get; init; }`).
            ctorAssignments.AddRange(byDestName.Values);

            generatedPair = new GeneratedPair(
                key: pair.SourceType.ToDisplayString(FullyQualifiedTypeFormat) + "->" + pair.DestinationType.ToDisplayString(FullyQualifiedTypeFormat),
                sourceTypeName: pair.SourceType.ToDisplayString(FullyQualifiedTypeFormat),
                destinationTypeName: pair.DestinationType.ToDisplayString(FullyQualifiedTypeFormat),
                assignments: ctorAssignments,
                useConstructorCall: true)
            {
                ConstructorArgumentCount = constructorArgumentCount,
            };

            // Projections are not generated for positional records.
            generatedPair.ProjectionAssignments = null;
            return true;
        }

        generatedPair = new GeneratedPair(
            key: pair.SourceType.ToDisplayString(FullyQualifiedTypeFormat) + "->" + pair.DestinationType.ToDisplayString(FullyQualifiedTypeFormat),
            sourceTypeName: pair.SourceType.ToDisplayString(FullyQualifiedTypeFormat),
            destinationTypeName: pair.DestinationType.ToDisplayString(FullyQualifiedTypeFormat),
            assignments: assignments,
            useObjectInitializer: useObjectInitializer);

        // Build projection assignments (skip converter properties — they're not expression-tree compatible)
        generatedPair.ProjectionAssignments = BuildProjectionAssignments(pair, assignments, context);

        return true;
    }

    private static bool TryBuildPropertyAssignment(
        Compilation compilation,
        MapPairContext pair,
        string origin,
        IndexedProperty sourceIndexed,
        IndexedProperty destinationIndexed,
        INamedTypeSymbol? mapValueConverterInterfaceSymbol,
        INamedTypeSymbol? listTypeSymbol,
        Action<Diagnostic> report,
        HashSet<TypePair> discoveredDependencies,
        out PropertyAssignment assignment)
    {
        var sourceProperty = sourceIndexed.Property;
        var destinationProperty = destinationIndexed.Property;
        var sourceAccess = "source." + EscapeIdentifier(sourceProperty.Name);
        var isInitOnly = destinationProperty.SetMethod?.IsInitOnly == true;

        if (destinationIndexed.ConverterType is not null)
        {
            if (!TryBuildConverterAssignment(
                sourceProperty,
                destinationProperty,
                destinationIndexed.ConverterType,
                mapValueConverterInterfaceSymbol,
                origin,
                pair,
                report,
                out var converterExpression))
            {
                assignment = default;
                return false;
            }

            assignment = new PropertyAssignment(destinationProperty.Name, converterExpression, isInitOnly);
            return true;
        }

        var directConversion = compilation.ClassifyConversion(sourceProperty.Type, destinationProperty.Type);
        if (directConversion.Exists && directConversion.IsImplicit)
        {
            assignment = new PropertyAssignment(destinationProperty.Name, sourceAccess, isInitOnly);
            return true;
        }

        if (IsNullableUnwrap(compilation, sourceProperty.Type, destinationProperty.Type))
        {
            assignment = new PropertyAssignment(destinationProperty.Name, sourceAccess + ".GetValueOrDefault()", isInitOnly);
            return true;
        }

        if (TryBuildCollectionAssignment(
            compilation,
            pair,
            origin,
            sourceProperty,
            destinationProperty,
            sourceAccess,
            listTypeSymbol,
            report,
            discoveredDependencies,
            out var collectionExpression,
            out var collectionCandidate,
            out var inlineCollection))
        {
            assignment = inlineCollection is not null
                ? new PropertyAssignment(destinationProperty.Name, collectionExpression, inlineCollection, isInitOnly)
                : new PropertyAssignment(destinationProperty.Name, collectionExpression, isInitOnly);
            return true;
        }

        if (collectionCandidate)
        {
            assignment = default;
            return false;
        }

        if (TryBuildNestedAssignment(
            pair,
            sourceProperty,
            destinationProperty,
            origin,
            report,
            discoveredDependencies,
            out var nestedExpression,
            out var nestedCandidate))
        {
            assignment = new PropertyAssignment(destinationProperty.Name, nestedExpression, isInitOnly);
            return true;
        }

        if (nestedCandidate)
        {
            assignment = default;
            return false;
        }

        report(Diagnostic.Create(
            IncompatibleTypeDescriptor,
            GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
            origin,
            pair.SourceType.ToDisplayString(),
            sourceProperty.Name,
            sourceProperty.Type.ToDisplayString(),
            pair.DestinationType.ToDisplayString(),
            destinationProperty.Name,
            destinationProperty.Type.ToDisplayString()));

        assignment = default;
        return false;
    }

    private static bool TryBuildConverterAssignment(
        IPropertySymbol sourceProperty,
        IPropertySymbol destinationProperty,
        INamedTypeSymbol converterType,
        INamedTypeSymbol? mapValueConverterInterfaceSymbol,
        string origin,
        MapPairContext pair,
        Action<Diagnostic> report,
        out string expression)
    {
        expression = string.Empty;

        if (converterType.IsAbstract || converterType.TypeKind == TypeKind.Interface || !HasPublicParameterlessConstructor(converterType))
        {
            report(Diagnostic.Create(
                ConverterInstantiationDescriptor,
                GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
                converterType.ToDisplayString(),
                pair.DestinationType.ToDisplayString(),
                destinationProperty.Name));
            return false;
        }

        if (mapValueConverterInterfaceSymbol is null || !ImplementsConverterContract(converterType, mapValueConverterInterfaceSymbol, sourceProperty.Type, destinationProperty.Type))
        {
            report(Diagnostic.Create(
                InvalidConverterDescriptor,
                GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
                pair.DestinationType.ToDisplayString(),
                destinationProperty.Name,
                converterType.ToDisplayString(),
                sourceProperty.Type.ToDisplayString(),
                destinationProperty.Type.ToDisplayString()));
            return false;
        }

        var converterTypeName = converterType.ToDisplayString(FullyQualifiedTypeFormat);
        var sourceTypeName = sourceProperty.Type.ToDisplayString(FullyQualifiedTypeFormat);
        var destinationTypeName = destinationProperty.Type.ToDisplayString(FullyQualifiedTypeFormat);
        var sourceAccess = "source." + EscapeIdentifier(sourceProperty.Name);

        expression = $"ConvertWith<{converterTypeName}, {sourceTypeName}, {destinationTypeName}>({sourceAccess})";

        return true;
    }

    private static bool TryBuildCollectionAssignment(
        Compilation compilation,
        MapPairContext pair,
        string origin,
        IPropertySymbol sourceProperty,
        IPropertySymbol destinationProperty,
        string sourceAccess,
        INamedTypeSymbol? listTypeSymbol,
        Action<Diagnostic> report,
        HashSet<TypePair> discoveredDependencies,
        out string expression,
        out bool collectionCandidate,
        out InlineCollectionData? inlineCollection)
    {
        expression = string.Empty;
        collectionCandidate = false;
        inlineCollection = null;

        // Dictionary<K,V> path — must precede IEnumerable detection because Dictionary<K,V>
        // implements IEnumerable<KeyValuePair<K,V>>, which would otherwise route it through the
        // list helpers and incorrectly fire MSP011.
        if (TryGetDictionaryKeyValueTypes(sourceProperty.Type, out var srcDictKeyType, out var srcDictValueType)
            && TryGetDictionaryKeyValueTypes(destinationProperty.Type, out var dstDictKeyType, out var dstDictValueType)
            && IsSupportedDictionaryDestination(destinationProperty.Type))
        {
            collectionCandidate = true;

            var keyConversion = compilation.ClassifyConversion(srcDictKeyType, dstDictKeyType);
            if (!keyConversion.Exists || !keyConversion.IsImplicit)
            {
                report(Diagnostic.Create(
                    IncompatibleTypeDescriptor,
                    GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
                    origin,
                    pair.SourceType.ToDisplayString(),
                    sourceProperty.Name,
                    sourceProperty.Type.ToDisplayString(),
                    pair.DestinationType.ToDisplayString(),
                    destinationProperty.Name,
                    destinationProperty.Type.ToDisplayString()));
                return false;
            }

            var srcKeyFqn = NormalizeTypeForPair(srcDictKeyType).ToDisplayString(FullyQualifiedTypeFormat);
            var srcValFqn = NormalizeTypeForPair(srcDictValueType).ToDisplayString(FullyQualifiedTypeFormat);
            var dstValFqn = NormalizeTypeForPair(dstDictValueType).ToDisplayString(FullyQualifiedTypeFormat);

            var valueConversion = compilation.ClassifyConversion(srcDictValueType, dstDictValueType);
            string valueProjection;
            if (valueConversion.Exists && valueConversion.IsImplicit)
            {
                valueProjection = "static v => v";
            }
            else if (IsNullableUnwrap(compilation, srcDictValueType, dstDictValueType))
            {
                valueProjection = "static v => v.GetValueOrDefault()";
            }
            else if (IsNestedCandidate(srcDictValueType, dstDictValueType) && CanConstructDestinationType(dstDictValueType))
            {
                discoveredDependencies.Add(new TypePair(
                    NormalizeTypeForPair(srcDictValueType),
                    NormalizeTypeForPair(dstDictValueType)));
                var valCanBeNull = CanBeNull(srcDictValueType);
                valueProjection = valCanBeNull
                    ? $"static v => v is null ? default({dstValFqn})! : MapKnown<{srcValFqn}, {dstValFqn}>(v)"
                    : $"static v => MapKnown<{srcValFqn}, {dstValFqn}>(v)";
            }
            else
            {
                report(Diagnostic.Create(
                    IncompatibleTypeDescriptor,
                    GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
                    origin,
                    pair.SourceType.ToDisplayString(),
                    sourceProperty.Name,
                    sourceProperty.Type.ToDisplayString(),
                    pair.DestinationType.ToDisplayString(),
                    destinationProperty.Name,
                    destinationProperty.Type.ToDisplayString()));
                return false;
            }

            expression = $"MapDictionary<{srcKeyFqn}, {srcValFqn}, {dstValFqn}>({sourceAccess}, {valueProjection})!";
            return true;
        }

        if (!TryGetEnumerableElementType(sourceProperty.Type, out var sourceElementType)
            || !TryGetEnumerableElementType(destinationProperty.Type, out var destinationElementType))
        {
            return false;
        }

        collectionCandidate = true;

        if (!TryBuildCollectionElementProjection(
            compilation,
            pair,
            origin,
            sourceProperty,
            destinationProperty,
            sourceElementType,
            destinationElementType,
            report,
            discoveredDependencies,
            out var projection,
            out var srcElemFqnForInline,
            out var dstElemFqnForInline,
            out var elemCanBeNullForInline))
        {
            return false;
        }

        if (destinationProperty.Type is IArrayTypeSymbol)
        {
            expression = $"MapCollectionToArray<{sourceElementType.ToDisplayString(FullyQualifiedTypeFormat)}, {destinationElementType.ToDisplayString(FullyQualifiedTypeFormat)}>({sourceAccess}, static item => {projection})!";
            return true;
        }

        if (listTypeSymbol is not null)
        {
            var constructedList = listTypeSymbol.Construct(destinationElementType);
            var listConversion = compilation.ClassifyConversion(constructedList, destinationProperty.Type);
            if (listConversion.Exists && listConversion.IsImplicit)
            {
                var srcIsConcreteList = sourceProperty.Type is INamedTypeSymbol srcNamed
                    && SymbolEqualityComparer.Default.Equals(srcNamed.OriginalDefinition, listTypeSymbol);
                var destIsConcreteList = destinationProperty.Type is INamedTypeSymbol dstNamed
                    && SymbolEqualityComparer.Default.Equals(dstNamed.OriginalDefinition, listTypeSymbol);
                var listHelperName = srcIsConcreteList && destIsConcreteList ? "MapListToList" : "MapCollectionToList";
                expression = $"{listHelperName}<{sourceElementType.ToDisplayString(FullyQualifiedTypeFormat)}, {destinationElementType.ToDisplayString(FullyQualifiedTypeFormat)}>({sourceAccess}, static item => {projection})!";
                // For List<T>-to-List<D> with a nested-type element, record inline loop data so emission
                // can generate a direct for-loop instead of a delegate-based helper call.
                if (srcIsConcreteList && destIsConcreteList && srcElemFqnForInline is not null)
                {
                    inlineCollection = new InlineCollectionData(sourceAccess, srcElemFqnForInline, dstElemFqnForInline!, elemCanBeNullForInline);
                }

                return true;
            }
        }

        report(Diagnostic.Create(
            UnsupportedCollectionDestinationDescriptor,
            GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
            pair.DestinationType.ToDisplayString(),
            destinationProperty.Name,
            destinationProperty.Type.ToDisplayString()));

        return false;
    }

    private static bool TryBuildCollectionElementProjection(
        Compilation compilation,
        MapPairContext pair,
        string origin,
        IPropertySymbol sourceProperty,
        IPropertySymbol destinationProperty,
        ITypeSymbol sourceElementType,
        ITypeSymbol destinationElementType,
        Action<Diagnostic> report,
        HashSet<TypePair> discoveredDependencies,
        out string projection,
        out string? normalizedSrcElemFqn,
        out string? normalizedDstElemFqn,
        out bool elemCanBeNull)
    {
        projection = string.Empty;
        normalizedSrcElemFqn = null;
        normalizedDstElemFqn = null;
        elemCanBeNull = false;

        var elementConversion = compilation.ClassifyConversion(sourceElementType, destinationElementType);
        if (elementConversion.Exists && elementConversion.IsImplicit)
        {
            projection = "item";
            return true;
        }

        if (IsNullableUnwrap(compilation, sourceElementType, destinationElementType))
        {
            projection = "item.GetValueOrDefault()";
            return true;
        }

        if (!IsNestedCandidate(sourceElementType, destinationElementType))
        {
            report(Diagnostic.Create(
                IncompatibleTypeDescriptor,
                GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
                origin,
                pair.SourceType.ToDisplayString(),
                sourceProperty.Name,
                sourceProperty.Type.ToDisplayString(),
                pair.DestinationType.ToDisplayString(),
                destinationProperty.Name,
                destinationProperty.Type.ToDisplayString()));
            return false;
        }

        if (!CanConstructDestinationType(destinationElementType))
        {
            report(Diagnostic.Create(
                DestinationConstructionDescriptor,
                GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
                destinationElementType.ToDisplayString(),
                origin));
            return false;
        }

        var normalizedSourceElementType = NormalizeTypeForPair(sourceElementType);
        var normalizedDestinationElementType = NormalizeTypeForPair(destinationElementType);

        var sourceElementTypeName = normalizedSourceElementType.ToDisplayString(FullyQualifiedTypeFormat);
        var destinationElementTypeName = normalizedDestinationElementType.ToDisplayString(FullyQualifiedTypeFormat);
        discoveredDependencies.Add(new TypePair(
            normalizedSourceElementType,
            normalizedDestinationElementType));

        elemCanBeNull = CanBeNull(sourceElementType);
        normalizedSrcElemFqn = sourceElementTypeName;
        normalizedDstElemFqn = destinationElementTypeName;

        if (elemCanBeNull)
        {
            projection = $"item is null ? default! : MapKnown<{sourceElementTypeName}, {destinationElementTypeName}>(item)";
        }
        else
        {
            projection = $"MapKnown<{sourceElementTypeName}, {destinationElementTypeName}>(item)";
        }

        return true;
    }

    private static bool TryBuildNestedAssignment(
        MapPairContext pair,
        IPropertySymbol sourceProperty,
        IPropertySymbol destinationProperty,
        string origin,
        Action<Diagnostic> report,
        HashSet<TypePair> discoveredDependencies,
        out string expression,
        out bool nestedCandidate)
    {
        expression = string.Empty;
        nestedCandidate = false;

        if (!IsNestedCandidate(sourceProperty.Type, destinationProperty.Type))
        {
            return false;
        }

        nestedCandidate = true;

        if (!CanConstructDestinationType(destinationProperty.Type))
        {
            report(Diagnostic.Create(
                DestinationConstructionDescriptor,
                GetLocationOrFallback(destinationProperty, pair.InvocationLocation),
                destinationProperty.Type.ToDisplayString(),
                origin));
            return false;
        }

        var normalizedSourceType = NormalizeTypeForPair(sourceProperty.Type);
        var normalizedDestinationType = NormalizeTypeForPair(destinationProperty.Type);

        var sourceTypeName = normalizedSourceType.ToDisplayString(FullyQualifiedTypeFormat);
        var destinationTypeName = normalizedDestinationType.ToDisplayString(FullyQualifiedTypeFormat);
        var sourceAccess = "source." + EscapeIdentifier(sourceProperty.Name);
        discoveredDependencies.Add(new TypePair(
            normalizedSourceType,
            normalizedDestinationType));

        if (CanBeNull(sourceProperty.Type))
        {
            expression = $"{sourceAccess} is null ? default! : MapKnown<{sourceTypeName}, {destinationTypeName}>({sourceAccess})";
        }
        else
        {
            expression = $"MapKnown<{sourceTypeName}, {destinationTypeName}>({sourceAccess})";
        }

        return true;
    }

    private static IReadOnlyList<ProjectionAssignment>? BuildProjectionAssignments(
        MapPairContext pair,
        IReadOnlyList<PropertyAssignment> assignments,
        SourceProductionContext context)
    {
        var projections = new List<ProjectionAssignment>(assignments.Count);
        var destinationProperties = GetAllProperties(pair.DestinationType)
            .Where(p => !p.IsStatic && !p.IsIndexer)
            .ToDictionary(p => p.Name, StringComparer.Ordinal);

        foreach (var assignment in assignments)
        {
            var valueExpr = assignment.ValueExpression;
            var destinationTypeName = destinationProperties.TryGetValue(assignment.DestinationPropertyName, out var destinationProperty)
                ? destinationProperty.Type.ToDisplayString(FullyQualifiedTypeFormat)
                : "object";

            // Skip ForMember assignments — their expressions are arbitrary C# that may not be
            // translatable to expression trees (e.g. method calls, aggregates).
            if (assignment.ExcludeFromProjection)
            {
                continue;
            }

            if (assignment.ProjectionExpression is { } explicitProjection)
            {
                projections.Add(new ProjectionAssignment(assignment.DestinationPropertyName, explicitProjection, destinationTypeName));
                continue;
            }

            // Skip converter-based assignments — not translatable to expression trees
            if (valueExpr.StartsWith("ConvertWith<", StringComparison.Ordinal))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ProjectionConverterSkippedDescriptor,
                    pair.InvocationLocation,
                    pair.DestinationType.ToDisplayString(),
                    assignment.DestinationPropertyName));
                continue;
            }

            // For inline collections we need a .Select().ToList() expression
            if (assignment.InlineCollection is { } inline)
            {
                // Build: source.Prop == null ? null : source.Prop.Select(__e => ProjectPair_N(__e)).ToList()
                // We'll use a placeholder that gets substituted later just like MapKnown substitution
                var projExpr = BuildProjectionCollectionExpression(inline.SourceAccess, inline.SourceElemFqn, inline.DestElemFqn, inline.ElemCanBeNull);
                projections.Add(new ProjectionAssignment(assignment.DestinationPropertyName, projExpr, destinationTypeName));
                continue;
            }

            // Standard value expression — replace MapKnown<A,B>(x) with inline member-init call placeholder
            // We keep the expression but replace MapKnown with ProjectKnown so the generator can substitute
            var projValue = valueExpr.Replace("MapKnown<", "ProjectKnown<");
            // Expression trees don't support 'is null' / 'is not null' pattern matching — replace with == / !=
            projValue = projValue.Replace(" is null ?", " == null ?");
            projValue = projValue.Replace(" is null ", " == null ");
            projValue = projValue.Replace(" is not null ", " != null ");
            // Replace "? default :" with "? null :" so expression trees can compile (for reference types)
            projValue = projValue.Replace("? default! :", "? null! :");
            projections.Add(new ProjectionAssignment(assignment.DestinationPropertyName, projValue, destinationTypeName));
        }

        return projections;
    }

    private static string BuildProjectionCollectionExpression(string sourceAccess, string srcElemFqn, string dstElemFqn, bool elemCanBeNull)
    {
        if (elemCanBeNull)
        {
            return $"{sourceAccess} == null ? null! : {sourceAccess}.Select(static __e => __e == null ? default({dstElemFqn})! : ProjectKnown<{srcElemFqn}, {dstElemFqn}>(__e)).ToList()";
        }
        return $"{sourceAccess} == null ? null! : {sourceAccess}.Select(static __e => ProjectKnown<{srcElemFqn}, {dstElemFqn}>(__e)).ToList()";
    }

    private static IEnumerable<IPropertySymbol> GetAllProperties(ITypeSymbol type)
    {
        var current = type;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (current is INamedTypeSymbol namedType)
        {
            foreach (var member in namedType.GetMembers().OfType<IPropertySymbol>())
            {
                // Indexers ("this[]") cannot be read or assigned as plain members.
                if (member.IsIndexer)
                    continue;

                // Derived-class declaration takes priority; skip base-class duplicate names.
                if (seen.Add(member.Name))
                    yield return member;
            }
            current = namedType.BaseType;
        }
    }

    private static Dictionary<int, IndexedProperty> CollectIndexedProperties(
        ITypeSymbol type,
        INamedTypeSymbol mapIndexAttributeSymbol,
        INamedTypeSymbol? mapConverterAttributeSymbol,
        Location fallbackLocation,
        DiagnosticDescriptor duplicateDescriptor,
        DiagnosticDescriptor accessorDescriptor,
        bool isDestination,
        SourceProductionContext context,
        ref bool hasErrors)
    {
        var indexedProperties = new Dictionary<int, IndexedProperty>();

        foreach (var property in GetAllProperties(type))
        {
            if (!TryGetMapIndex(property, mapIndexAttributeSymbol, out var index))
            {
                continue;
            }

            if (index < 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    InvalidIndexDescriptor,
                    GetLocationOrFallback(property, fallbackLocation),
                    type.ToDisplayString(),
                    property.Name,
                    index));
                hasErrors = true;
                continue;
            }

            if (property.IsStatic)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    StaticIndexedPropertyDescriptor,
                    GetLocationOrFallback(property, fallbackLocation),
                    type.ToDisplayString(),
                    property.Name,
                    index));
                hasErrors = true;
                continue;
            }

            if (isDestination)
            {
                if (property.SetMethod is null || property.SetMethod.DeclaredAccessibility != Accessibility.Public)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        accessorDescriptor,
                        GetLocationOrFallback(property, fallbackLocation),
                        type.ToDisplayString(),
                        property.Name,
                        index));
                    hasErrors = true;
                    continue;
                }
            }
            else
            {
                if (property.GetMethod is null || property.GetMethod.DeclaredAccessibility != Accessibility.Public)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        accessorDescriptor,
                        GetLocationOrFallback(property, fallbackLocation),
                        type.ToDisplayString(),
                        property.Name,
                        index));
                    hasErrors = true;
                    continue;
                }
            }

            var converterType = isDestination && mapConverterAttributeSymbol is not null
                ? TryGetMapConverterType(property, mapConverterAttributeSymbol)
                : null;

            if (indexedProperties.ContainsKey(index))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    duplicateDescriptor,
                    GetLocationOrFallback(property, fallbackLocation),
                    type.ToDisplayString(),
                    index));
                hasErrors = true;
            }
            else
            {
                indexedProperties.Add(index, new IndexedProperty(property, converterType));
            }
        }

        return indexedProperties;
    }

    private static bool TryGetMapIndex(IPropertySymbol property, INamedTypeSymbol mapIndexAttributeSymbol, out int index)
    {
        // Check property attributes first (handles [property: MapIndex(n)] and regular property usage)
        foreach (var attributeData in property.GetAttributes())
        {
            if (!SymbolEqualityComparer.Default.Equals(attributeData.AttributeClass, mapIndexAttributeSymbol))
            {
                continue;
            }

            if (attributeData.ConstructorArguments.Length == 1
                && attributeData.ConstructorArguments[0].Value is int intValue)
            {
                index = intValue;
                return true;
            }
        }

        // Fallback: for positional records, also check the corresponding constructor parameter.
        // This enables [MapIndex(n)] directly on the parameter without the [property: ...] specifier.
        var param = GetCorrespondingConstructorParameter(property);
        if (param is not null)
        {
            foreach (var attributeData in param.GetAttributes())
            {
                if (!SymbolEqualityComparer.Default.Equals(attributeData.AttributeClass, mapIndexAttributeSymbol))
                {
                    continue;
                }

                if (attributeData.ConstructorArguments.Length == 1
                    && attributeData.ConstructorArguments[0].Value is int paramIntValue)
                {
                    index = paramIntValue;
                    return true;
                }
            }
        }

        index = default;
        return false;
    }

    private static INamedTypeSymbol? TryGetMapConverterType(IPropertySymbol property, INamedTypeSymbol mapConverterAttributeSymbol)
    {
        foreach (var attributeData in property.GetAttributes())
        {
            if (!SymbolEqualityComparer.Default.Equals(attributeData.AttributeClass, mapConverterAttributeSymbol))
            {
                continue;
            }

            if (attributeData.ConstructorArguments.Length == 1
                && attributeData.ConstructorArguments[0].Value is INamedTypeSymbol converterType)
            {
                return converterType;
            }
        }

        // Fallback: for positional records, also check the corresponding constructor parameter.
        var param = GetCorrespondingConstructorParameter(property);
        if (param is not null)
        {
            foreach (var attributeData in param.GetAttributes())
            {
                if (!SymbolEqualityComparer.Default.Equals(attributeData.AttributeClass, mapConverterAttributeSymbol))
                {
                    continue;
                }

                if (attributeData.ConstructorArguments.Length == 1
                    && attributeData.ConstructorArguments[0].Value is INamedTypeSymbol paramConverterType)
                {
                    return paramConverterType;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// True when <paramref name="property"/> — or, for a positional record, its primary-constructor parameter —
    /// carries <paramref name="attributeSymbol"/>.
    /// </summary>
    private static bool HasAttribute(IPropertySymbol property, INamedTypeSymbol attributeSymbol)
    {
        if (property.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attributeSymbol)))
            return true;

        var parameter = GetCorrespondingConstructorParameter(property);
        return parameter is not null
            && parameter.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attributeSymbol));
    }

    private static bool TryGetStringAttributeArg(IPropertySymbol property, INamedTypeSymbol attributeSymbol, out string value)
    {
        // Check property attributes first (handles [property: MapFrom/To("X")] and regular property usage)
        foreach (var attributeData in property.GetAttributes())
        {
            if (!SymbolEqualityComparer.Default.Equals(attributeData.AttributeClass, attributeSymbol))
                continue;

            if (attributeData.ConstructorArguments.Length == 1
                && attributeData.ConstructorArguments[0].Value is string s
                && !string.IsNullOrWhiteSpace(s))
            {
                value = s;
                return true;
            }
        }

        // Fallback: for positional records, also check the corresponding constructor parameter.
        // This enables [MapFrom("X")] / [MapTo("X")] directly on the parameter without [property: ...] specifier.
        var param = GetCorrespondingConstructorParameter(property);
        if (param is not null)
        {
            foreach (var attributeData in param.GetAttributes())
            {
                if (!SymbolEqualityComparer.Default.Equals(attributeData.AttributeClass, attributeSymbol))
                    continue;

                if (attributeData.ConstructorArguments.Length == 1
                    && attributeData.ConstructorArguments[0].Value is string paramS
                    && !string.IsNullOrWhiteSpace(paramS))
                {
                    value = paramS;
                    return true;
                }
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool ImplementsConverterContract(
        INamedTypeSymbol converterType,
        INamedTypeSymbol converterInterface,
        ITypeSymbol sourceType,
        ITypeSymbol destinationType)
    {
        foreach (var contract in converterType.AllInterfaces)
        {
            if (!contract.IsGenericType)
            {
                continue;
            }

            if (!SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, converterInterface))
            {
                continue;
            }

            var genericArguments = contract.TypeArguments;
            if (genericArguments.Length != 2)
            {
                continue;
            }

            if (SymbolEqualityComparer.Default.Equals(genericArguments[0], sourceType)
                && SymbolEqualityComparer.Default.Equals(genericArguments[1], destinationType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPublicParameterlessConstructor(INamedTypeSymbol type)
    {
        if (type.IsValueType)
        {
            return true;
        }

        return type.InstanceConstructors.Any(constructor =>
            constructor.DeclaredAccessibility == Accessibility.Public
            && constructor.Parameters.Length == 0);
    }

    private static bool IsNestedCandidate(ITypeSymbol sourceType, ITypeSymbol destinationType)
    {
        if (sourceType.SpecialType == SpecialType.System_String || destinationType.SpecialType == SpecialType.System_String)
        {
            return false;
        }

        if (TryGetEnumerableElementType(sourceType, out _) || TryGetEnumerableElementType(destinationType, out _))
        {
            return false;
        }

        return IsComplexMappableType(sourceType) && IsComplexMappableType(destinationType);
    }

    /// <summary>
    /// Returns true for user-defined classes and structs whose members can be mapped property-by-property.
    /// Primitives, <c>string</c>, <c>object</c>, <c>decimal</c>, <see cref="Nullable{T}"/>, enums and any
    /// type from the <c>System</c> namespace (e.g. <c>DateTime</c>, <c>DateTimeOffset</c>, <c>Guid</c>) are
    /// excluded: mapping them member-by-member would silently produce an empty/default value.
    /// </summary>
    private static bool IsComplexMappableType(ITypeSymbol type)
    {
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
            return false;

        if (type.SpecialType != SpecialType.None)
            return false;

        if (type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            return false;

        var ns = type.ContainingNamespace;
        while (ns is not null && !ns.IsGlobalNamespace && !ns.ContainingNamespace.IsGlobalNamespace)
            ns = ns.ContainingNamespace;

        return ns is null || ns.IsGlobalNamespace || !string.Equals(ns.Name, "System", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true when <paramref name="sourceType"/> is <c>Nullable&lt;T&gt;</c> and <c>T</c> converts implicitly
    /// to <paramref name="destinationType"/>. Such members are mapped with <c>GetValueOrDefault()</c>
    /// (null becomes <c>default(T)</c>), which is also translatable by EF Core in projections.
    /// </summary>
    private static bool IsNullableUnwrap(Compilation compilation, ITypeSymbol sourceType, ITypeSymbol destinationType)
    {
        if (sourceType is not INamedTypeSymbol named
            || named.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T)
            return false;

        var conversion = compilation.ClassifyConversion(named.TypeArguments[0], destinationType);
        return conversion.Exists && conversion.IsImplicit;
    }

    private static bool TryGetDictionaryKeyValueTypes(ITypeSymbol type, out ITypeSymbol keyType, out ITypeSymbol valueType)
    {
        keyType = null!;
        valueType = null!;

        // Check the type itself (handles IDictionary<K,V> and IReadOnlyDictionary<K,V> as property types)
        if (type is INamedTypeSymbol selfNamed && selfNamed.IsGenericType && selfNamed.TypeArguments.Length == 2)
        {
            var selfUnbound = selfNamed.ConstructUnboundGenericType().ToDisplayString();
            if (selfUnbound == "System.Collections.Generic.IDictionary<,>" ||
                selfUnbound == "System.Collections.Generic.IReadOnlyDictionary<,>")
            {
                keyType = selfNamed.TypeArguments[0];
                valueType = selfNamed.TypeArguments[1];
                return true;
            }
        }

        // Check AllInterfaces (handles Dictionary<K,V> and other implementing types)
        foreach (var iface in type.AllInterfaces)
        {
            if (!iface.IsGenericType || iface.TypeArguments.Length != 2)
                continue;
            var unbound = iface.ConstructUnboundGenericType().ToDisplayString();
            if (unbound == "System.Collections.Generic.IDictionary<,>" ||
                unbound == "System.Collections.Generic.IReadOnlyDictionary<,>")
            {
                keyType = iface.TypeArguments[0];
                valueType = iface.TypeArguments[1];
                return true;
            }
        }

        return false;
    }

    private static bool IsSupportedDictionaryDestination(ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol namedType || !namedType.IsGenericType || namedType.TypeArguments.Length != 2)
            return false;
        var unbound = namedType.ConstructUnboundGenericType().ToDisplayString();
        return unbound == "System.Collections.Generic.Dictionary<,>" ||
               unbound == "System.Collections.Generic.IDictionary<,>" ||
               unbound == "System.Collections.Generic.IReadOnlyDictionary<,>";
    }

    private static bool TryGetEnumerableElementType(ITypeSymbol type, out ITypeSymbol elementType)
    {
        elementType = null!;

        if (type.SpecialType == SpecialType.System_String)
        {
            return false;
        }

        if (type is IArrayTypeSymbol arrayType)
        {
            elementType = arrayType.ElementType;
            return true;
        }

        if (type is INamedTypeSymbol namedType
            && namedType.IsGenericType
            && namedType.TypeArguments.Length == 1)
        {
            var candidate = namedType.TypeArguments[0];
            foreach (var interfaceType in namedType.AllInterfaces)
            {
                if (interfaceType.IsGenericType
                    && interfaceType.ConstructUnboundGenericType().ToDisplayString() == "System.Collections.Generic.IEnumerable<>")
                {
                    elementType = candidate;
                    return true;
                }
            }

            if (namedType.ConstructUnboundGenericType().ToDisplayString() == "System.Collections.Generic.IEnumerable<>")
            {
                elementType = candidate;
                return true;
            }
        }

        foreach (var interfaceType in type.AllInterfaces)
        {
            if (interfaceType.IsGenericType
                && interfaceType.ConstructUnboundGenericType().ToDisplayString() == "System.Collections.Generic.IEnumerable<>")
            {
                elementType = interfaceType.TypeArguments[0];
                return true;
            }
        }

        return false;
    }

    private static bool CanConstructDestinationType(ITypeSymbol destinationType)
    {
        if (destinationType.IsValueType)
        {
            return true;
        }

        if (destinationType is not INamedTypeSymbol namedType)
        {
            return false;
        }

        return namedType.InstanceConstructors.Any(constructor =>
            constructor.DeclaredAccessibility == Accessibility.Public
            && constructor.Parameters.Length == 0);
    }

    /// <summary>
    /// Returns the primary constructor of a positional record: the public constructor whose
    /// parameters correspond to the record's positional properties (not the copy constructor).
    /// Returns null if the type is not a positional record or has no suitable constructor.
    /// </summary>
    private static IMethodSymbol? GetPositionalRecordPrimaryConstructor(INamedTypeSymbol type)
    {
        if (!type.IsRecord)
        {
            return null;
        }

        // The copy constructor has exactly one parameter of the same record type.
        // The primary constructor is any other public constructor with at least one parameter.
        foreach (var ctor in type.InstanceConstructors)
        {
            if (ctor.DeclaredAccessibility != Accessibility.Public)
            {
                continue;
            }

            if (ctor.Parameters.Length == 0)
            {
                continue;
            }

            // Skip the compiler-generated copy constructor
            if (ctor.Parameters.Length == 1
                && SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, type))
            {
                continue;
            }

            return ctor;
        }

        return null;
    }

    /// <summary>
    /// For a synthesized property of a positional record, returns the corresponding primary constructor parameter.
    /// This enables reading attributes placed directly on the parameter (e.g. <c>[MapFrom("X")]</c>)
    /// as a clean alternative to the explicit <c>[property: MapFrom("X")]</c> specifier.
    /// Returns null if the property has no corresponding positional parameter.
    /// </summary>
    private static IParameterSymbol? GetCorrespondingConstructorParameter(IPropertySymbol property)
    {
        if (property.ContainingType is not INamedTypeSymbol containingType || !containingType.IsRecord)
            return null;

        var primaryCtor = GetPositionalRecordPrimaryConstructor(containingType);
        if (primaryCtor is null)
            return null;

        foreach (var param in primaryCtor.Parameters)
        {
            if (string.Equals(param.Name, property.Name, StringComparison.OrdinalIgnoreCase))
                return param;
        }

        return null;
    }

    private static bool CanBeNull(ITypeSymbol type)
    {
        if (type.IsReferenceType)
        {
            return true;
        }

        return type is INamedTypeSymbol namedType
            && namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
    }

    private static Location GetLocationOrFallback(ISymbol symbol, Location fallback)
    {
        foreach (var location in symbol.Locations)
        {
            if (location.IsInSource)
            {
                return location;
            }
        }

        return fallback;
    }

    private static string GenerateResolverSource(IReadOnlyList<GeneratedPair> pairs)
    {
        var builder = new StringBuilder();

        builder.AppendLine("// <auto-generated />");
        builder.AppendLine("#nullable enable");
        builder.AppendLine("using System;");
        builder.AppendLine("using System.Collections.Generic;");
        builder.AppendLine("using System.Linq;");
        builder.AppendLine("using System.Linq.Expressions;");
        builder.AppendLine("using System.Runtime.CompilerServices;");
        builder.AppendLine();
        builder.AppendLine("namespace MappShark.Generated");
        builder.AppendLine("{");
        builder.AppendLine("    internal static class IndexedMapResolver");
        builder.AppendLine("    {");
        builder.AppendLine("        [ModuleInitializer]");
        builder.AppendLine("        internal static void Register()");
        builder.AppendLine("        {");

        foreach (var pair in pairs)
        {
            builder.Append("            global::MappShark.Internal.MapperRegistry.Register<");
            builder.Append(pair.SourceTypeName);
            builder.Append(", ");
            builder.Append(pair.DestinationTypeName);
            builder.Append(">(");
            builder.Append(pair.MethodName);
            builder.AppendLine(");");
        }

        foreach (var pair in pairs)
        {
            if (pair.ProjectionAssignments is null) continue;
            builder.Append("            global::MappShark.Internal.MapperRegistry.RegisterProjection<");
            builder.Append(pair.SourceTypeName);
            builder.Append(", ");
            builder.Append(pair.DestinationTypeName);
            builder.Append(">(ProjectionCache_");
            builder.Append(pair.MethodName);
            builder.AppendLine(".Expr);");
        }

        builder.AppendLine("        }");
        builder.AppendLine();
        // MapKnown helper — uses a static cached delegate per type-pair (O(1) field access on
        // the hot path). The static field is initialized once via the registry; no new()
        // constraint is needed because MapperRegistry is constraint-free.
        builder.AppendLine("        private static TDestination MapKnown<TSource, TDestination>(TSource source)");
        builder.AppendLine("        {");
        builder.AppendLine("            return KnownMapCache<TSource, TDestination>.Map(source);");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        private static class KnownMapCache<TSource, TDestination>");
        builder.AppendLine("        {");
        builder.AppendLine("            public static readonly global::System.Func<TSource, TDestination> Map = Resolve();");
        builder.AppendLine("            private static global::System.Func<TSource, TDestination> Resolve()");
        builder.AppendLine("            {");
        builder.AppendLine("                if (global::MappShark.Internal.MapperRegistry.TryGetMapper<TSource, TDestination>(out var fn))");
        builder.AppendLine("                    return fn;");
        builder.AppendLine("                return static src => global::MappShark.Mapper.Map<TSource, TDestination>(src!);");
        builder.AppendLine("            }");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        private static List<TDestinationElement>? MapCollectionToList<TSourceElement, TDestinationElement>(IEnumerable<TSourceElement>? source, Func<TSourceElement, TDestinationElement> projector)");
        builder.AppendLine("        {");
        builder.AppendLine("            if (source is null)");
        builder.AppendLine("            {");
        builder.AppendLine("                return null;");
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            if (source is ICollection<TSourceElement> sourceCollection)");
        builder.AppendLine("            {");
        builder.AppendLine("                var result = new List<TDestinationElement>(sourceCollection.Count);");
        builder.AppendLine("                foreach (var item in sourceCollection)");
        builder.AppendLine("                {");
        builder.AppendLine("                    result.Add(projector(item));");
        builder.AppendLine("                }");
        builder.AppendLine();
        builder.AppendLine("                return result;");
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            var list = new List<TDestinationElement>();");
        builder.AppendLine("            foreach (var item in source)");
        builder.AppendLine("            {");
        builder.AppendLine("                list.Add(projector(item));");
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            return list;");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        private static TDestinationElement[]? MapCollectionToArray<TSourceElement, TDestinationElement>(IEnumerable<TSourceElement>? source, Func<TSourceElement, TDestinationElement> projector)");
        builder.AppendLine("        {");
        builder.AppendLine("            if (source is null)");
        builder.AppendLine("            {");
        builder.AppendLine("                return null;");
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            if (source is ICollection<TSourceElement> sourceCollection)");
        builder.AppendLine("            {");
        builder.AppendLine("                var result = new TDestinationElement[sourceCollection.Count];");
        builder.AppendLine("                var index = 0;");
        builder.AppendLine("                foreach (var item in sourceCollection)");
        builder.AppendLine("                {");
        builder.AppendLine("                    result[index++] = projector(item);");
        builder.AppendLine("                }");
        builder.AppendLine();
        builder.AppendLine("                return result;");
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            var list = new List<TDestinationElement>();");
        builder.AppendLine("            foreach (var item in source)");
        builder.AppendLine("            {");
        builder.AppendLine("                list.Add(projector(item));");
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            return list.ToArray();");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        private static List<TDestinationElement>? MapListToList<TSourceElement, TDestinationElement>(List<TSourceElement>? source, Func<TSourceElement, TDestinationElement> projector)");
        builder.AppendLine("        {");
        builder.AppendLine("            if (source is null)");
        builder.AppendLine("            {");
        builder.AppendLine("                return null;");
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            var result = new List<TDestinationElement>(source.Count);");
        builder.AppendLine("            for (var i = 0; i < source.Count; i++)");
        builder.AppendLine("            {");
        builder.AppendLine("                result.Add(projector(source[i]));");
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            return result;");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        private static Dictionary<TKey, TDestValue>? MapDictionary<TKey, TSourceValue, TDestValue>(IEnumerable<KeyValuePair<TKey, TSourceValue>>? source, Func<TSourceValue, TDestValue> projector)");
        builder.AppendLine("            where TKey : notnull");
        builder.AppendLine("        {");
        builder.AppendLine("            if (source is null)");
        builder.AppendLine("            {");
        builder.AppendLine("                return null;");
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            var result = source is ICollection<KeyValuePair<TKey, TSourceValue>> col ? new Dictionary<TKey, TDestValue>(col.Count) : new Dictionary<TKey, TDestValue>();");
        builder.AppendLine("            foreach (var kvp in source)");
        builder.AppendLine("            {");
        builder.AppendLine("                result[kvp.Key] = projector(kvp.Value);");
        builder.AppendLine("            }");
        builder.AppendLine();
        builder.AppendLine("            return result;");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        private static TDestinationMember ConvertWith<TConverter, TSourceMember, TDestinationMember>(TSourceMember value)");
        builder.AppendLine("            where TConverter : global::MappShark.IMapValueConverter<TSourceMember, TDestinationMember>, new()");
        builder.AppendLine("        {");
        builder.AppendLine("            return ConverterCache<TConverter, TSourceMember, TDestinationMember>.Instance.Convert(value);");
        builder.AppendLine("        }");
        builder.AppendLine();
        builder.AppendLine("        private static class ConverterCache<TConverter, TSourceMember, TDestinationMember>");
        builder.AppendLine("            where TConverter : global::MappShark.IMapValueConverter<TSourceMember, TDestinationMember>, new()");
        builder.AppendLine("        {");
        builder.AppendLine("            public static readonly TConverter Instance = new();");
        builder.AppendLine("        }");

        // Build direct-call substitution map: "MapKnown<SrcFQN, DstFQN>(" → "MethodName("
        var directCallMap = new Dictionary<string, string>(pairs.Count);
        foreach (var pair in pairs)
        {
            directCallMap[$"MapKnown<{pair.SourceTypeName}, {pair.DestinationTypeName}>("] = pair.MethodName + "(";
        }

        foreach (var pair in pairs)
        {
            // Recursive pairs: MapPair_N is a depth-guarded wrapper around MapPair_N_Core. Every caller
            // (registry, nested direct calls) goes through the wrapper.
            var bodyMethodName = pair.IsRecursive ? pair.MethodName + "_Core" : pair.MethodName;
            if (pair.IsRecursive)
            {
                builder.AppendLine();
                builder.Append("        private static ").Append(pair.DestinationTypeName).Append(' ').Append(pair.MethodName)
                    .Append('(').Append(pair.SourceTypeName).AppendLine(" source)");
                builder.AppendLine("        {");
                builder.AppendLine("            if (!global::MappShark.Internal.MappingDepth.TryEnter())");
                builder.Append("                global::MappShark.Internal.MappingDepth.ThrowMaxDepthExceeded(typeof(")
                    .Append(pair.SourceTypeName).Append("), typeof(").Append(pair.DestinationTypeName).AppendLine("));");
                builder.AppendLine("            try");
                builder.AppendLine("            {");
                builder.Append("                return ").Append(bodyMethodName).AppendLine("(source);");
                builder.AppendLine("            }");
                builder.AppendLine("            finally");
                builder.AppendLine("            {");
                builder.AppendLine("                global::MappShark.Internal.MappingDepth.Exit();");
                builder.AppendLine("            }");
                builder.AppendLine("        }");
            }

            builder.AppendLine();
            builder.Append("        private static ");
            builder.Append(pair.DestinationTypeName);
            builder.Append(' ');
            builder.Append(bodyMethodName);
            builder.Append("(");
            builder.Append(pair.SourceTypeName);
            builder.AppendLine(" source)");
            builder.AppendLine("        {");

            if (pair.UseObjectInitializer)
            {
                // Object initializer syntax for init-only properties (records with explicit init setters).
                // Inline-collection optimization is not used here — ValueExpression is always a single expression.
                builder.Append("            return new ");
                builder.AppendLine(pair.DestinationTypeName);
                builder.AppendLine("            {");

                foreach (var assignment in pair.Assignments)
                {
                    builder.Append("                ");
                    builder.Append(EscapeIdentifier(assignment.DestinationPropertyName));
                    builder.Append(" = ");
                    var valueExprInit = assignment.ValueExpression;
                    foreach (var kv in directCallMap)
                        valueExprInit = valueExprInit.Replace(kv.Key, kv.Value);
                    foreach (var kv in directCallMap)
                    {
                        var methodRef = kv.Value.Substring(0, kv.Value.Length - 1);
                        valueExprInit = valueExprInit.Replace("static item => " + methodRef + "(item)", methodRef);
                    }
                    builder.Append(valueExprInit);
                    builder.AppendLine(",");
                }

                builder.AppendLine("            };");
                builder.AppendLine("        }");
            }
            else if (pair.UseConstructorCall)
            {
                // Constructor-call syntax for positional records (no parameterless constructor).
                // Assignments are ordered to match the constructor parameter positions.
                string ResolveCalls(string valueExpression)
                {
                    foreach (var kv in directCallMap)
                        valueExpression = valueExpression.Replace(kv.Key, kv.Value);
                    foreach (var kv in directCallMap)
                    {
                        var methodRef = kv.Value.Substring(0, kv.Value.Length - 1);
                        valueExpression = valueExpression.Replace("static item => " + methodRef + "(item)", methodRef);
                    }

                    return valueExpression;
                }

                builder.Append("            return new ");
                builder.Append(pair.DestinationTypeName);
                builder.Append("(");

                var argumentCount = pair.ConstructorArgumentCount;
                for (var assignIdx = 0; assignIdx < argumentCount; assignIdx++)
                {
                    var assignment = pair.Assignments[assignIdx];
                    builder.AppendLine(assignIdx == 0 ? string.Empty : ",");
                    builder.Append("                ");
                    builder.Append(EscapeIdentifier(assignment.DestinationPropertyName));
                    builder.Append(": ");
                    builder.Append(ResolveCalls(assignment.ValueExpression));
                }

                builder.Append(")");

                if (pair.Assignments.Count > argumentCount)
                {
                    // Properties declared outside the positional parameter list.
                    builder.AppendLine();
                    builder.AppendLine("            {");
                    for (var assignIdx = argumentCount; assignIdx < pair.Assignments.Count; assignIdx++)
                    {
                        var assignment = pair.Assignments[assignIdx];
                        builder.Append("                ");
                        builder.Append(EscapeIdentifier(assignment.DestinationPropertyName));
                        builder.Append(" = ");
                        builder.Append(ResolveCalls(assignment.ValueExpression));
                        builder.AppendLine(",");
                    }

                    builder.Append("            }");
                }

                builder.AppendLine(";");
                builder.AppendLine("        }");
            }
            else
            {
                builder.Append("            var destination = new ");
                builder.Append(pair.DestinationTypeName);
                builder.AppendLine("();");

                foreach (var assignment in pair.Assignments)
                {
                    // Inline List<T>→List<D> loop: eliminates per-element delegate call overhead
                    if (assignment.InlineCollection is { } inline)
                    {
                        var lookupKey = $"MapKnown<{inline.SourceElemFqn}, {inline.DestElemFqn}>(";
                        if (directCallMap.TryGetValue(lookupKey, out var elemMethodWithParen))
                        {
                            var elemMethod = elemMethodWithParen.Substring(0, elemMethodWithParen.Length - 1);
                            var propName = EscapeIdentifier(assignment.DestinationPropertyName);
                            builder.AppendLine("            {");
                            builder.AppendLine("                var __src = " + inline.SourceAccess + ";");
                            builder.AppendLine("                if (__src is null)");
                            builder.AppendLine("                {");
                            builder.AppendLine("                    destination." + propName + " = null!;");
                            builder.AppendLine("                }");
                            builder.AppendLine("                else");
                            builder.AppendLine("                {");
                            builder.AppendLine("                    var __result = new List<" + inline.DestElemFqn + ">(__src.Count);");
                            builder.AppendLine("                    for (var __i = 0; __i < __src.Count; __i++)");
                            builder.AppendLine("                    {");
                            if (inline.ElemCanBeNull)
                            {
                                builder.AppendLine("                        var __elem = __src[__i];");
                                builder.AppendLine("                        __result.Add(__elem is null ? default! : " + elemMethod + "(__elem));");
                            }
                            else
                            {
                                builder.AppendLine("                        __result.Add(" + elemMethod + "(__src[__i]));");
                            }
                            builder.AppendLine("                    }");
                            builder.AppendLine("                    destination." + propName + " = __result;");
                            builder.AppendLine("                }");
                            builder.AppendLine("            }");
                            continue;
                        }
                    }

                    builder.Append("            destination.");
                    builder.Append(EscapeIdentifier(assignment.DestinationPropertyName));
                    builder.Append(" = ");
                    var valueExpr = assignment.ValueExpression;
                    // Replace MapKnown<T,D>( with direct MapPair_N( calls
                    foreach (var kv in directCallMap)
                        valueExpr = valueExpr.Replace(kv.Key, kv.Value);
                    // Simplify "static item => MapPair_N(item)" → "MapPair_N" (method group, no lambda wrapper)
                    foreach (var kv in directCallMap)
                    {
                        var methodRef = kv.Value.Substring(0, kv.Value.Length - 1);
                        valueExpr = valueExpr.Replace("static item => " + methodRef + "(item)", methodRef);
                    }
                    builder.Append(valueExpr);
                    builder.AppendLine(";");
                }

                builder.AppendLine("            return destination;");
                builder.AppendLine("        }");
            }
        }

        // Build direct-call map for projections (ProjectKnown<A,B>( → ProjectPair_N()
        // We'll inline the member-init expressions directly into projection methods
        var projectionDirectCallMap = new Dictionary<string, string>(pairs.Count);
        foreach (var pair in pairs)
        {
            if (pair.ProjectionAssignments is not null)
                projectionDirectCallMap[$"ProjectKnown<{pair.SourceTypeName}, {pair.DestinationTypeName}>("] = "Inline_" + pair.MethodName + "(";
        }

        // Build a map for recursive inlining: "ProjectKnown<A,B>(expr)" → "new B { X = expr.X, ... }"
        // keyed by "ProjectKnown<A,B>("
        var projInlineBuilders = new Dictionary<string, (string DestTypeName, IReadOnlyList<ProjectionAssignment> Assignments)>();
        foreach (var pair in pairs)
        {
            if (pair.ProjectionAssignments is not null)
                projInlineBuilders[$"ProjectKnown<{pair.SourceTypeName}, {pair.DestinationTypeName}>("] = (pair.DestinationTypeName, pair.ProjectionAssignments);
        }

        // Emit ProjectionCache_<N> lazy classes + ProjectPair_N projection methods
        foreach (var pair in pairs)
        {
            if (pair.ProjectionAssignments is null)
                continue;

            // Projection cache (lazy static readonly)
            builder.AppendLine();
            builder.Append("        private static class ProjectionCache_");
            builder.AppendLine(pair.MethodName);
            builder.AppendLine("        {");
            builder.Append("            public static readonly global::System.Linq.Expressions.Expression<global::System.Func<");
            builder.Append(pair.SourceTypeName);
            builder.Append(", ");
            builder.Append(pair.DestinationTypeName);
            builder.AppendLine(">> Expr = Build();");
            builder.AppendLine();
            builder.Append("            private static global::System.Linq.Expressions.Expression<global::System.Func<");
            builder.Append(pair.SourceTypeName);
            builder.Append(", ");
            builder.Append(pair.DestinationTypeName);
            builder.AppendLine(">> Build()");
            builder.AppendLine("            {");
            builder.Append("                return static source => new ");
            builder.Append(pair.DestinationTypeName);
            builder.AppendLine();
            builder.AppendLine("                {");

            foreach (var proj in pair.ProjectionAssignments)
            {
                var projExpr = BuildInlinedProjectionExpression(proj.ValueExpression, projInlineBuilders, ImmutableHashSet<string>.Empty);
                builder.Append("                    ");
                builder.Append(EscapeIdentifier(proj.DestinationPropertyName));
                builder.Append(" = ");
                builder.Append(projExpr);
                builder.AppendLine(",");
            }

            builder.AppendLine("                };");
            builder.AppendLine("            }");
            builder.AppendLine("        }");
        }

        builder.AppendLine("    }");
        builder.AppendLine("}");

        return builder.ToString();
    }

    /// <summary>
    /// Recursively inlines <c>ProjectKnown&lt;A,B&gt;(x)</c> calls in a projection expression
    /// with <c>new B { Prop = x.Prop, ... }</c> member-init syntax safe for expression trees.
    /// </summary>
    /// <remarks>
    /// Expression trees cannot be recursive, so self-referencing / mutually-referencing types are expanded
    /// a finite number of times: <paramref name="expansionChain"/> holds the pairs currently being inlined, and a
    /// member whose value would re-enter one of them is emitted as <c>default(T)</c>. The effect is that a
    /// recursive navigation (e.g. <c>Category.Parent</c>) is projected exactly one level deep.
    /// </remarks>
    private static string BuildInlinedProjectionExpression(
        string expression,
        Dictionary<string, (string DestTypeName, IReadOnlyList<ProjectionAssignment> Assignments)> builders,
        ImmutableHashSet<string> expansionChain)
    {
        var result = expression;
        foreach (var kv in builders)
        {
            var placeholder = kv.Key; // "ProjectKnown<A,B>("
            var destTypeName = kv.Value.DestTypeName;
            var assignments = kv.Value.Assignments;

            var idx = result.IndexOf(placeholder, StringComparison.Ordinal);
            while (idx >= 0)
            {
                // Find matching closing paren for the argument
                var argStart = idx + placeholder.Length;
                var argEnd = FindMatchingParen(result, argStart - 1);
                if (argEnd < 0)
                    break;

                var argExpr = result.Substring(argStart, argEnd - argStart);
                var nestedChain = expansionChain.Add(placeholder);

                // Build inline member-init: new DestType { P = argExpr.P, ... }
                // (the null check on argExpr is already part of the enclosing expression).
                var memberInits = new StringBuilder();
                memberInits.Append("new ");
                memberInits.Append(destTypeName);
                memberInits.Append(" { ");
                for (var ai = 0; ai < assignments.Count; ai++)
                {
                    var a = assignments[ai];
                    string nestedExpr;
                    if (nestedChain.Any(p => a.ValueExpression.IndexOf(p, StringComparison.Ordinal) >= 0))
                    {
                        // Re-entering a pair that is already being expanded: truncate the recursion.
                        nestedExpr = "default(" + a.DestinationTypeName + ")!";
                    }
                    else
                    {
                        // Remap the "source." receiver of the nested projection to the actual arg expression.
                        // Word boundary so identifiers such as "DataSource." are left untouched.
                        nestedExpr = SourceReceiverRegex.Replace(a.ValueExpression, _ => argExpr + ".");
                        nestedExpr = BuildInlinedProjectionExpression(nestedExpr, builders, nestedChain);
                    }

                    memberInits.Append(EscapeIdentifier(a.DestinationPropertyName));
                    memberInits.Append(" = ");
                    memberInits.Append(nestedExpr);
                    if (ai < assignments.Count - 1) memberInits.Append(", ");
                }
                memberInits.Append(" }");

                // Wrap with null check if arg can be null (heuristic: if original expression had null check)
                var inlined = memberInits.ToString();

                result = result.Substring(0, idx) + inlined + result.Substring(argEnd + 1);
                idx = result.IndexOf(placeholder, idx + inlined.Length, StringComparison.Ordinal);
            }
        }

        return result;
    }

    private static int FindMatchingParen(string text, int openParenIndex)
    {
        var depth = 0;
        for (var i = openParenIndex; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')')
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private static string EscapeIdentifier(string identifier)
    {
        return SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None
            ? "@" + identifier
            : identifier;
    }

    private readonly struct MapInvocationInfo
    {
        public MapInvocationInfo(ITypeSymbol sourceType, ITypeSymbol destinationType, Location invocationLocation, bool bothWays = false, ImmutableArray<ForMemberInfo> forMembers = default)
        {
            SourceType = sourceType;
            DestinationType = destinationType;
            InvocationLocation = invocationLocation;
            BothWays = bothWays;
            ForMembers = forMembers.IsDefault ? ImmutableArray<ForMemberInfo>.Empty : forMembers;
        }

        public ITypeSymbol SourceType { get; }

        public ITypeSymbol DestinationType { get; }

        public Location InvocationLocation { get; }

        public bool BothWays { get; }

        public ImmutableArray<ForMemberInfo> ForMembers { get; }
    }

    private readonly struct TypePair
    {
        public TypePair(ITypeSymbol source, ITypeSymbol destination)
        {
            Source = source;
            Destination = destination;
        }

        public ITypeSymbol Source { get; }

        public ITypeSymbol Destination { get; }
    }

    private sealed class TypePairComparer : IEqualityComparer<TypePair>
    {
        public static readonly TypePairComparer Instance = new();

        public bool Equals(TypePair x, TypePair y)
        {
            return SymbolEqualityComparer.Default.Equals(x.Source, y.Source)
                && SymbolEqualityComparer.Default.Equals(x.Destination, y.Destination);
        }

        public int GetHashCode(TypePair obj)
        {
            unchecked
            {
                var hash = 17;
                hash = (hash * 31) + SymbolEqualityComparer.Default.GetHashCode(obj.Source);
                hash = (hash * 31) + SymbolEqualityComparer.Default.GetHashCode(obj.Destination);
                return hash;
            }
        }
    }

    private sealed class MapPairContext
    {
        private List<ForMemberInfo>? _forMembers;

        public MapPairContext(ITypeSymbol sourceType, ITypeSymbol destinationType, Location invocationLocation, ImmutableArray<ForMemberInfo> forMembers = default)
        {
            SourceType = sourceType;
            DestinationType = destinationType;
            InvocationLocation = invocationLocation;
            if (!forMembers.IsDefaultOrEmpty)
                _forMembers = new List<ForMemberInfo>(forMembers);
        }

        public ITypeSymbol SourceType { get; }

        public ITypeSymbol DestinationType { get; }

        public Location InvocationLocation { get; }

        public ImmutableArray<ForMemberInfo> ForMembers =>
            _forMembers is null ? ImmutableArray<ForMemberInfo>.Empty : _forMembers.ToImmutableArray();

        /// <summary>
        /// Merges ForMember overrides from a later-discovered invocation (e.g. a profile CreateMap call
        /// found after the pair was already registered by a Mapper.Map/MapMany call).
        /// Existing entries for a given destination property name are not overwritten.
        /// </summary>
        internal void MergeForMembers(ImmutableArray<ForMemberInfo> additional)
        {
            if (additional.IsDefaultOrEmpty)
                return;

            _forMembers ??= new List<ForMemberInfo>();
            foreach (var fm in additional)
            {
                if (!_forMembers.Exists(x => string.Equals(x.DestinationPropertyName, fm.DestinationPropertyName, System.StringComparison.Ordinal)))
                    _forMembers.Add(fm);
            }
        }
    }

    private sealed class GeneratedPair
    {
        public GeneratedPair(string key, string sourceTypeName, string destinationTypeName, IReadOnlyList<PropertyAssignment> assignments, bool useObjectInitializer = false, bool useConstructorCall = false)
        {
            Key = key;
            SourceTypeName = sourceTypeName;
            DestinationTypeName = destinationTypeName;
            Assignments = assignments;
            ProjectionAssignments = null;
            MethodName = string.Empty;
            UseObjectInitializer = useObjectInitializer;
            UseConstructorCall = useConstructorCall;
        }

        public string Key { get; }

        public string SourceTypeName { get; }

        public string DestinationTypeName { get; }

        public IReadOnlyList<PropertyAssignment> Assignments { get; }

        /// <summary>True when any mapped destination property uses an init-only setter. The generated mapper method will use object-initializer syntax instead of post-construction assignment.</summary>
        public bool UseObjectInitializer { get; }

        /// <summary>True when the destination is a positional record (no parameterless constructor). The generated method uses named constructor arguments.</summary>
        public bool UseConstructorCall { get; }

        /// <summary>
        /// With <see cref="UseConstructorCall"/>: the first N assignments are constructor arguments, the rest go in an
        /// object initializer after the constructor call.
        /// </summary>
        public int ConstructorArgumentCount { get; set; }

        /// <summary>
        /// True when this pair can reach itself through nested mappings (e.g. <c>Node.Parent : Node</c>); its
        /// generated mapper is wrapped in a depth guard so a cyclic object graph throws instead of overflowing the stack.
        /// </summary>
        public bool IsRecursive { get; set; }

        /// <summary>Projection assignments (excludes converter properties). Null means projection not generated.</summary>
        public IReadOnlyList<ProjectionAssignment>? ProjectionAssignments { get; set; }

        public string MethodName { get; set; }
    }

    private readonly struct IndexedProperty
    {
        public IndexedProperty(IPropertySymbol property, INamedTypeSymbol? converterType)
        {
            Property = property;
            ConverterType = converterType;
        }

        public IPropertySymbol Property { get; }

        public INamedTypeSymbol? ConverterType { get; }
    }

    private readonly struct PropertyAssignment
    {
        public PropertyAssignment(
            string destinationPropertyName,
            string valueExpression,
            bool isInitOnly = false,
            bool excludeFromProjection = false,
            string? projectionExpression = null)
        {
            DestinationPropertyName = destinationPropertyName;
            ValueExpression = valueExpression;
            InlineCollection = null;
            IsInitOnly = isInitOnly;
            ExcludeFromProjection = excludeFromProjection;
            ProjectionExpression = projectionExpression;
        }

        public PropertyAssignment(string destinationPropertyName, string valueExpression, InlineCollectionData inlineCollection, bool isInitOnly = false)
        {
            DestinationPropertyName = destinationPropertyName;
            ValueExpression = valueExpression;
            InlineCollection = inlineCollection;
            IsInitOnly = isInitOnly;
            ExcludeFromProjection = false;
            ProjectionExpression = null;
        }

        public string DestinationPropertyName { get; }

        public string ValueExpression { get; }

        public InlineCollectionData? InlineCollection { get; }

        public bool IsInitOnly { get; }

        /// <summary>True for assignments that cannot be part of an expression tree (e.g. <c>ForMember</c> resolvers).</summary>
        public bool ExcludeFromProjection { get; }

        /// <summary>
        /// Expression to use in IQueryable projections instead of <see cref="ValueExpression"/>, when the two differ
        /// (e.g. dot-paths: null-conditional access in mappers, plain member access in expression trees).
        /// </summary>
        public string? ProjectionExpression { get; }
    }

    private sealed class InlineCollectionData
    {
        public InlineCollectionData(string sourceAccess, string sourceElemFqn, string destElemFqn, bool elemCanBeNull)
        {
            SourceAccess = sourceAccess;
            SourceElemFqn = sourceElemFqn;
            DestElemFqn = destElemFqn;
            ElemCanBeNull = elemCanBeNull;
        }

        public string SourceAccess { get; }
        public string SourceElemFqn { get; }
        public string DestElemFqn { get; }
        public bool ElemCanBeNull { get; }
    }

    /// <summary>A single member binding inside a projection expression (no converter support).</summary>
    private readonly struct ProjectionAssignment
    {
        public ProjectionAssignment(string destinationPropertyName, string valueExpression, string destinationTypeName)
        {
            DestinationPropertyName = destinationPropertyName;
            ValueExpression = valueExpression;
            DestinationTypeName = destinationTypeName;
        }

        public string DestinationPropertyName { get; }

        /// <summary>Fully-qualified type of the destination member; used to emit <c>default(T)</c> when recursion is truncated.</summary>
        public string DestinationTypeName { get; }

        /// <summary>Expression using "source." prefix, safe for expression trees (no delegate calls).</summary>
        public string ValueExpression { get; }
    }
}
