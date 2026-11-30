using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace MappShark.Generator;

// ForMember support: extracts `CreateMap<S, D>().ForMember(d => d.X, s => <expr>)` chains from profiles
// and turns the resolver lambda into an expression that compiles inside the generated resolver class.
public sealed partial class IndexedMapSourceGenerator
{
    private static readonly DiagnosticDescriptor ForMemberNotSupportedDescriptor = new(
        id: "MSP020",
        title: "ForMember cannot be generated",
        messageFormat: "ForMember for '{0}' cannot be generated: {1}",
        category: "MappShark",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "ForMember resolvers are emitted into the generated mapper, so they may only use the source parameter, types and accessible static members. Captured variables, instance members of the profile and private members cannot be reproduced there.");

    private const string MapConfigurationMetadataName = "IMapConfiguration`2";

    /// <summary>A custom ForMember override declared in a <c>MappSharkProfile</c> constructor.</summary>
    private readonly struct ForMemberInfo
    {
        public ForMemberInfo(string destinationPropertyName, string? sourceExpression, string? error, Location location)
        {
            DestinationPropertyName = destinationPropertyName;
            SourceExpression = sourceExpression;
            Error = error;
            Location = location;
        }

        /// <summary>Name of the destination property this override maps into.</summary>
        public string DestinationPropertyName { get; }

        /// <summary>
        /// Resolver body rewritten for the generated code: the lambda parameter renamed to <c>source</c>, types,
        /// namespaces and static members fully qualified, extension methods invoked in static form.
        /// Null when <see cref="Error"/> is set.
        /// </summary>
        public string? SourceExpression { get; }

        /// <summary>Why the override cannot be generated (reported as MSP020), or null.</summary>
        public string? Error { get; }

        public Location Location { get; }
    }

    /// <summary>
    /// Walks up the parent chain of a <c>CreateMap&lt;TSource, TDest&gt;()</c> invocation
    /// and collects any chained <c>.ForMember(...)</c> calls.
    /// </summary>
    private static ImmutableArray<ForMemberInfo> CollectForMemberChain(
        InvocationExpressionSyntax createMapInvocation,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var builder = ImmutableArray.CreateBuilder<ForMemberInfo>();

        SyntaxNode? current = createMapInvocation.Parent;
        while (current is MemberAccessExpressionSyntax memberAccess
            && memberAccess.Name.Identifier.ValueText == "ForMember"
            && memberAccess.Parent is InvocationExpressionSyntax forMemberInvocation
            && forMemberInvocation.ArgumentList.Arguments.Count == 2)
        {
            builder.Add(ExtractForMemberInfo(forMemberInvocation, semanticModel, cancellationToken));
            current = forMemberInvocation.Parent;
        }

        return builder.ToImmutable();
    }

    private static ForMemberInfo ExtractForMemberInfo(
        InvocationExpressionSyntax forMemberInvocation,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        var location = forMemberInvocation.GetLocation();
        var args = forMemberInvocation.ArgumentList.Arguments;

        var destinationName = GetForMemberDestinationName(args[0].Expression);
        if (destinationName is null)
        {
            return new ForMemberInfo("?", null,
                "the destination selector must be a property access lambda such as 'dest => dest.Property'", location);
        }

        if (!TryGetSingleParameterLambda(args[1].Expression, out var resolverLambda, out var parameterSyntax))
        {
            return new ForMemberInfo(destinationName, null,
                "the resolver must be a lambda expression such as 'src => src.Property' (method groups and delegate variables are not supported)", location);
        }

        var body = resolverLambda.ExpressionBody
            ?? (resolverLambda.Block is { Statements.Count: 1 } block && block.Statements[0] is ReturnStatementSyntax { Expression: { } returned }
                ? returned
                : null);

        if (body is null)
        {
            return new ForMemberInfo(destinationName, null,
                "the resolver must be an expression-bodied lambda or a block containing a single return statement", location);
        }

        if (semanticModel.GetDeclaredSymbol(parameterSyntax, cancellationToken) is not { } parameter)
        {
            return new ForMemberInfo(destinationName, null, "the resolver parameter could not be resolved", location);
        }

        if (DeclaresIdentifier(body, GeneratedSourceParameterName))
        {
            return new ForMemberInfo(destinationName, null,
                $"the resolver declares an identifier named '{GeneratedSourceParameterName}', which conflicts with the generated mapper parameter; rename it", location);
        }

        var rewriter = new ForMemberExpressionRewriter(semanticModel, parameter, resolverLambda.Span, cancellationToken);
        var rewritten = rewriter.Visit(body);
        if (rewriter.Error is { } error)
        {
            return new ForMemberInfo(destinationName, null, error, location);
        }

        return new ForMemberInfo(destinationName, "(" + rewritten.ToFullString().Trim() + ")", null, location);
    }

    private const string GeneratedSourceParameterName = "source";

    private static string? GetForMemberDestinationName(ExpressionSyntax selector)
    {
        if (!TryGetSingleParameterLambda(selector, out var lambda, out var parameter))
            return null;

        return lambda.ExpressionBody is MemberAccessExpressionSyntax
        {
            Expression: IdentifierNameSyntax receiver,
            Name: IdentifierNameSyntax name,
        } && receiver.Identifier.ValueText == parameter.Identifier.ValueText
            ? name.Identifier.ValueText
            : null;
    }

    private static bool TryGetSingleParameterLambda(
        ExpressionSyntax expression,
        out LambdaExpressionSyntax lambda,
        out ParameterSyntax parameter)
    {
        switch (expression)
        {
            case SimpleLambdaExpressionSyntax simple:
                lambda = simple;
                parameter = simple.Parameter;
                return true;
            case ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 1 } parenthesized:
                lambda = parenthesized;
                parameter = parenthesized.ParameterList.Parameters[0];
                return true;
            default:
                lambda = null!;
                parameter = null!;
                return false;
        }
    }

    private static bool DeclaresIdentifier(SyntaxNode body, string name)
        => body.DescendantNodesAndSelf().Any(node => node switch
        {
            ParameterSyntax p => p.Identifier.ValueText == name,
            SingleVariableDesignationSyntax d => d.Identifier.ValueText == name,
            VariableDeclaratorSyntax v => v.Identifier.ValueText == name,
            QueryClauseSyntax q => q switch
            {
                FromClauseSyntax f => f.Identifier.ValueText == name,
                LetClauseSyntax l => l.Identifier.ValueText == name,
                JoinClauseSyntax j => j.Identifier.ValueText == name,
                _ => false,
            },
            QueryContinuationSyntax c => c.Identifier.ValueText == name,
            _ => false,
        });

    // ─── Detection of ForMember calls that are not chained to CreateMap ────────────────────────

    private static bool IsCandidateForMemberInvocation(SyntaxNode node)
        => node is InvocationExpressionSyntax
        {
            Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ForMember" },
            ArgumentList.Arguments.Count: 2,
        };

    /// <summary>
    /// Returns a diagnostic for <c>IMapConfiguration.ForMember</c> calls whose receiver is not a
    /// <c>CreateMap&lt;,&gt;()</c> chain (e.g. <c>var map = CreateMap&lt;A, B&gt;(); map.ForMember(...)</c>).
    /// The generator only sees chained calls, so these would otherwise be silently missing from generated mappers.
    /// </summary>
    private static Diagnostic? GetUnchainedForMemberDiagnostic(GeneratorSyntaxContext syntaxContext, CancellationToken cancellationToken)
    {
        var invocation = (InvocationExpressionSyntax)syntaxContext.Node;
        if (syntaxContext.SemanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method
            || method.ContainingType is not { } containingType
            || containingType.OriginalDefinition.MetadataName != MapConfigurationMetadataName
            || containingType.ContainingNamespace?.ToDisplayString() != "MappShark")
        {
            return null;
        }

        var receiver = ((MemberAccessExpressionSyntax)invocation.Expression).Expression;
        while (receiver is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "ForMember" } inner })
        {
            receiver = inner.Expression;
        }

        var isChainedToCreateMap = receiver is InvocationExpressionSyntax
        {
            Expression: GenericNameSyntax { Identifier.ValueText: "CreateMap" }
                or MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.ValueText: "CreateMap" } }
        };

        if (isChainedToCreateMap)
            return null;

        return Diagnostic.Create(
            ForMemberNotSupportedDescriptor,
            invocation.GetLocation(),
            GetForMemberDestinationName(invocation.ArgumentList.Arguments[0].Expression) ?? "?",
            "ForMember must be chained directly to CreateMap<TSource, TDestination>() inside a MappSharkProfile constructor");
    }

    // ─── Resolver rewriting ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Rewrites a resolver body so it compiles inside <c>MappShark.Generated.IndexedMapResolver</c>,
    /// which only imports System, System.Collections.Generic and System.Linq.
    /// </summary>
    private sealed class ForMemberExpressionRewriter : CSharpSyntaxRewriter
    {
        // Namespaces imported by the generated file: extension methods from these resolve without rewriting.
        private static readonly HashSet<string> GeneratedFileNamespaces = new(StringComparer.Ordinal)
        {
            "System", "System.Collections.Generic", "System.Linq", "System.Linq.Expressions", "System.Runtime.CompilerServices",
        };

        private readonly SemanticModel _model;
        private readonly IParameterSymbol _parameter;
        private readonly TextSpan _lambdaSpan;
        private readonly CancellationToken _cancellationToken;

        public ForMemberExpressionRewriter(SemanticModel model, IParameterSymbol parameter, TextSpan lambdaSpan, CancellationToken cancellationToken)
        {
            _model = model;
            _parameter = parameter;
            _lambdaSpan = lambdaSpan;
            _cancellationToken = cancellationToken;
        }

        /// <summary>First reason the resolver cannot be generated, or null.</summary>
        public string? Error { get; private set; }

        private void Fail(string reason) => Error ??= reason;

        public override SyntaxNode? VisitThisExpression(ThisExpressionSyntax node)
        {
            Fail("it references 'this'; only the source parameter, types and accessible static members can be used");
            return node;
        }

        public override SyntaxNode? VisitBaseExpression(BaseExpressionSyntax node)
        {
            Fail("it references 'base'; only the source parameter, types and accessible static members can be used");
            return node;
        }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
            => IsMemberNamePosition(node) ? node : Rewrite(node, node);

        public override SyntaxNode? VisitGenericName(GenericNameSyntax node)
        {
            var visited = (GenericNameSyntax)base.VisitGenericName(node)!;
            return IsMemberNamePosition(node) ? visited : Rewrite(node, visited);
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var method = _model.GetSymbolInfo(node, _cancellationToken).Symbol as IMethodSymbol;
            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;

            if (method is not { MethodKind: MethodKind.ReducedExtension })
                return visited;

            var extensionType = (method.ReducedFrom ?? method).ContainingType;

            if (visited.Expression is MemberAccessExpressionSyntax memberAccess)
            {
                if (!IsAccessible(extensionType))
                {
                    Fail($"the extension method '{extensionType.ToDisplayString()}.{method.Name}' is not accessible from generated code");
                    return visited;
                }

                // receiver.Ext(args)  →  global::Ns.Extensions.Ext(receiver, args)
                var target = SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    SyntaxFactory.ParseTypeName(extensionType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                    memberAccess.Name.WithoutTrivia());
                var arguments = visited.ArgumentList.Arguments.Insert(0, SyntaxFactory.Argument(memberAccess.Expression.WithoutTrivia()));
                return visited
                    .WithExpression(target.WithTriviaFrom(memberAccess))
                    .WithArgumentList(visited.ArgumentList.WithArguments(arguments));
            }

            if (visited.Expression is MemberBindingExpressionSyntax
                && !GeneratedFileNamespaces.Contains(extensionType.ContainingNamespace.ToDisplayString()))
            {
                Fail($"the extension method '{method.Name}' is invoked with '?.'; use an explicit null check (e.g. 'x == null ? null : x.{method.Name}()')");
            }

            return visited;
        }

        private SyntaxNode Rewrite(SimpleNameSyntax original, SimpleNameSyntax visited)
        {
            var symbolInfo = _model.GetSymbolInfo(original, _cancellationToken);
            var symbol = symbolInfo.Symbol ?? symbolInfo.CandidateSymbols.FirstOrDefault();

            switch (symbol)
            {
                case null:
                    return visited;

                case IParameterSymbol parameter when SymbolEqualityComparer.Default.Equals(parameter, _parameter):
                    return SyntaxFactory.IdentifierName(GeneratedSourceParameterName).WithTriviaFrom(original);

                case IParameterSymbol or ILocalSymbol or IRangeVariableSymbol when IsDeclaredInsideLambda(symbol):
                    return visited;

                case IParameterSymbol or ILocalSymbol:
                    Fail($"it captures '{symbol.Name}'; only the source parameter, types and accessible static members can be used");
                    return visited;

                case INamespaceSymbol ns:
                    return SyntaxFactory.ParseName("global::" + ns.ToDisplayString()).WithTriviaFrom(original);

                case ITypeParameterSymbol:
                    Fail($"it uses the type parameter '{symbol.Name}'");
                    return visited;

                case ITypeSymbol type:
                    if (type is INamedTypeSymbol { IsUnboundGenericType: true })
                        return visited;
                    if (!IsAccessible(type))
                    {
                        Fail($"the type '{type.ToDisplayString()}' is not accessible from generated code (it is private or protected)");
                        return visited;
                    }

                    return SyntaxFactory.ParseTypeName(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).WithTriviaFrom(original);

                case IMethodSymbol { MethodKind: MethodKind.LocalFunction }:
                    Fail($"it calls the local function '{symbol.Name}'");
                    return visited;

                case IFieldSymbol or IPropertySymbol or IMethodSymbol or IEventSymbol:
                    if (!symbol.IsStatic)
                    {
                        Fail($"it references the instance member '{symbol.ContainingType.ToDisplayString()}.{symbol.Name}'; only the source parameter, types and accessible static members can be used");
                        return visited;
                    }

                    if (!IsAccessible(symbol))
                    {
                        Fail($"'{symbol.ContainingType.ToDisplayString()}.{symbol.Name}' is not accessible from generated code (it is private or protected)");
                        return visited;
                    }

                    // Unqualified static member (e.g. a constant or helper of the profile, or `using static`).
                    return SyntaxFactory.MemberAccessExpression(
                            SyntaxKind.SimpleMemberAccessExpression,
                            SyntaxFactory.ParseTypeName(symbol.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)),
                            visited.WithoutTrivia())
                        .WithTriviaFrom(original);

                default:
                    return visited;
            }
        }

        private bool IsDeclaredInsideLambda(ISymbol symbol)
            => symbol.DeclaringSyntaxReferences.Any(reference =>
                reference.SyntaxTree == _model.SyntaxTree && _lambdaSpan.Contains(reference.Span));

        private bool IsAccessible(ISymbol symbol)
        {
            var compilation = _model.Compilation;
            if (!compilation.IsSymbolAccessibleWithin(symbol, compilation.Assembly))
                return false;

            return symbol is not INamedTypeSymbol { IsGenericType: true } generic
                || generic.TypeArguments.All(argument => argument is ITypeParameterSymbol || IsAccessible(argument));
        }

        /// <summary>
        /// True when the name is not resolved on its own: the right side of a member access or qualified name,
        /// a conditional-access member, a named argument, an anonymous-type member or an object-initializer target.
        /// </summary>
        private static bool IsMemberNamePosition(SimpleNameSyntax node) => node.Parent switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name == node,
            MemberBindingExpressionSyntax => true,
            QualifiedNameSyntax qualified => qualified.Right == node,
            AliasQualifiedNameSyntax alias => alias.Name == node,
            NameColonSyntax or NameEqualsSyntax => true,
            AssignmentExpressionSyntax assignment => assignment.Left == node && assignment.Parent is InitializerExpressionSyntax,
            _ => false,
        };
    }
}
