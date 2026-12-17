using System.Text.Json.Serialization;

namespace MapMaker.Configuration;

/// <summary>
/// Root of a <c>mapmaker.json</c> file. The configuration is the persistent description of which
/// maps exist and how they deviate from the conventions; everything else is derived from the types.
/// </summary>
public sealed class MapMakerConfig
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    /// <summary>Path (relative to the config file) of the project whose types are mapped and that receives the generated code.</summary>
    public string? Project { get; set; }

    /// <summary>
    /// Compiled assemblies to read types from when no project is given (or the project cannot be loaded).
    /// Paths are relative to the config file.
    /// </summary>
    public List<string>? Assemblies { get; set; }

    /// <summary>Folder (relative to the config file) that receives the generated and customization files.</summary>
    public string Output { get; set; } = "Mapping";

    /// <summary>Default namespace for mapper classes.</summary>
    public string? Namespace { get; set; }

    /// <summary>Overrides for the code generation target. Normally detected from the project.</summary>
    public CodeGenConfig? CodeGen { get; set; }

    /// <summary>Default behavior options for every map.</summary>
    public MapOptions? Defaults { get; set; }

    public List<MapperConfig> Mappers { get; set; } = [];
}

/// <summary>Code generation target overrides.</summary>
public sealed class CodeGenConfig
{
    /// <summary>
    /// Highest C# language version the generated code may use, e.g. <c>"7.3"</c>, <c>"12"</c>, <c>"latest"</c>.
    /// The effective version is the lower of this and what the project allows.
    /// </summary>
    public string? LangVersion { get; set; }

    /// <summary>
    /// Target framework(s) to assume when they cannot be detected (assembly mode), e.g. <c>"net48"</c>,
    /// <c>"netstandard2.0"</c>, <c>"net8.0"</c>. In project mode this selects a single target framework.
    /// </summary>
    public string? TargetFramework { get; set; }

    /// <summary>Force nullable reference type annotations on or off in generated code.</summary>
    public bool? Nullable { get; set; }

    /// <summary>Use C# 12 collection expressions where the language allows. Default: true.</summary>
    public bool? CollectionExpressions { get; set; }

    /// <summary>Use file-scoped namespaces where the language allows. Default: true.</summary>
    public bool? FileScopedNamespaces { get; set; }

    /// <summary>Emit XML documentation comments on generated methods. Default: true.</summary>
    public bool? XmlDocs { get; set; }
}

/// <summary>A generated static partial class holding a group of maps.</summary>
public sealed class MapperConfig
{
    /// <summary>Name of the generated static partial class.</summary>
    public string Class { get; set; } = "";

    /// <summary>Namespace of the class. Defaults to <see cref="MapMakerConfig.Namespace"/>.</summary>
    public string? Namespace { get; set; }

    /// <summary><c>public</c> (default) or <c>internal</c>.</summary>
    public string? Accessibility { get; set; }

    /// <summary>Option overrides for every map in this mapper.</summary>
    public MapOptions? Options { get; set; }

    public List<MapDefinition> Maps { get; set; } = [];
}

/// <summary>A single source to destination map.</summary>
public sealed class MapDefinition
{
    /// <summary>Source type, as a C# type name (e.g. <c>MyApp.Domain.Order</c> or <c>Order</c> if unique).</summary>
    public string Source { get; set; } = "";

    /// <summary>Destination type, as a C# type name.</summary>
    public string Destination { get; set; } = "";

    /// <summary>Name of the method creating a new destination. Default: <c>To{Destination}</c>.</summary>
    public string? MethodName { get; set; }

    /// <summary>Name of the method copying into an existing destination. Default: <c>MapTo</c>.</summary>
    public string? UpdateMethodName { get; set; }

    /// <summary>
    /// Which methods to generate: <c>create</c> (new destination), <c>update</c> (copy into an existing destination),
    /// <c>projection</c> (an expression usable with IQueryable), <c>collection</c> (list helper). Default: create.
    /// </summary>
    public List<string>? Methods { get; set; }

    /// <summary>Per destination member configuration. Keys are destination member names, or dotted paths for nested members.</summary>
    public Dictionary<string, MemberConfig>? Members { get; set; }

    /// <summary>Generate a <c>partial void BeforeMap(source, destination)</c> hook called before members are copied.</summary>
    public bool? BeforeMap { get; set; }

    /// <summary>Generate a <c>partial void AfterMap(source, destination)</c> hook called after members are copied.</summary>
    public bool? AfterMap { get; set; }

    /// <summary>Construct the destination with a hand-written factory method instead of a constructor.</summary>
    public bool? ConstructUsing { get; set; }

    /// <summary>Replace the whole map with a hand-written conversion method. Members are not mapped.</summary>
    public bool? ConvertUsing { get; set; }

    /// <summary>Also generate the reverse map (destination to source) using the same conventions.</summary>
    public bool? Reverse { get; set; }

    /// <summary>Source members whose own members are matched against destination members (AutoMapper IncludeMembers).</summary>
    public List<string>? IncludeMembers { get; set; }

    /// <summary>Derived type maps dispatched to when the runtime source type matches (polymorphic mapping).</summary>
    public List<TypePair>? Include { get; set; }

    /// <summary>Include every configured map whose source and destination derive from this map's types.</summary>
    public bool? IncludeAllDerived { get; set; }

    /// <summary>A base map whose member configuration is inherited by this map.</summary>
    public TypePair? IncludeBase { get; set; }

    /// <summary>Option overrides for this map.</summary>
    public MapOptions? Options { get; set; }

    /// <summary>Free-form note carried along (e.g. where an imported map came from). Not used for generation.</summary>
    public string? Comment { get; set; }
}

public sealed class TypePair
{
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
}

/// <summary>Configuration for one destination member.</summary>
public sealed class MemberConfig
{
    /// <summary>Do not map this member.</summary>
    public bool? Ignore { get; set; }

    /// <summary>Dotted source member path to read from, e.g. <c>Customer.Address.City</c>.</summary>
    public string? From { get; set; }

    /// <summary>The value is produced by a hand-written resolver method in the customization file.</summary>
    public bool? Custom { get; set; }

    /// <summary>Name of the hand-written method (for <see cref="Custom"/> and <see cref="Condition"/>). Defaults are derived from the member name.</summary>
    public string? Method { get; set; }

    /// <summary>The member is only assigned when a hand-written predicate returns true.</summary>
    public bool? Condition { get; set; }

    /// <summary>C# expression used when the source value is null, e.g. <c>"\"(none)\""</c>.</summary>
    public string? NullSubstitute { get; set; }

    /// <summary>When copying into an existing destination, map into the existing member value instead of replacing it.</summary>
    public bool? UseDestinationValue { get; set; }

    /// <summary>Free-form note carried along. Not used for generation.</summary>
    public string? Comment { get; set; }
}

/// <summary>Behavior options. Every property is optional; unset values inherit from the enclosing level.</summary>
public sealed class MapOptions
{
    /// <summary>What to do with destination members that have no source: <c>warn</c> (default), <c>error</c>, <c>ignore</c>.</summary>
    public UnmappedMemberHandling? UnmappedMembers { get; set; }

    /// <summary>What a null source collection becomes: <c>empty</c> (default, like AutoMapper) or <c>null</c>.</summary>
    public NullCollectionHandling? NullCollections { get; set; }

    /// <summary>Automatically create maps for nested complex types that are not configured. Default: true.</summary>
    public bool? AutoNestedMaps { get; set; }

    /// <summary>Match <c>CustomerName</c> to <c>Customer.Name</c>. Default: true.</summary>
    public bool? Flattening { get; set; }

    /// <summary>Fill nested destination objects from prefixed source members (<c>Customer.Name</c> from <c>CustomerName</c>). Default: false (true for reverse maps).</summary>
    public bool? Unflattening { get; set; }

    /// <summary>Match <c>GetTotal()</c> methods to a <c>Total</c> member. Default: true.</summary>
    public bool? GetMethods { get; set; }

    /// <summary>How enums are converted to other enums: <c>byName</c> (default) or <c>byValue</c>.</summary>
    public EnumMappingStrategy? EnumMapping { get; set; }

    /// <summary>Convert any source type to a string destination with ToString(). Default: true.</summary>
    public bool? ToStringConversion { get; set; }

    /// <summary>
    /// How collection members are handled when copying into an existing destination:
    /// <c>clearAndAdd</c> (default, like AutoMapper; keeps the existing collection instance) or <c>replace</c>.
    /// </summary>
    public CollectionUpdateHandling? CollectionUpdate { get; set; }

    /// <summary>
    /// Track already-mapped instances so cyclic object graphs map without stack overflows.
    /// Default: automatic, i.e. enabled for maps whose types form a cycle (like AutoMapper).
    /// </summary>
    public bool? PreserveReferences { get; set; }

    public static MapOptions Merge(params MapOptions?[] levels)
    {
        // Later levels win.
        var r = new MapOptions();
        foreach (var o in levels)
        {
            if (o is null) continue;
            r.UnmappedMembers = o.UnmappedMembers ?? r.UnmappedMembers;
            r.NullCollections = o.NullCollections ?? r.NullCollections;
            r.AutoNestedMaps = o.AutoNestedMaps ?? r.AutoNestedMaps;
            r.Flattening = o.Flattening ?? r.Flattening;
            r.Unflattening = o.Unflattening ?? r.Unflattening;
            r.GetMethods = o.GetMethods ?? r.GetMethods;
            r.EnumMapping = o.EnumMapping ?? r.EnumMapping;
            r.ToStringConversion = o.ToStringConversion ?? r.ToStringConversion;
            r.CollectionUpdate = o.CollectionUpdate ?? r.CollectionUpdate;
            r.PreserveReferences = o.PreserveReferences ?? r.PreserveReferences;
        }
        return r;
    }

    public EffectiveOptions Resolve() => new(
        UnmappedMembers ?? UnmappedMemberHandling.Warn,
        NullCollections ?? NullCollectionHandling.Empty,
        AutoNestedMaps ?? true,
        Flattening ?? true,
        Unflattening ?? false,
        GetMethods ?? true,
        EnumMapping ?? EnumMappingStrategy.ByName,
        ToStringConversion ?? true,
        CollectionUpdate ?? CollectionUpdateHandling.ClearAndAdd,
        PreserveReferences);
}

public sealed record EffectiveOptions(
    UnmappedMemberHandling UnmappedMembers,
    NullCollectionHandling NullCollections,
    bool AutoNestedMaps,
    bool Flattening,
    bool Unflattening,
    bool GetMethods,
    EnumMappingStrategy EnumMapping,
    bool ToStringConversion,
    CollectionUpdateHandling CollectionUpdate,
    bool? PreserveReferences);

public enum UnmappedMemberHandling { Warn, Error, Ignore }

public enum NullCollectionHandling { Empty, Null }

public enum EnumMappingStrategy { ByName, ByValue }

public enum CollectionUpdateHandling { ClearAndAdd, Replace }

public static class MapMethodKinds
{
    public const string Create = "create";
    public const string Update = "update";
    public const string Projection = "projection";
    public const string Collection = "collection";

    public static readonly string[] All = [Create, Update, Projection, Collection];
}
