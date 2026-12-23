using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Soenneker.Quark.Gen.Validation.BuildTasks;

/// <summary>Adds statically resolved model fields to SDK-generated Quark input bindings.</summary>
public sealed class RazorBindingRewriter : CSharpSyntaxRewriter
{
    private const string FieldType = "global::Microsoft.AspNetCore.Components.Forms.FieldIdentifier";
    private readonly SemanticModel _model;
    private readonly Dictionary<INamedTypeSymbol, bool> _inputs = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IMethodSymbol, int[]> _helpers = new(SymbolEqualityComparer.Default);

    private static bool IsValueCallback(string? name) => name is "ValueChanged" or "CheckedChanged" or "SelectedValueChanged" or
        "DateChanged" or "DateOnlyChanged" or "SelectedDateChanged" or "SelectedDateTimeChanged" or
        "SliderValueChanged" or "ValuesChanged" or "TextChanged";

    private RazorBindingRewriter(SemanticModel model)
    {
        _model = model;
        foreach (var method in model.SyntaxTree.GetRoot().DescendantNodes(static node => node is not (BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or FieldDeclarationSyntax)).OfType<MethodDeclarationSyntax>())
            if (method.Parent is ClassDeclarationSyntax { Identifier.ValueText: "TypeInference" } &&
                method.Body?.Statements.OfType<ExpressionStatementSyntax>().Any(s => IsInputOpen(s.Expression)) == true &&
                model.GetDeclaredSymbol(method) is { } symbol)
            {
                var attributes = method.Body!.Statements.OfType<ExpressionStatementSyntax>()
                    .Select(s => s.Expression).OfType<InvocationExpressionSyntax>()
                    .Where(c => c.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "AddComponentParameter" or "AddAttribute" } && c.ArgumentList.Arguments.Count >= 3).ToArray();
                if (attributes.Any(a => AttributeName(a.ArgumentList.Arguments[1].Expression) == "ValidationField")) continue;
                _helpers.Add(symbol, attributes.Where(a => IsValueCallback(AttributeName(a.ArgumentList.Arguments[1].Expression)))
                    .SelectMany(a => a.ArgumentList.Arguments[2].Expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                    .Select(n => model.GetSymbolInfo(n).Symbol).OfType<IParameterSymbol>().Select(p => p.Ordinal).Distinct().ToArray());
            }
    }

    /// <summary>Rewrites one generated Razor tree using the complete consumer compilation.</summary>
    public static SyntaxTree Rewrite(CSharpCompilation compilation, SyntaxTree tree)
    {
        // Only inferred callbacks and Razor's generic component helpers can produce edits.
        string source = tree.GetText().ToString();
        if (!source.Contains("CreateInferredEventCallback", StringComparison.Ordinal) &&
            !source.Contains("TypeInference", StringComparison.Ordinal) &&
            !source.Contains("\\u", StringComparison.Ordinal) && !source.Contains("\\U", StringComparison.Ordinal))
            return tree;

        var rewriter = new RazorBindingRewriter(compilation.GetSemanticModel(tree));
        return tree.WithRootAndOptions(rewriter.Visit(tree.GetRoot())!, tree.Options);
    }

    private bool IsInputOpen(ExpressionSyntax expression)
    {
        if (expression is not InvocationExpressionSyntax
            { Expression: MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.ValueText: "OpenComponent" } name } })
            return false;
        if (_model.GetTypeInfo(name.TypeArgumentList.Arguments[0]).Type is not INamedTypeSymbol type) return false;
        if (_inputs.TryGetValue(type, out bool input)) return input;
        return _inputs[type] = type.AllInterfaces.Any(static i => i.Name == "IValidationFieldBinding" &&
            i.ToDisplayString() == "Soenneker.Quark.IValidationFieldBinding");
    }

    private ExpressionSyntax? BoundField(SyntaxNode node)
    {
        if (node is InvocationExpressionSyntax attribute && attribute.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "AddComponentParameter" or "AddAttribute" } &&
            (attribute.ArgumentList.Arguments.Count < 3 || !IsValueCallback(AttributeName(attribute.ArgumentList.Arguments[1].Expression)))) return null;
        InvocationExpressionSyntax? binding = null;
        foreach (SyntaxNode child in node.DescendantNodesAndSelf())
        {
            if (child is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax
                { Name.Identifier.ValueText: "CreateInferredEventCallback" } } call) continue;
            if (binding is not null)
                throw new InvalidOperationException("QV004: Multiple bindings on one Quark input require an explicit ValidationField.");
            binding = call;
        }
        if (binding is null) return null;
        ExpressionSyntax value = binding.ArgumentList.Arguments[^1].Expression;
        while (value is ParenthesizedExpressionSyntax parentheses) value = parentheses.Expression;
        ISymbol? symbol = _model.GetSymbolInfo(value).Symbol;
        if (symbol is not (IPropertySymbol or IFieldSymbol) || symbol.IsStatic)
            throw new InvalidOperationException("QV003: Cannot infer a Quark validation field for '" + value.WithoutTrivia() +
                "' at " + value.GetLocation().GetMappedLineSpan() + " (" + (symbol?.Kind.ToString() ?? _model.GetSymbolInfo(value).CandidateReason.ToString()) + "). Supply ValidationField explicitly for this binding.");
        ExpressionSyntax receiver = value is MemberAccessExpressionSyntax member ? member.Expression : SyntaxFactory.ThisExpression();
        // Preserve the actual owner of nested properties and collection-item properties.
        return SyntaxFactory.ParseExpression("new " + FieldType + "(" + receiver.WithoutTrivia() + ", " +
            SymbolDisplay.FormatLiteral(symbol.Name, true) + ")");
    }

    public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        if (_helpers.Count == 0) return base.VisitInvocationExpression(node);
        var symbol = _model.GetSymbolInfo(node).Symbol as IMethodSymbol;
        ExpressionSyntax? field = null;
        if (symbol is not null && _helpers.TryGetValue(symbol.OriginalDefinition, out var positions))
        {
            foreach (int position in positions)
            {
                if (BoundField(node.ArgumentList.Arguments[position].Expression) is not { } candidate) continue;
                if (field is not null) throw new InvalidOperationException("QV004: Multiple value bindings on one Quark input require an explicit ValidationField.");
                field = candidate;
            }
        }
        var rewritten = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
        return field is null ? rewritten : rewritten.AddArgumentListArguments(SyntaxFactory.Argument(field));
    }

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        var rewritten = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;
        if (_helpers.Count == 0 || _model.GetDeclaredSymbol(node) is not { } symbol || !_helpers.ContainsKey(symbol)) return rewritten;
        return rewritten.AddParameterListParameters(SyntaxFactory.Parameter(SyntaxFactory.Identifier("__quarkValidationField"))
            .WithType(SyntaxFactory.ParseTypeName(FieldType + "?"))
            .WithDefault(SyntaxFactory.EqualsValueClause(SyntaxFactory.LiteralExpression(SyntaxKind.NullLiteralExpression))));
    }

    public override SyntaxNode? VisitBlock(BlockSyntax node)
    {
        var rewritten = (BlockSyntax)base.VisitBlock(node)!;
        List<StatementSyntax>? statements = null;
        Stack<(string Builder, List<InvocationExpressionSyntax>? Attributes)>? stack = null;
        bool helper = _helpers.Count != 0 && node.Parent is MethodDeclarationSyntax method &&
            _model.GetDeclaredSymbol(method) is { } symbol && _helpers.ContainsKey(symbol);
        for (int i = 0; i < node.Statements.Count; i++)
        {
            if (node.Statements[i] is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax call } &&
                call.Expression is MemberAccessExpressionSyntax access)
            {
                string name = access.Name.Identifier.ValueText;
                if (name == "OpenComponent")
                {
                    stack ??= new();
                    stack.Push((BuilderName(access.Expression), IsInputOpen(call) ? [] : null));
                }
                else if (name is "AddComponentParameter" or "AddAttribute" or "CloseComponent" &&
                         stack is not null && stack.TryPeek(out var current) && current.Builder == BuilderName(access.Expression))
                {
                    if (name != "CloseComponent") current.Attributes?.Add(call);
                    else
                    {
                        stack.Pop();
                        if (current.Attributes is { } attributes && !attributes.Exists(static a =>
                                a.ArgumentList.Arguments.Count > 1 && AttributeName(a.ArgumentList.Arguments[1].Expression) == "ValidationField"))
                        {
                            string? field = helper ? "__quarkValidationField" : FindField(attributes)?.ToString();
                            if (field is not null)
                            {
                                if (statements is null)
                                {
                                    statements = new List<StatementSyntax>(rewritten.Statements.Count + 1);
                                    for (int j = 0; j < i; j++) statements.Add(rewritten.Statements[j]);
                                }
                                string statement = current.Builder + ".AddComponentParameter(int.MaxValue, \"ValidationField\", " + field + ");";
                                if (helper) statement = "if (__quarkValidationField.HasValue) " + statement;
                                statements.Add(SyntaxFactory.ParseStatement(statement).WithLeadingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed)
                                    .WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed));
                            }
                        }
                    }
                }
            }
            statements?.Add(rewritten.Statements[i]);
        }
        return statements is null ? rewritten : rewritten.WithStatements(SyntaxFactory.List(statements));
    }

    private static string BuilderName(ExpressionSyntax expression) =>
        expression is IdentifierNameSyntax identifier ? identifier.Identifier.Text : expression.ToString();

    private ExpressionSyntax? FindField(List<InvocationExpressionSyntax> attributes)
    {
        ExpressionSyntax? field = null;
        foreach (InvocationExpressionSyntax attribute in attributes)
        {
            if (BoundField(attribute) is not { } candidate) continue;
            if (field is not null) throw new InvalidOperationException("QV004: Multiple bindings on one Quark input require an explicit ValidationField.");
            field = candidate;
        }
        return field;
    }

    private static string? AttributeName(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal => literal.Token.ValueText,
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" }, ArgumentList.Arguments: var args }
            when args.Count == 1 && args[0].Expression is MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        _ => null
    };
}
