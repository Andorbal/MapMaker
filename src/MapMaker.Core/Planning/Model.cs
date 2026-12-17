using MapMaker.Analysis;
using MapMaker.Configuration;
using Microsoft.CodeAnalysis;

namespace MapMaker.Planning;

/// <summary>A generated static partial class.</summary>
public sealed class MapperClassModel
{
    public MapperClassModel(string name, string ns, string accessibility, MapOptions? options)
    {
        Name = name;
        Namespace = ns;
        Accessibility = accessibility;
        Options = options;
    }

    public string Name { get; }
    public string Namespace { get; }
    public string Accessibility { get; }
    public MapOptions? Options { get; }
    public List<MapModel> Maps { get; } = [];
    public HashSet<HelperKind> Helpers { get; } = [];

    public string FullName => Namespace.Length == 0 ? Name : Namespace + "." + Name;
}

public enum HelperKind
{
    /// <summary>ReplaceItems&lt;T&gt;(ICollection&lt;T&gt;, IEnumerable&lt;T&gt;)</summary>
    ReplaceItems,
    /// <summary>AddItems&lt;TCollection, T&gt;(TCollection, IEnumerable&lt;T&gt;)</summary>
    AddItems,
    /// <summary>Reference tracking for PreserveReferences.</summary>
    ReferenceTracking,
    /// <summary>Inline/ExpandInlined: splices hand-written expressions into projections.</summary>
    ExpressionInlining,
}

public enum MapKind { Complex, Enum }

/// <summary>One source/destination type pair.</summary>
public sealed class MapModel
{
    public MapModel(ITypeSymbol source, ITypeSymbol destination, MapperClassModel owner, MapDefinition definition, EffectiveOptions options, bool isExplicit)
    {
        Source = source;
        Destination = destination;
        Owner = owner;
        Definition = definition;
        Options = options;
        IsExplicit = isExplicit;
        Kind = TypeFacts.IsEnum(source) && TypeFacts.IsEnum(destination) ? MapKind.Enum : MapKind.Complex;
    }

    public ITypeSymbol Source { get; }
    public ITypeSymbol Destination { get; }
    public MapperClassModel Owner { get; }
    public MapDefinition Definition { get; }
    public EffectiveOptions Options { get; set; }
    public bool IsExplicit { get; }
    public MapKind Kind { get; }

    public string CreateMethodName { get; set; } = "";
    public string UpdateMethodName { get; set; } = "MapTo";
    public string ProjectionName { get; set; } = "";
    public string CollectionMethodName { get; set; } = "";

    public bool GenerateCreate { get; set; } = true;
    public bool GenerateUpdate { get; set; }
    public bool GenerateProjection { get; set; }
    public bool GenerateCollection { get; set; }

    /// <summary>The map that requested this one to be created automatically (for messages).</summary>
    public MapModel? RequestedBy { get; set; }

    /// <summary>The map this one was produced from by <c>reverse: true</c>.</summary>
    public MapModel? ReverseOf { get; set; }

    public ComplexMapPlan? Plan { get; set; }
    public ComplexMapPlan? ProjectionPlan { get; set; }
    public EnumMapPlan? EnumPlan { get; set; }

    public List<MapModel> Includes { get; } = [];

    /// <summary>The map keeps track of already mapped instances (cyclic graphs).</summary>
    public bool TracksReferences { get; set; }

    /// <summary>Before/after hooks of base maps (IncludeBase) that this map also calls.</summary>
    public List<HookModel> InheritedHooks { get; } = [];

    public string Id => $"{Display(Source)} -> {Display(Destination)}";

    public static string Display(ITypeSymbol t) => t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    public override string ToString() => Id;
}

public enum HookKind
{
    /// <summary>Produces the value of a destination member.</summary>
    MemberValue,
    /// <summary>Decides whether a destination member is assigned.</summary>
    Condition,
    BeforeMap,
    AfterMap,
    /// <summary>Creates the destination instance.</summary>
    Construct,
    /// <summary>Replaces the whole map.</summary>
    Convert,
    /// <summary>Returns an expression producing the value of a destination member inside a projection.</summary>
    ProjectionValue,
}

/// <summary>Identifies a hook independently of its method name (used to attach imported implementations).</summary>
public readonly record struct HookKey(string Source, string Destination, HookKind Kind, string? Member)
{
    public static HookKey For(MapModel map, HookKind kind, string? member = null) =>
        new(Normalize(map.Source), Normalize(map.Destination), kind, member);

    public static string Normalize(ITypeSymbol type) =>
        type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
}

public sealed record HookParameter(ITypeSymbol Type, string Name);

/// <summary>A method the user writes by hand in the customization file.</summary>
public sealed class HookModel
{
    public HookModel(HookKey key, string name, ITypeSymbol? returnType, IReadOnlyList<HookParameter> parameters, MapModel map, string description)
    {
        Key = key;
        Name = name;
        ReturnType = returnType;
        Parameters = parameters;
        Map = map;
        Description = description;
    }

    public HookKey Key { get; }
    public string Name { get; set; }
    public ITypeSymbol? ReturnType { get; }
    public IReadOnlyList<HookParameter> Parameters { get; }
    public MapModel Map { get; }
    public string Description { get; }
    public bool IsVoid => ReturnType is null;
}

public enum ConstructionKind
{
    /// <summary>new T(args) { initializers }</summary>
    Constructor,
    /// <summary>A hand-written factory hook creates the instance.</summary>
    Factory,
    /// <summary>A hand-written conversion replaces the whole map.</summary>
    Convert,
    /// <summary>The destination cannot be created (abstract/interface without factory); only dispatch to includes.</summary>
    None,
}

public sealed class ComplexMapPlan
{
    public ConstructionKind Construction { get; set; } = ConstructionKind.Constructor;
    public IMethodSymbol? Constructor { get; set; }
    public List<MemberValue?> ConstructorArguments { get; } = [];
    public List<MemberPlan> Members { get; } = [];
    public List<PathAssignmentPlan> PathAssignments { get; } = [];
    public HookModel? Before { get; set; }
    public HookModel? After { get; set; }
    public HookModel? Factory { get; set; }
    public HookModel? Convert { get; set; }
    public List<string> Unmapped { get; } = [];
    public List<string> Ignored { get; } = [];

    /// <summary>All hooks used by the plan.</summary>
    public IEnumerable<HookModel> Hooks =>
        new[] { Before, After, Factory, Convert }.Where(h => h is not null)!
            .Concat(Members.SelectMany(m => new[] { m.Value?.Hook, m.Condition }))
            .Concat(ConstructorArguments.Select(a => a?.Hook))
            .Concat(PathAssignments.Select(p => p.Value.Hook))
            .Where(h => h is not null)
            .Cast<HookModel>()
            .Distinct();
}

/// <summary>A value for a destination member or constructor parameter.</summary>
public sealed class MemberValue
{
    private MemberValue(SourcePath? path, Conversion? conversion, HookModel? hook, string? rawExpression, ITypeSymbol type)
    {
        Path = path;
        Conversion = conversion;
        Hook = hook;
        RawExpression = rawExpression;
        Type = type;
    }

    public SourcePath? Path { get; }
    public Conversion? Conversion { get; }
    public HookModel? Hook { get; }
    public string? RawExpression { get; }
    public ITypeSymbol Type { get; }
    public string? NullSubstitute { get; set; }

    public static MemberValue FromPath(SourcePath path, Conversion conversion) => new(path, conversion, null, null, conversion.Destination);
    public static MemberValue FromHook(HookModel hook) => new(null, null, hook, null, hook.ReturnType!);
    public static MemberValue Raw(string expression, ITypeSymbol type) => new(null, null, null, expression, type);
}

public enum MemberPlacement
{
    /// <summary>Object initializer (or assignment statement in update methods).</summary>
    Initializer,
    /// <summary>Assignment statement after construction.</summary>
    Statement,
    /// <summary>Replace the contents of a get-only collection.</summary>
    FillCollection,
}

public sealed class MemberPlan
{
    public MemberPlan(DestinationMember destination, MemberValue value)
    {
        Destination = destination;
        Value = value;
    }

    public DestinationMember Destination { get; }
    public MemberValue Value { get; }
    public HookModel? Condition { get; set; }
    public MemberPlacement Placement { get; set; } = MemberPlacement.Initializer;
    public bool UseDestinationValue { get; set; }

    /// <summary>Nested map used when <see cref="UseDestinationValue"/> maps into the existing member value.</summary>
    public MapModel? NestedMap { get; set; }

    /// <summary>For collection members: conversion of a single element (used to fill existing collections).</summary>
    public CollectionConversion? Collection => Value.Conversion as CollectionConversion;
}

/// <summary>Assigns a nested destination path such as <c>Customer.Name</c>, creating intermediate objects.</summary>
public sealed class PathAssignmentPlan
{
    public PathAssignmentPlan(IReadOnlyList<DestinationMember> path, MemberValue value)
    {
        Path = path;
        Value = value;
    }

    public IReadOnlyList<DestinationMember> Path { get; }
    public MemberValue Value { get; }
    public string Display => string.Join(".", Path.Select(p => p.Name));
}

public sealed class EnumMapPlan
{
    public bool ByValue { get; set; }
    public List<(IFieldSymbol Source, IFieldSymbol Destination)> Cases { get; } = [];
    public List<IFieldSymbol> Unmatched { get; } = [];
}

/// <summary>A chain of member reads starting at the source parameter.</summary>
public sealed class SourcePath
{
    public SourcePath(IReadOnlyList<SourceMember> steps) => Steps = steps;

    public IReadOnlyList<SourceMember> Steps { get; }

    public static readonly SourcePath Root = new([]);

    public string Display => Steps.Count == 0 ? "source" : string.Join(".", Steps.Select(s => s.Kind == SourceMemberKind.Method ? s.Name + "()" : s.Name));

    public SourcePath Append(SourceMember member) => new([.. Steps, member]);
}
