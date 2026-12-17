using Microsoft.CodeAnalysis;

namespace MapMaker.Analysis;

public enum CollectionShape
{
    /// <summary>Not a collection.</summary>
    None,
    Array,
    /// <summary>List&lt;T&gt; or an interface List&lt;T&gt; implements (IEnumerable, IList, IReadOnlyList, ...).</summary>
    List,
    /// <summary>HashSet&lt;T&gt;, ISet&lt;T&gt;, IReadOnlySet&lt;T&gt;.</summary>
    HashSet,
    ImmutableArray,
    ImmutableList,
    ImmutableHashSet,
    /// <summary>ReadOnlyCollection&lt;T&gt;.</summary>
    ReadOnlyCollection,
    /// <summary>A concrete type with a constructor taking IEnumerable&lt;T&gt;.</summary>
    EnumerableConstructor,
    /// <summary>A concrete type with a parameterless constructor and Add(T).</summary>
    AddMethod,
    /// <summary>Source-only: anything enumerable that we cannot construct.</summary>
    Enumerable,
}

public enum DictionaryShape
{
    None,
    /// <summary>Dictionary&lt;K,V&gt; or an interface it implements.</summary>
    Dictionary,
    ImmutableDictionary,
    /// <summary>A concrete type with a constructor taking IDictionary&lt;K,V&gt; (SortedDictionary, ...).</summary>
    DictionaryConstructor,
    /// <summary>Concrete type with a parameterless constructor and Add(K, V).</summary>
    AddMethod,
    /// <summary>Source-only: enumerable of KeyValuePair.</summary>
    Enumerable,
}

public sealed record CollectionInfo(CollectionShape Shape, ITypeSymbol ElementType);

public sealed record DictionaryInfo(DictionaryShape Shape, ITypeSymbol KeyType, ITypeSymbol ValueType);

/// <summary>Facts about types needed to plan mappings.</summary>
public sealed class TypeFacts
{
    private readonly Compilation _compilation;
    private readonly INamedTypeSymbol? _ienumerableT;
    private readonly INamedTypeSymbol? _icollectionT;
    private readonly INamedTypeSymbol? _idictionary;
    private readonly INamedTypeSymbol? _ireadOnlyDictionary;
    private readonly INamedTypeSymbol? _list;
    private readonly INamedTypeSymbol? _hashSet;
    private readonly INamedTypeSymbol? _dictionary;
    private readonly INamedTypeSymbol? _keyValuePair;

    public TypeFacts(Compilation compilation)
    {
        _compilation = compilation;
        _ienumerableT = compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T);
        _icollectionT = compilation.GetSpecialType(SpecialType.System_Collections_Generic_ICollection_T);
        _idictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.IDictionary`2");
        _ireadOnlyDictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.IReadOnlyDictionary`2");
        _list = compilation.GetTypeByMetadataName("System.Collections.Generic.List`1");
        _hashSet = compilation.GetTypeByMetadataName("System.Collections.Generic.HashSet`1");
        _dictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.Dictionary`2");
        _keyValuePair = compilation.GetTypeByMetadataName("System.Collections.Generic.KeyValuePair`2");
    }

    public Compilation Compilation => _compilation;

    public INamedTypeSymbol ListOf(ITypeSymbol element) => _list!.Construct(element);
    public INamedTypeSymbol HashSetOf(ITypeSymbol element) => _hashSet!.Construct(element);
    public INamedTypeSymbol DictionaryOf(ITypeSymbol key, ITypeSymbol value) => _dictionary!.Construct(key, value);
    public INamedTypeSymbol IEnumerableOf(ITypeSymbol element) => _ienumerableT!.Construct(element);
    public INamedTypeSymbol ICollectionOf(ITypeSymbol element) => _icollectionT!.Construct(element);

    public static bool IsNullableValueType(ITypeSymbol type, out ITypeSymbol underlying)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } named)
        {
            underlying = named.TypeArguments[0];
            return true;
        }
        underlying = type;
        return false;
    }

    public static bool IsEnum(ITypeSymbol type) => type.TypeKind == TypeKind.Enum;

    public static bool IsString(ITypeSymbol type) => type.SpecialType == SpecialType.System_String;

    /// <summary>Types that are copied by value / assignment and never "mapped" member-wise.</summary>
    public static bool IsScalar(ITypeSymbol type)
    {
        if (IsNullableValueType(type, out var u)) type = u;
        if (type.TypeKind is TypeKind.Enum or TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.Delegate) return true;
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
            case SpecialType.System_Char:
            case SpecialType.System_SByte:
            case SpecialType.System_Byte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
            case SpecialType.System_Decimal:
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_String:
            case SpecialType.System_DateTime:
            case SpecialType.System_IntPtr:
            case SpecialType.System_UIntPtr:
            case SpecialType.System_Object:
                return true;
        }

        if (type is INamedTypeSymbol named)
        {
            var full = named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            switch (full)
            {
                case "global::System.Guid":
                case "global::System.DateTimeOffset":
                case "global::System.TimeSpan":
                case "global::System.DateOnly":
                case "global::System.TimeOnly":
                case "global::System.Uri":
                case "global::System.Version":
                case "global::System.Half":
                case "global::System.Int128":
                case "global::System.UInt128":
                case "global::System.Numerics.BigInteger":
                case "global::System.Type":
                case "global::System.Text.Json.JsonElement":
                case "global::System.Text.Json.Nodes.JsonNode":
                case "global::System.Xml.Linq.XElement":
                    return true;
            }
        }
        return false;
    }

    public static bool IsNumeric(ITypeSymbol type) => type.SpecialType is
        SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16 or
        SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 or
        SpecialType.System_Decimal or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Char;

    /// <summary>Gets IEnumerable&lt;T&gt;'s T if the type is enumerable (excluding string).</summary>
    public ITypeSymbol? GetEnumerableElement(ITypeSymbol type)
    {
        if (IsString(type)) return null;
        if (type is IArrayTypeSymbol array) return array.ElementType;
        if (type is INamedTypeSymbol named && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, _ienumerableT))
        {
            return named.TypeArguments[0];
        }
        var enumerables = type.AllInterfaces
            .Where(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, _ienumerableT))
            .ToList();
        return enumerables.Count == 1 ? enumerables[0].TypeArguments[0] : null;
    }

    public DictionaryInfo? GetDictionary(ITypeSymbol type, bool asDestination)
    {
        if (type is not INamedTypeSymbol named || IsString(type)) return null;

        INamedTypeSymbol? dictInterface = null;
        foreach (var candidate in new[] { named }.Concat(named.AllInterfaces))
        {
            var def = candidate.OriginalDefinition;
            if (SymbolEqualityComparer.Default.Equals(def, _idictionary) || SymbolEqualityComparer.Default.Equals(def, _ireadOnlyDictionary))
            {
                dictInterface = candidate;
                break;
            }
        }

        if (dictInterface is null)
        {
            if (asDestination) return null;
            var element = GetEnumerableElement(type);
            if (element is INamedTypeSymbol kv && SymbolEqualityComparer.Default.Equals(kv.OriginalDefinition, _keyValuePair))
            {
                return new DictionaryInfo(DictionaryShape.Enumerable, kv.TypeArguments[0], kv.TypeArguments[1]);
            }
            return null;
        }

        var key = dictInterface.TypeArguments[0];
        var value = dictInterface.TypeArguments[1];
        if (!asDestination) return new DictionaryInfo(DictionaryShape.Enumerable, key, value);

        if (named.TypeKind == TypeKind.Interface)
        {
            // Dictionary<K,V> implements IDictionary and IReadOnlyDictionary.
            return new DictionaryInfo(DictionaryShape.Dictionary, key, value);
        }

        var def2 = named.OriginalDefinition.ToDisplayString();
        if (SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, _dictionary)) return new DictionaryInfo(DictionaryShape.Dictionary, key, value);
        if (def2 == "System.Collections.Immutable.ImmutableDictionary<TKey, TValue>") return new DictionaryInfo(DictionaryShape.ImmutableDictionary, key, value);
        if (named.IsAbstract) return null;

        var idict = _idictionary?.Construct(key, value);
        if (idict is not null && HasAccessibleConstructor(named, p => p.Count == 1 && SymbolEqualityComparer.Default.Equals(p[0].Type, idict)))
        {
            return new DictionaryInfo(DictionaryShape.DictionaryConstructor, key, value);
        }
        if (HasAccessibleConstructor(named, p => p.Count == 0) && HasAddMethod(named, 2))
        {
            return new DictionaryInfo(DictionaryShape.AddMethod, key, value);
        }
        return null;
    }

    public CollectionInfo? GetCollection(ITypeSymbol type, bool asDestination)
    {
        if (IsString(type)) return null;
        var element = GetEnumerableElement(type);
        if (element is null) return null;
        if (!asDestination) return new CollectionInfo(CollectionShape.Enumerable, element);

        if (type is IArrayTypeSymbol { Rank: 1 }) return new CollectionInfo(CollectionShape.Array, element);
        if (type is IArrayTypeSymbol) return null;
        if (type is not INamedTypeSymbol named) return null;

        var def = named.OriginalDefinition.ToDisplayString();
        switch (def)
        {
            case "System.Collections.Generic.List<T>":
            case "System.Collections.Generic.IEnumerable<T>":
            case "System.Collections.Generic.ICollection<T>":
            case "System.Collections.Generic.IList<T>":
            case "System.Collections.Generic.IReadOnlyCollection<T>":
            case "System.Collections.Generic.IReadOnlyList<T>":
                return new CollectionInfo(CollectionShape.List, element);
            case "System.Collections.Generic.HashSet<T>":
            case "System.Collections.Generic.ISet<T>":
            case "System.Collections.Generic.IReadOnlySet<T>":
                return new CollectionInfo(CollectionShape.HashSet, element);
            case "System.Collections.Immutable.ImmutableArray<T>":
                return new CollectionInfo(CollectionShape.ImmutableArray, element);
            case "System.Collections.Immutable.ImmutableList<T>":
            case "System.Collections.Immutable.IImmutableList<T>":
                return new CollectionInfo(CollectionShape.ImmutableList, element);
            case "System.Collections.Immutable.ImmutableHashSet<T>":
            case "System.Collections.Immutable.IImmutableSet<T>":
                return new CollectionInfo(CollectionShape.ImmutableHashSet, element);
            case "System.Collections.ObjectModel.ReadOnlyCollection<T>":
                return new CollectionInfo(CollectionShape.ReadOnlyCollection, element);
        }

        if (named.TypeKind == TypeKind.Interface || named.IsAbstract) return null;

        var enumerableOfElement = IEnumerableOf(element);
        if (HasAccessibleConstructor(named, p => p.Count == 1 && SymbolEqualityComparer.Default.Equals(p[0].Type, enumerableOfElement)))
        {
            return new CollectionInfo(CollectionShape.EnumerableConstructor, element);
        }
        if (HasAccessibleConstructor(named, p => p.Count == 0) && HasAddMethod(named, 1))
        {
            return new CollectionInfo(CollectionShape.AddMethod, element);
        }
        return null;
    }

    /// <summary>True if values of the type implement ICollection&lt;T&gt; (and so can be cleared and added to in place).</summary>
    public bool IsMutableCollection(ITypeSymbol type, ITypeSymbol element)
    {
        if (type is IArrayTypeSymbol) return false;
        var icoll = ICollectionOf(element);
        var implements = SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, _icollectionT) && SymbolEqualityComparer.Default.Equals(type, icoll)
            || type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, icoll));
        if (!implements) return false;
        var name = type.OriginalDefinition.ToDisplayString();
        // Interfaces/types that implement ICollection<T> but are read-only at runtime.
        return !name.StartsWith("System.Collections.Immutable.", StringComparison.Ordinal)
            && name != "System.Collections.ObjectModel.ReadOnlyCollection<T>";
    }

    public bool HasAccessibleConstructor(INamedTypeSymbol type, Func<IReadOnlyList<IParameterSymbol>, bool> predicate) =>
        type.InstanceConstructors.Any(c => IsAccessible(c) && predicate(c.Parameters));

    private bool HasAddMethod(INamedTypeSymbol type, int parameterCount) =>
        AllMembers(type).OfType<IMethodSymbol>().Any(m => m.Name == "Add" && !m.IsStatic && m.Parameters.Length == parameterCount && IsAccessible(m));

    public bool IsAccessible(ISymbol symbol) => _compilation.IsSymbolAccessibleWithin(symbol, _compilation.Assembly);

    /// <summary>All members including inherited ones (most derived first; interfaces included for interface types).</summary>
    public static IEnumerable<ISymbol> AllMembers(ITypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var t = type; t is not null; t = t.BaseType)
        {
            foreach (var m in t.GetMembers())
            {
                if (m is IMethodSymbol method)
                {
                    // Methods can be overloaded: key on name + parameter count.
                    if (seen.Add(m.Name + "`" + method.Parameters.Length)) yield return m;
                }
                else if (seen.Add(m.Name))
                {
                    yield return m;
                }
            }
        }

        if (type.TypeKind == TypeKind.Interface)
        {
            foreach (var i in type.AllInterfaces)
            {
                foreach (var m in i.GetMembers())
                {
                    if (m is IMethodSymbol method ? seen.Add(m.Name + "`" + method.Parameters.Length) : seen.Add(m.Name)) yield return m;
                }
            }
        }
    }

    /// <summary>Readable members of a source type: properties, fields and parameterless non-void methods.</summary>
    public IReadOnlyList<SourceMember> GetSourceMembers(ITypeSymbol type)
    {
        var result = new List<SourceMember>();
        foreach (var member in AllMembers(type))
        {
            if (member.IsStatic || !member.CanBeReferencedByName) continue;
            switch (member)
            {
                case IPropertySymbol { IsIndexer: false, GetMethod: { } getter } p when IsAccessible(getter) && IsAccessible(p):
                    result.Add(new SourceMember(p, p.Name, p.Type, SourceMemberKind.Property));
                    break;
                case IFieldSymbol { AssociatedSymbol: null } f when IsAccessible(f):
                    result.Add(new SourceMember(f, f.Name, f.Type, SourceMemberKind.Field));
                    break;
                case IMethodSymbol { MethodKind: MethodKind.Ordinary, Parameters.Length: 0, ReturnsVoid: false, IsGenericMethod: false } m
                    when IsAccessible(m) && m.Name is not ("GetHashCode" or "GetType" or "ToString" or "GetEnumerator" or "Clone" or "MemberwiseClone"):
                    result.Add(new SourceMember(m, m.Name, m.ReturnType, SourceMemberKind.Method));
                    break;
            }
        }
        return result;
    }

    /// <summary>Destination members that can receive a value.</summary>
    public IReadOnlyList<DestinationMember> GetDestinationMembers(ITypeSymbol type)
    {
        var result = new List<DestinationMember>();
        foreach (var member in AllMembers(type))
        {
            if (member.IsStatic || !member.CanBeReferencedByName) continue;
            switch (member)
            {
                case IPropertySymbol { IsIndexer: false } p when IsAccessible(p) && p.Name != "EqualityContract":
                {
                    var setter = p.SetMethod;
                    var canSet = setter is not null && IsAccessible(setter);
                    var initOnly = canSet && setter!.IsInitOnly;
                    var canGet = p.GetMethod is not null && IsAccessible(p.GetMethod);
                    var element = GetEnumerableElement(p.Type);
                    var fillable = !canSet && canGet && element is not null && IsMutableCollection(p.Type, element);
                    if (!canSet && !fillable)
                    {
                        result.Add(new DestinationMember(p, p.Name, p.Type, DestinationWriteKind.ReadOnly, p.IsRequired, canGet));
                        continue;
                    }
                    var kind = !canSet ? DestinationWriteKind.FillCollection
                        : initOnly ? DestinationWriteKind.InitOnly
                        : DestinationWriteKind.Settable;
                    result.Add(new DestinationMember(p, p.Name, p.Type, kind, p.IsRequired, canGet));
                    break;
                }
                case IFieldSymbol { AssociatedSymbol: null, IsConst: false } f when IsAccessible(f):
                    result.Add(new DestinationMember(f, f.Name, f.Type,
                        f.IsReadOnly ? DestinationWriteKind.ReadOnly : DestinationWriteKind.Settable, f.IsRequired, CanRead: true));
                    break;
            }
        }
        return result;
    }

    public ITypeSymbol? FindMemberType(ITypeSymbol type, string name, out ISymbol? symbol)
    {
        foreach (var m in GetSourceMembers(type))
        {
            if (string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                symbol = m.Symbol;
                return m.Type;
            }
        }
        symbol = null;
        return null;
    }
}

public enum SourceMemberKind { Property, Field, Method }

public sealed record SourceMember(ISymbol Symbol, string Name, ITypeSymbol Type, SourceMemberKind Kind);

public enum DestinationWriteKind
{
    /// <summary>Settable property or field.</summary>
    Settable,
    /// <summary>init accessor: only assignable in an object initializer.</summary>
    InitOnly,
    /// <summary>Get-only collection property whose contents can be replaced.</summary>
    FillCollection,
    /// <summary>Cannot be written outside of constructors.</summary>
    ReadOnly,
}

public sealed record DestinationMember(ISymbol Symbol, string Name, ITypeSymbol Type, DestinationWriteKind WriteKind, bool IsRequired, bool CanRead);
