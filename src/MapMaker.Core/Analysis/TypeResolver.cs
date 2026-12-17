using MapMaker.Configuration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MapMaker.Analysis;

/// <summary>
/// Resolves type names written in the configuration (C# syntax: <c>Ns.Type</c>, <c>Type</c>,
/// <c>Ns.Generic&lt;Ns.Arg&gt;</c>, <c>Outer.Inner</c>, <c>int</c>, <c>Type[]</c>) to symbols.
/// </summary>
public sealed class TypeResolver
{
    private readonly Compilation _compilation;
    private Dictionary<string, List<INamedTypeSymbol>>? _bySimpleName;

    public TypeResolver(Compilation compilation) => _compilation = compilation;

    public ITypeSymbol Resolve(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new MapMakerException("A type name is empty.");
        var syntax = SyntaxFactory.ParseTypeName(name.Trim());
        if (syntax.ContainsDiagnostics) throw new MapMakerException($"'{name}' is not a valid C# type name.");
        return Resolve(syntax, name);
    }

    public bool TryResolve(string name, out ITypeSymbol? type, out string? error)
    {
        try
        {
            type = Resolve(name);
            error = null;
            return true;
        }
        catch (MapMakerException ex)
        {
            type = null;
            error = ex.Message;
            return false;
        }
    }

    private ITypeSymbol Resolve(TypeSyntax syntax, string original)
    {
        switch (syntax)
        {
            case PredefinedTypeSyntax predefined:
                return _compilation.GetSpecialType(ToSpecialType(predefined.Keyword.Kind()));
            case NullableTypeSyntax nullable:
            {
                var inner = Resolve(nullable.ElementType, original);
                return inner.IsValueType
                    ? _compilation.GetSpecialType(SpecialType.System_Nullable_T).Construct(inner)
                    : inner.WithNullableAnnotation(NullableAnnotation.Annotated);
            }
            case ArrayTypeSyntax array:
            {
                ITypeSymbol element = Resolve(array.ElementType, original);
                foreach (var rank in array.RankSpecifiers.Reverse())
                {
                    element = _compilation.CreateArrayTypeSymbol(element, rank.Rank);
                }
                return element;
            }
            case AliasQualifiedNameSyntax alias:
                return Resolve(alias.Name, original);
            case NameSyntax name:
                return ResolveName(name, original);
            default:
                throw new MapMakerException($"Type syntax '{syntax}' is not supported.");
        }
    }

    private INamedTypeSymbol ResolveName(NameSyntax name, string original)
    {
        // Flatten to segments: Ns.Outer<A>.Inner<B> -> [(Ns,[]),(Outer,[A]),(Inner,[B])]
        var segments = new List<SimpleNameSyntax>();
        void Collect(NameSyntax n)
        {
            switch (n)
            {
                case QualifiedNameSyntax q:
                    Collect(q.Left);
                    segments.Add(q.Right);
                    break;
                case AliasQualifiedNameSyntax a:
                    segments.Add(a.Name);
                    break;
                case SimpleNameSyntax s:
                    segments.Add(s);
                    break;
            }
        }
        Collect(name);

        var typeArgs = segments.Select(s => s is GenericNameSyntax g
            ? g.TypeArgumentList.Arguments.Select(a => Resolve(a, original)).ToArray()
            : []).ToList();

        // Try every split point: segments[0..i) is the namespace, the rest are (nested) types.
        for (var i = segments.Count - 1; i >= 0; i--)
        {
            var ns = string.Join(".", segments.Take(i).Select(s => s.Identifier.ValueText));
            var metadataName = string.Join("+", segments.Skip(i).Select(s => s.Identifier.ValueText + (s is GenericNameSyntax g ? "`" + g.Arity : "")));
            var full = ns.Length == 0 ? metadataName : ns + "." + metadataName;
            var candidates = FindByMetadataName(full);
            if (candidates.Count > 1) throw Ambiguous(original, candidates);
            if (candidates.Count == 1) return Construct(candidates[0], typeArgs.Skip(i).ToList());
        }

        // Fall back to a unique simple name match for the outermost type (e.g. "Order" or "Order.Line").
        var first = segments[0];
        var arity = first is GenericNameSyntax g0 ? g0.Arity : 0;
        var matches = BySimpleName(first.Identifier.ValueText).Where(t => t.Arity == arity).ToList();
        if (matches.Count > 1)
        {
            // Prefer types declared in source.
            var inSource = matches.Where(m => m.Locations.Any(l => l.IsInSource)).ToList();
            if (inSource.Count == 1) matches = inSource;
            else throw Ambiguous(original, matches);
        }
        if (matches.Count == 0) throw new MapMakerException($"Type '{original}' was not found.");

        INamedTypeSymbol current = matches[0];
        for (var i = 1; i < segments.Count; i++)
        {
            var seg = segments[i];
            var segArity = seg is GenericNameSyntax g ? g.Arity : 0;
            current = current.GetTypeMembers(seg.Identifier.ValueText, segArity).FirstOrDefault()
                ?? throw new MapMakerException($"Type '{original}' was not found.");
        }
        // Construct outer to inner type arguments.
        return Construct(current, typeArgs);
    }

    private static INamedTypeSymbol Construct(INamedTypeSymbol type, List<ITypeSymbol[]> typeArgsPerSegment)
    {
        var all = typeArgsPerSegment.SelectMany(a => a).ToArray();
        if (all.Length == 0) return type;
        // Nested generic types: arguments of containing types come first.
        return type.ConstructedFrom.Construct(all.Length == type.Arity ? all : all.Skip(all.Length - type.Arity).ToArray());
    }

    private List<INamedTypeSymbol> FindByMetadataName(string metadataName)
    {
        var results = _compilation.GetTypesByMetadataName(metadataName);
        if (results.Length <= 1) return [.. results];
        // Prefer the one in the compilation itself, then accessible ones.
        var own = results.Where(t => SymbolEqualityComparer.Default.Equals(t.ContainingAssembly, _compilation.Assembly)).ToList();
        if (own.Count == 1) return own;
        var accessible = results.Where(t => _compilation.IsSymbolAccessibleWithin(t, _compilation.Assembly)).ToList();
        return accessible.Count >= 1 ? accessible : [.. results];
    }

    private IEnumerable<INamedTypeSymbol> BySimpleName(string name)
    {
        if (_bySimpleName is null)
        {
            _bySimpleName = new Dictionary<string, List<INamedTypeSymbol>>(StringComparer.Ordinal);
            var assemblies = new List<IAssemblySymbol> { _compilation.Assembly };
            // Referenced assemblies that are not part of the framework (project references and packages).
            assemblies.AddRange(_compilation.SourceModule.ReferencedAssemblySymbols.Where(a => !IsFrameworkAssembly(a)));
            foreach (var asm in assemblies)
            {
                foreach (var t in AllTypes(asm.GlobalNamespace))
                {
                    if (!_compilation.IsSymbolAccessibleWithin(t, _compilation.Assembly)) continue;
                    if (!_bySimpleName.TryGetValue(t.Name, out var list)) _bySimpleName[t.Name] = list = [];
                    list.Add(t);
                }
            }
        }
        return _bySimpleName.TryGetValue(name, out var found) ? found : [];
    }

    private static bool IsFrameworkAssembly(IAssemblySymbol assembly)
    {
        var name = assembly.Identity.Name;
        return name is "mscorlib" or "netstandard" or "System" or "WindowsBase"
            || name.StartsWith("System.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    public static IEnumerable<INamedTypeSymbol> AllTypes(INamespaceSymbol ns)
    {
        foreach (var t in ns.GetTypeMembers())
        {
            yield return t;
            foreach (var nested in Nested(t)) yield return nested;
        }
        foreach (var child in ns.GetNamespaceMembers())
        {
            foreach (var t in AllTypes(child)) yield return t;
        }

        static IEnumerable<INamedTypeSymbol> Nested(INamedTypeSymbol t)
        {
            foreach (var n in t.GetTypeMembers())
            {
                yield return n;
                foreach (var nn in Nested(n)) yield return nn;
            }
        }
    }

    private static MapMakerException Ambiguous(string name, IEnumerable<INamedTypeSymbol> candidates) =>
        new($"Type name '{name}' is ambiguous; use one of: {string.Join(", ", candidates.Select(c => c.ToDisplayString()))} " +
            $"(from {string.Join(", ", candidates.Select(c => c.ContainingAssembly?.Name).Distinct())}).");

    private static SpecialType ToSpecialType(SyntaxKind kind) => kind switch
    {
        SyntaxKind.BoolKeyword => SpecialType.System_Boolean,
        SyntaxKind.ByteKeyword => SpecialType.System_Byte,
        SyntaxKind.SByteKeyword => SpecialType.System_SByte,
        SyntaxKind.ShortKeyword => SpecialType.System_Int16,
        SyntaxKind.UShortKeyword => SpecialType.System_UInt16,
        SyntaxKind.IntKeyword => SpecialType.System_Int32,
        SyntaxKind.UIntKeyword => SpecialType.System_UInt32,
        SyntaxKind.LongKeyword => SpecialType.System_Int64,
        SyntaxKind.ULongKeyword => SpecialType.System_UInt64,
        SyntaxKind.FloatKeyword => SpecialType.System_Single,
        SyntaxKind.DoubleKeyword => SpecialType.System_Double,
        SyntaxKind.DecimalKeyword => SpecialType.System_Decimal,
        SyntaxKind.StringKeyword => SpecialType.System_String,
        SyntaxKind.CharKeyword => SpecialType.System_Char,
        SyntaxKind.ObjectKeyword => SpecialType.System_Object,
        _ => throw new MapMakerException($"Type keyword '{SyntaxFacts.GetText(kind)}' is not supported here."),
    };
}
