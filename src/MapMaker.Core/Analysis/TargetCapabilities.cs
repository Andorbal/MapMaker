using MapMaker.Configuration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MapMaker.Analysis;

/// <summary>
/// What the generated code is allowed to use. Detected from the compilation(s) of the target project:
/// language features come from the language version, API usage is probed against the referenced framework,
/// so a netstandard2.0 or net48 project only gets code that compiles there.
/// When a project targets several frameworks the capabilities are the intersection of all of them.
/// </summary>
public sealed record TargetCapabilities
{
    public LanguageVersion LanguageVersion { get; init; } = LanguageVersion.CSharp7_3;
    public bool NullableReferenceTypes { get; init; }
    public bool ArgumentNullExceptionThrowIfNull { get; init; }
    public bool GenericEnumParse { get; init; }
    public bool ReferenceEqualityComparer { get; init; }
    public bool ImmutableCollections { get; init; }
    public bool EnumerableToHashSet { get; init; }
    public bool PreferCollectionExpressions { get; init; } = true;
    public bool PreferFileScopedNamespaces { get; init; } = true;
    public bool XmlDocs { get; init; } = true;

    /// <summary>Human readable description of the targets these capabilities were derived from.</summary>
    public string Description { get; init; } = "";

    public bool Supports(LanguageVersion version) => LanguageVersion >= version;

    public bool IsPatternNot => Supports(LanguageVersion.CSharp9);
    public bool TargetTypedNew => Supports(LanguageVersion.CSharp9);
    public bool ExtendedPartialMethods => Supports(LanguageVersion.CSharp9);
    public bool SwitchExpressions => Supports(LanguageVersion.CSharp8);
    public bool NullCoalescingAssignment => Supports(LanguageVersion.CSharp8);
    public bool FileScopedNamespaces => PreferFileScopedNamespaces && Supports(LanguageVersion.CSharp10);
    public bool CollectionExpressions => PreferCollectionExpressions && Supports(LanguageVersion.CSharp12);
    public bool NameofParameterInAttribute => Supports(LanguageVersion.CSharp11);

    /// <summary>Capabilities of a project compilation.</summary>
    public static TargetCapabilities FromCompilation(Compilation compilation, string? description = null)
    {
        var csharp = compilation as CSharpCompilation
            ?? throw new MapMakerException("Only C# projects are supported.");

        var argumentNull = compilation.GetTypeByMetadataName("System.ArgumentNullException");
        var enumType = compilation.GetSpecialType(SpecialType.System_Enum);
        var enumerable = compilation.GetTypeByMetadataName("System.Linq.Enumerable");

        return new TargetCapabilities
        {
            LanguageVersion = csharp.LanguageVersion,
            NullableReferenceTypes = csharp.Options.NullableContextOptions is NullableContextOptions.Enable,
            ArgumentNullExceptionThrowIfNull = HasStaticMethod(argumentNull, "ThrowIfNull", compilation),
            GenericEnumParse = enumType.GetMembers("Parse").OfType<IMethodSymbol>().Any(m => m.IsGenericMethod),
            ReferenceEqualityComparer = IsAccessible(compilation.GetTypeByMetadataName("System.Collections.Generic.ReferenceEqualityComparer"), compilation),
            ImmutableCollections = IsAccessible(compilation.GetTypeByMetadataName("System.Collections.Immutable.ImmutableArray"), compilation),
            EnumerableToHashSet = enumerable?.GetMembers("ToHashSet").Length > 0,
            Description = description ?? csharp.AssemblyName ?? "",
        };
    }

    private static bool HasStaticMethod(INamedTypeSymbol? type, string name, Compilation compilation) =>
        type is not null && type.GetMembers(name).OfType<IMethodSymbol>()
            .Any(m => m.IsStatic && compilation.IsSymbolAccessibleWithin(m, compilation.Assembly));

    private static bool IsAccessible(INamedTypeSymbol? type, Compilation compilation) =>
        type is not null && compilation.IsSymbolAccessibleWithin(type, compilation.Assembly);

    /// <summary>The most capable code that is valid for every one of the given targets.</summary>
    public static TargetCapabilities Intersect(IReadOnlyList<TargetCapabilities> all)
    {
        if (all.Count == 0) throw new ArgumentException("At least one target is required.", nameof(all));
        return all.Aggregate((a, b) => a with
        {
            LanguageVersion = (LanguageVersion)Math.Min((int)a.LanguageVersion, (int)b.LanguageVersion),
            NullableReferenceTypes = a.NullableReferenceTypes && b.NullableReferenceTypes,
            ArgumentNullExceptionThrowIfNull = a.ArgumentNullExceptionThrowIfNull && b.ArgumentNullExceptionThrowIfNull,
            GenericEnumParse = a.GenericEnumParse && b.GenericEnumParse,
            ReferenceEqualityComparer = a.ReferenceEqualityComparer && b.ReferenceEqualityComparer,
            ImmutableCollections = a.ImmutableCollections && b.ImmutableCollections,
            EnumerableToHashSet = a.EnumerableToHashSet && b.EnumerableToHashSet,
            Description = a.Description + ", " + b.Description,
        });
    }

    /// <summary>Capabilities assumed for a target framework moniker when no project compilation is available.</summary>
    public static TargetCapabilities ForTargetFramework(string tfm)
    {
        var t = tfm.Trim().ToLowerInvariant();
        if (t.StartsWith("netstandard", StringComparison.Ordinal))
        {
            var is21 = t.StartsWith("netstandard2.1", StringComparison.Ordinal);
            return new TargetCapabilities
            {
                LanguageVersion = is21 ? LanguageVersion.CSharp8 : LanguageVersion.CSharp7_3,
                GenericEnumParse = is21,
                EnumerableToHashSet = is21,
                Description = tfm,
            };
        }

        if (t.StartsWith("net4", StringComparison.Ordinal) || t.StartsWith("net3", StringComparison.Ordinal) || t.StartsWith("net2", StringComparison.Ordinal))
        {
            return new TargetCapabilities
            {
                LanguageVersion = LanguageVersion.CSharp7_3,
                EnumerableToHashSet = string.CompareOrdinal(t, "net472") >= 0,
                Description = tfm,
            };
        }

        // netX.Y (5+) and netcoreappX.Y
        var versionText = t.StartsWith("netcoreapp", StringComparison.Ordinal) ? t["netcoreapp".Length..] : t["net".Length..];
        var dash = versionText.IndexOf('-');
        if (dash >= 0) versionText = versionText[..dash];
        if (!Version.TryParse(versionText.Contains('.') ? versionText : versionText + ".0", out var version))
        {
            throw new MapMakerException($"Unrecognized target framework '{tfm}'.");
        }

        var lang = version.Major switch
        {
            >= 10 => LanguageVersion.CSharp14,
            9 => LanguageVersion.CSharp13,
            8 => LanguageVersion.CSharp12,
            7 => LanguageVersion.CSharp11,
            6 => LanguageVersion.CSharp10,
            5 => LanguageVersion.CSharp9,
            3 => LanguageVersion.CSharp8,
            _ => LanguageVersion.CSharp7_3,
        };
        return new TargetCapabilities
        {
            LanguageVersion = lang,
            NullableReferenceTypes = version.Major >= 6,
            ArgumentNullExceptionThrowIfNull = version.Major >= 6,
            GenericEnumParse = version.Major >= 3 || (version.Major == 2 && version.Minor >= 0 && t.StartsWith("netcoreapp", StringComparison.Ordinal)),
            ReferenceEqualityComparer = version.Major >= 5,
            ImmutableCollections = version.Major >= 5,
            EnumerableToHashSet = true,
            Description = tfm,
        };
    }

    /// <summary>Applies the user's <see cref="CodeGenConfig"/> on top of detected capabilities.</summary>
    public TargetCapabilities Apply(CodeGenConfig? config)
    {
        if (config is null) return this;
        var result = this;
        if (config.LangVersion is { Length: > 0 } lv)
        {
            if (!LanguageVersionFacts.TryParse(lv, out var parsed))
            {
                throw new MapMakerException($"Unrecognized langVersion '{lv}'.");
            }
            parsed = parsed.MapSpecifiedToEffectiveVersion();
            if (parsed < result.LanguageVersion) result = result with { LanguageVersion = parsed };
        }
        if (config.Nullable is { } nullable) result = result with { NullableReferenceTypes = nullable };
        if (config.CollectionExpressions is { } ce) result = result with { PreferCollectionExpressions = ce };
        if (config.FileScopedNamespaces is { } fsn) result = result with { PreferFileScopedNamespaces = fsn };
        if (config.XmlDocs is { } docs) result = result with { XmlDocs = docs };
        if (!result.Supports(LanguageVersion.CSharp8)) result = result with { NullableReferenceTypes = false };
        if (result.LanguageVersion < LanguageVersion.CSharp7_3)
        {
            throw new MapMakerException($"C# {result.LanguageVersion.ToDisplayString()} is not supported; the minimum is C# 7.3.");
        }
        return result;
    }
}
