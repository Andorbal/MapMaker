using Microsoft.CodeAnalysis;

namespace MapMaker.Emit;

/// <summary>
/// Produces readable type names for generated code: short names plus <c>using</c> directives where that is unambiguous,
/// <c>global::</c>-qualified names otherwise.
/// </summary>
public sealed class TypeNamer
{
    private readonly string _namespace;
    private readonly bool _nullable;
    private readonly SortedSet<string> _usings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _claimed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _forceQualify;
    private readonly HashSet<string> _reserved;

    public TypeNamer(string currentNamespace, bool nullableAnnotations, IEnumerable<string>? reservedSimpleNames = null, IEnumerable<string>? forceQualify = null)
    {
        _namespace = currentNamespace;
        _nullable = nullableAnnotations;
        _reserved = new HashSet<string>(reservedSimpleNames ?? [], StringComparer.Ordinal);
        _forceQualify = new HashSet<string>(forceQualify ?? [], StringComparer.Ordinal);
    }

    public bool NullableAnnotations => _nullable;

    public IReadOnlyCollection<string> Usings => _usings;

    /// <summary>Simple names (with arity) that were rendered unqualified, mapped to the fully qualified type.</summary>
    public IReadOnlyDictionary<string, string> ShortNames => _claimed;

    public void AddUsing(string ns)
    {
        if (ns.Length == 0 || IsInScope(ns)) return;
        _usings.Add(ns);
    }

    private bool IsInScope(string ns) =>
        _namespace == ns || _namespace.StartsWith(ns + ".", StringComparison.Ordinal);

    /// <summary>Renders the type. <paramref name="annotate"/> controls the trailing '?' for annotated reference types.</summary>
    public string Name(ITypeSymbol type, bool annotate = true)
    {
        var text = NameCore(type);
        if (annotate && _nullable && type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            text += "?";
        }
        return text;
    }

    /// <summary>The type without a top-level nullable reference annotation.</summary>
    public string NameNotNull(ITypeSymbol type) => Name(type, annotate: false);

    private string NameCore(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
            {
                var element = Name(array.ElementType);
                return element + "[" + new string(',', array.Rank - 1) + "]";
            }
            case IPointerTypeSymbol pointer:
                return Name(pointer.PointedAtType) + "*";
            case ITypeParameterSymbol tp:
                return tp.Name;
            case IDynamicTypeSymbol:
                return "dynamic";
            case INamedTypeSymbol named:
                return NamedTypeName(named);
            default:
                return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }
    }

    private string NamedTypeName(INamedTypeSymbol named)
    {
        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            return Name(named.TypeArguments[0]) + "?";
        }

        var keyword = Keyword(named.SpecialType);
        if (keyword is not null) return keyword;

        if (named.IsTupleType && named.TupleElements.Length > 1)
        {
            return "(" + string.Join(", ", named.TupleElements.Select(e =>
                Name(e.Type) + (e.IsExplicitlyNamedTupleElement ? " " + e.Name : ""))) + ")";
        }

        var args = named.TypeArguments.Length == 0
            ? ""
            : "<" + string.Join(", ", (named.ContainingType is null ? named.TypeArguments : OwnTypeArguments(named)).Select(a => Name(a))) + ">";

        if (named.ContainingType is not null)
        {
            return NamedTypeName(named.ContainingType) + "." + named.Name + args;
        }

        var ns = named.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() : "";
        var full = ns.Length == 0 ? named.MetadataName : ns + "." + named.MetadataName;
        var key = named.MetadataName;

        if (!_forceQualify.Contains(full) && !_reserved.Contains(named.Name))
        {
            if (_claimed.TryGetValue(key, out var owner))
            {
                if (owner == full) return named.Name + args;
            }
            else
            {
                _claimed[key] = full;
                AddUsing(ns);
                return named.Name + args;
            }
        }

        return (ns.Length == 0 ? "global::" : "global::" + ns + ".") + named.Name + args;
    }

    private static IEnumerable<ITypeSymbol> OwnTypeArguments(INamedTypeSymbol named) => named.TypeArguments;

    private static string? Keyword(SpecialType type) => type switch
    {
        SpecialType.System_Object => "object",
        SpecialType.System_Boolean => "bool",
        SpecialType.System_Char => "char",
        SpecialType.System_SByte => "sbyte",
        SpecialType.System_Byte => "byte",
        SpecialType.System_Int16 => "short",
        SpecialType.System_UInt16 => "ushort",
        SpecialType.System_Int32 => "int",
        SpecialType.System_UInt32 => "uint",
        SpecialType.System_Int64 => "long",
        SpecialType.System_UInt64 => "ulong",
        SpecialType.System_Decimal => "decimal",
        SpecialType.System_Single => "float",
        SpecialType.System_Double => "double",
        SpecialType.System_String => "string",
        SpecialType.System_Void => "void",
        _ => null,
    };

    /// <summary>A name usable inside identifiers, e.g. <c>PagedResultOfOrderDto</c>.</summary>
    public static string IdentifierFor(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                return IdentifierFor(array.ElementType) + "Array";
            case INamedTypeSymbol named when named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T:
                return "Nullable" + IdentifierFor(named.TypeArguments[0]);
            case INamedTypeSymbol { IsTupleType: true } tuple:
                return "TupleOf" + string.Join("And", tuple.TupleElements.Select(e => IdentifierFor(e.Type)));
            case INamedTypeSymbol named:
            {
                var name = named.Name;
                if (named.SpecialType != SpecialType.None && Keyword(named.SpecialType) is { } kw)
                {
                    name = char.ToUpperInvariant(kw[0]) + kw[1..];
                }
                if (named.TypeArguments.Length > 0)
                {
                    name += "Of" + string.Join("And", named.TypeArguments.Select(IdentifierFor));
                }
                return name;
            }
            default:
                return new string(type.Name.Where(char.IsLetterOrDigit).ToArray());
        }
    }
}
