using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ChunkFerry.CLI.Tests.Docs;

/// <summary>
/// Finds every error and warning code the CLI sources can emit, from the syntax tree rather than a pattern guess: the
/// code argument of every <c>new ServiceError(...)</c>, <c>new ServiceWarning(...)</c>, and every call to a method
/// with a parameter named <c>code</c> (<c>ServiceResult.Fail</c>, <c>FailWithData</c>, the CLI's own <c>Fail</c>
/// helpers, ...). Each code argument is evaluated to its possible string values: literals, constants, locals,
/// conditionals, <c>??</c>, interpolations such as <c>$"{operation}.failed"</c>, and parameters, which are followed to
/// every call site of their method. An expression that cannot be evaluated is reported as opaque.
/// </summary>
internal sealed class ErrorCodeScanner
{
    private const int MaxDepth = 10;

    private readonly List<SyntaxNode> _roots;
    private readonly List<(string Name, ParameterListSyntax Parameters)> _codeTaking;

    /// <summary>Records whose primary constructor takes a <c>Code</c> (ServiceError, ServiceWarning, ...): name to its position.</summary>
    private readonly Dictionary<string, int> _codeTypes;

    public SortedSet<string> Codes { get; } = new(StringComparer.Ordinal);

    /// <summary>Code arguments whose value is not known here (for example an inner error's code passed along).</summary>
    public SortedSet<string> Opaque { get; } = new(StringComparer.Ordinal);

    private ErrorCodeScanner(IEnumerable<string> sources)
    {
        _roots = sources.Select(text => CSharpSyntaxTree.ParseText(text).GetRoot()).ToList();
        _codeTaking = _roots.SelectMany(r => r.DescendantNodes())
            .Select(Signature)
            .OfType<(string Name, ParameterListSyntax Parameters)>()
            .Where(x => x.Parameters.Parameters.Any(p => p.Identifier.Text == "code"))
            .ToList();
        _codeTypes = _roots.SelectMany(r => r.DescendantNodes().OfType<RecordDeclarationSyntax>())
            .Where(r => r.ParameterList?.Parameters.Any(p => p.Identifier.Text == "Code") == true)
            .ToDictionary(r => r.Identifier.Text, r => r.ParameterList!.Parameters.IndexOf(p => p.Identifier.Text == "Code"));
    }

    /// <summary>A method's or local function's name and parameters.</summary>
    private static (string Name, ParameterListSyntax Parameters)? Signature(SyntaxNode node) => node switch
    {
        MethodDeclarationSyntax m => (m.Identifier.Text, m.ParameterList),
        LocalFunctionStatementSyntax f => (f.Identifier.Text, f.ParameterList),
        _ => null,
    };

    public static ErrorCodeScanner Scan(IEnumerable<string> sources)
    {
        var scanner = new ErrorCodeScanner(sources);
        foreach (var node in scanner._roots.SelectMany(r => r.DescendantNodes()))
        {
            var argument = node switch
            {
                ObjectCreationExpressionSyntax { ArgumentList: { } args } creation
                    when TypeName(creation.Type) is { } type && scanner._codeTypes.TryGetValue(type, out var at) => Argument(args, at, "Code"),
                ImplicitObjectCreationExpressionSyntax creation when scanner.TargetCodeType(creation) is { } at => Argument(creation.ArgumentList, at, "Code"),
                InvocationExpressionSyntax invocation => scanner.CodeArgument(invocation),
                _ => null,
            };
            if (argument is not null) scanner.Codes.UnionWith(scanner.Values(argument, 0));
        }

        return scanner;
    }

    /// <summary>
    /// The code position of a target-typed <c>new(...)</c> whose type is a code record, read from the nearest declared
    /// type around it (a collection's element type, a variable, a return type).
    /// </summary>
    private int? TargetCodeType(ImplicitObjectCreationExpressionSyntax creation)
    {
        TypeSyntax? declared = creation.Ancestors().Select(a => a switch
        {
            ObjectCreationExpressionSyntax o => o.Type,
            VariableDeclarationSyntax v => v.Type,
            MethodDeclarationSyntax m => m.ReturnType,
            PropertyDeclarationSyntax p => p.Type,
            _ => null,
        }).FirstOrDefault(t => t is not null);
        if (declared is null) return null;
        var names = declared.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Select(n => n.Identifier.Text);
        // The outermost name wins when it is itself a code record; else the first code record among its type arguments.
        var match = names.Where(_codeTypes.ContainsKey).Take(1).ToList();
        return match.Count == 1 && (TypeName(declared) is not { } outer || !IsWrapper(outer)) ? _codeTypes[match[0]] : null;
    }

    /// <summary>Generic types whose target-typed <c>new</c> builds the wrapper, not the code record inside it.</summary>
    private static bool IsWrapper(string name) => name is "ServiceResult" or "Task" or "ValueTask";

    private static string? TypeName(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax id => id.Identifier.Text,
        GenericNameSyntax g => g.Identifier.Text,
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        _ => null,
    };

    private static string? InvokedName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        IdentifierNameSyntax id => id.Identifier.Text,
        GenericNameSyntax g => g.Identifier.Text,
        MemberAccessExpressionSyntax { Name: var name } => name.Identifier.Text,
        _ => null,
    };

    private static ExpressionSyntax? Argument(ArgumentListSyntax args, int index, string name)
    {
        var named = args.Arguments.FirstOrDefault(a => a.NameColon?.Name.Identifier.Text == name);
        if (named is not null) return named.Expression;
        return index < args.Arguments.Count && args.Arguments[index].NameColon is null ? args.Arguments[index].Expression : null;
    }

    private static bool Accepts(ParameterListSyntax parameters, int count) =>
        parameters.Parameters.Count(p => p.Default is null) <= count && count <= parameters.Parameters.Count;

    /// <summary>The <c>code</c> argument of a call to a code-taking method; the overloads that fit must agree on its position.</summary>
    private ExpressionSyntax? CodeArgument(InvocationExpressionSyntax invocation)
    {
        var name = InvokedName(invocation);
        var count = invocation.ArgumentList.Arguments.Count;
        var positions = _codeTaking
            .Where(m => m.Name == name && Accepts(m.Parameters, count))
            .Select(m => m.Parameters.Parameters.IndexOf(p => p.Identifier.Text == "code"))
            .Distinct()
            .ToList();
        if (positions.Count == 0) return null;
        if (positions.Count > 1)
            throw new InvalidOperationException($"'{invocation}': overloads of {name} disagree on where the code goes");
        return Argument(invocation.ArgumentList, positions[0], "code");
    }

    /// <summary>The possible values of <paramref name="expression"/>; what cannot be evaluated is added to <see cref="Opaque"/>.</summary>
    private List<string> Values(ExpressionSyntax expression, int depth)
    {
        if (depth > MaxDepth) return OpaqueValue(expression);
        switch (expression)
        {
            case LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression):
                return [literal.Token.ValueText];
            case ParenthesizedExpressionSyntax p:
                return Values(p.Expression, depth + 1);
            case ConditionalExpressionSyntax c:
                return [.. Values(c.WhenTrue, depth + 1), .. Values(c.WhenFalse, depth + 1)];
            case BinaryExpressionSyntax b when b.IsKind(SyntaxKind.CoalesceExpression):
                return [.. Values(b.Left, depth + 1), .. Values(b.Right, depth + 1)];
            case InterpolatedStringExpressionSyntax interpolated:
                return Interpolate(interpolated, depth);
            case IdentifierNameSyntax id:
                return Identifier(id, depth);
            case MemberAccessExpressionSyntax member when Constant(member.Name.Identifier.Text) is { } constant:
                return Values(constant, depth + 1);
            default:
                return OpaqueValue(expression);
        }
    }

    private List<string> OpaqueValue(ExpressionSyntax expression)
    {
        Opaque.Add(expression.ToString());
        return [];
    }

    private List<string> Interpolate(InterpolatedStringExpressionSyntax interpolated, int depth)
    {
        List<string> results = [""];
        foreach (var part in interpolated.Contents)
        {
            List<string> pieces = part switch
            {
                InterpolatedStringTextSyntax text => [text.TextToken.ValueText],
                InterpolationSyntax hole => Values(hole.Expression, depth + 1),
                _ => [],
            };
            if (pieces.Count == 0) return OpaqueValue(interpolated);
            results = [.. results.SelectMany(prefix => pieces.Select(piece => prefix + piece))];
        }

        return results;
    }

    /// <summary>A local with an initializer, a constant, or a parameter (followed to every call of its method).</summary>
    private List<string> Identifier(IdentifierNameSyntax id, int depth)
    {
        var name = id.Identifier.Text;
        foreach (var scope in id.Ancestors())
        {
            if (scope is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax) break;
            var local = scope.ChildNodes().OfType<LocalDeclarationStatementSyntax>()
                .SelectMany(d => d.Declaration.Variables)
                .FirstOrDefault(v => v.Identifier.Text == name && v.Initializer is not null);
            if (local is not null) return Values(local.Initializer!.Value, depth + 1);

            if (Signature(scope) is not var (method, parameters)) continue;
            var index = parameters.Parameters.IndexOf(p => p.Identifier.Text == name);
            if (index < 0) break;
            var calls = _roots.SelectMany(r => r.DescendantNodes().OfType<InvocationExpressionSyntax>())
                .Where(call => InvokedName(call) == method && Accepts(parameters, call.ArgumentList.Arguments.Count))
                .Select(call => Argument(call.ArgumentList, index, name))
                .OfType<ExpressionSyntax>()
                .ToList();
            return calls.Count == 0 ? OpaqueValue(id) : [.. calls.SelectMany(arg => Values(arg, depth + 1))];
        }

        return Constant(name) is { } constant ? Values(constant, depth + 1) : OpaqueValue(id);
    }

    private ExpressionSyntax? Constant(string name) =>
        _roots.SelectMany(r => r.DescendantNodes().OfType<FieldDeclarationSyntax>())
            .Where(f => f.Modifiers.Any(SyntaxKind.ConstKeyword))
            .SelectMany(f => f.Declaration.Variables)
            .FirstOrDefault(v => v.Identifier.Text == name)?.Initializer?.Value;
}
