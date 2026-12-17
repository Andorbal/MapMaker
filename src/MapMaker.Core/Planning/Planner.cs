using System.Text;
using MapMaker.Analysis;
using MapMaker.Configuration;
using MapMaker.Emit;
using MapMaker.Engine;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MapMaker.Planning;

/// <summary>
/// Turns the configuration into a set of planned maps: which destination member gets which source value,
/// how values are converted, which nested maps are needed and which hand-written hooks exist.
/// </summary>
public sealed class Planner
{
    private readonly Compilation _compilation;
    private readonly MapMakerConfig _config;
    private readonly List<MapDiagnostic> _diagnostics;
    private readonly TypeFacts _facts;
    private readonly TypeResolver _resolver;
    private readonly NullRules _nulls;
    private readonly Dictionary<(ITypeSymbol, ITypeSymbol), MapModel> _maps = new(PairComparer.Instance);
    private readonly List<MapModel> _ordered = [];
    private readonly Queue<(MapModel Map, RenderMode Mode)> _work = new();
    private readonly List<MapperClassModel> _classes = [];

    public Planner(Compilation compilation, MapMakerConfig config, TargetCapabilities capabilities, List<MapDiagnostic> diagnostics)
    {
        _compilation = compilation;
        _config = config;
        _diagnostics = diagnostics;
        _facts = new TypeFacts(compilation);
        _resolver = new TypeResolver(compilation);
        _nulls = new NullRules(capabilities.NullableReferenceTypes);
    }

    public IReadOnlyList<MapperClassModel> Classes => _classes;
    public IReadOnlyList<MapModel> Maps => _ordered;
    public NullRules Nulls => _nulls;
    public TypeFacts Facts => _facts;

    public void Plan()
    {
        RegisterConfiguredMaps();
        ResolveIncludes();
        while (_work.Count > 0)
        {
            var (map, mode) = _work.Dequeue();
            PlanMap(map, mode);
        }
        ResolveReferenceTracking();
        AssignUniqueNames();
    }

    // ---------------------------------------------------------------- registration

    private void RegisterConfiguredMaps()
    {
        foreach (var mapperConfig in _config.Mappers)
        {
            if (string.IsNullOrWhiteSpace(mapperConfig.Class) || !SyntaxFacts.IsValidIdentifier(mapperConfig.Class))
            {
                Report(DiagnosticIds.InvalidConfiguration, Severity.Error, $"Mapper class name '{mapperConfig.Class}' is not a valid identifier.");
                continue;
            }

            var cls = _classes.FirstOrDefault(c => c.Name == mapperConfig.Class && c.Namespace == (mapperConfig.Namespace ?? _config.Namespace ?? ""));
            if (cls is null)
            {
                var accessibility = mapperConfig.Accessibility?.Trim().ToLowerInvariant() ?? "public";
                if (accessibility is not ("public" or "internal"))
                {
                    Report(DiagnosticIds.InvalidConfiguration, Severity.Error, $"Mapper '{mapperConfig.Class}': accessibility must be 'public' or 'internal'.");
                    accessibility = "public";
                }
                cls = new MapperClassModel(mapperConfig.Class, mapperConfig.Namespace ?? _config.Namespace ?? "", accessibility, mapperConfig.Options);
                _classes.Add(cls);
            }

            foreach (var def in mapperConfig.Maps)
            {
                var label = $"{def.Source} -> {def.Destination}";
                if (!_resolver.TryResolve(def.Source, out var source, out var error) || !_resolver.TryResolve(def.Destination, out var destination, out error))
                {
                    Report(DiagnosticIds.TypeNotFound, Severity.Error, error!, label);
                    continue;
                }

                var options = MapOptions.Merge(_config.Defaults, mapperConfig.Options, def.Options).Resolve();
                var model = Register(Strip(source!), Strip(destination!), cls, def, options, isExplicit: true);
                if (model is null) continue;

                var methods = def.Methods ?? [MapMethodKinds.Create];
                foreach (var m in methods)
                {
                    if (!MapMethodKinds.All.Contains(m, StringComparer.OrdinalIgnoreCase))
                    {
                        Report(DiagnosticIds.InvalidConfiguration, Severity.Error, $"Unknown method kind '{m}'. Use one of: {string.Join(", ", MapMethodKinds.All)}.", model.Id);
                    }
                }
                model.GenerateCreate = methods.Contains(MapMethodKinds.Create, StringComparer.OrdinalIgnoreCase) || methods.Contains(MapMethodKinds.Collection, StringComparer.OrdinalIgnoreCase);
                model.GenerateUpdate = methods.Contains(MapMethodKinds.Update, StringComparer.OrdinalIgnoreCase);
                model.GenerateProjection = methods.Contains(MapMethodKinds.Projection, StringComparer.OrdinalIgnoreCase);
                model.GenerateCollection = methods.Contains(MapMethodKinds.Collection, StringComparer.OrdinalIgnoreCase);

                if (def.Reverse == true)
                {
                    var reverseDef = BuildReverseDefinition(def, model);
                    var reverseOptions = MapOptions.Merge(_config.Defaults, mapperConfig.Options, new MapOptions { Unflattening = true }, def.Options).Resolve();
                    var reverse = Register(model.Destination, model.Source, cls, reverseDef, reverseOptions, isExplicit: true);
                    if (reverse is not null)
                    {
                        reverse.ReverseOf = model;
                        reverse.GenerateCreate = true;
                        reverse.GenerateUpdate = model.GenerateUpdate;
                        reverse.GenerateCollection = model.GenerateCollection;
                    }
                }
            }
        }
    }

    private static ITypeSymbol Strip(ITypeSymbol type) => type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);

    private MapModel? Register(ITypeSymbol source, ITypeSymbol destination, MapperClassModel owner, MapDefinition def, EffectiveOptions options, bool isExplicit)
    {
        if (_maps.TryGetValue((source, destination), out var existing))
        {
            Report(DiagnosticIds.DuplicateMap, Severity.Error,
                $"The map {MapModel.Display(source)} -> {MapModel.Display(destination)} is configured more than once (also in {existing.Owner.Name}).", existing.Id);
            return null;
        }

        if (TypeFacts.IsScalar(destination) && !TypeFacts.IsEnum(destination) && def.ConvertUsing != true)
        {
            Report(DiagnosticIds.InvalidConfiguration, Severity.Error,
                $"{MapModel.Display(destination)} is not a complex type; maps to it need 'convertUsing': true.", $"{MapModel.Display(source)} -> {MapModel.Display(destination)}");
            return null;
        }

        var model = new MapModel(source, destination, owner, def, options, isExplicit)
        {
            CreateMethodName = def.MethodName ?? "To" + TypeNamer.IdentifierFor(destination),
            UpdateMethodName = def.UpdateMethodName ?? "MapTo",
            ProjectionName = TypeNamer.IdentifierFor(destination) + "Projection",
            CollectionMethodName = "To" + TypeNamer.IdentifierFor(destination) + "List",
        };
        if (def.MethodName is { } name && !SyntaxFacts.IsValidIdentifier(name))
        {
            Report(DiagnosticIds.InvalidConfiguration, Severity.Error, $"Method name '{name}' is not a valid identifier.", model.Id);
        }
        _maps[(source, destination)] = model;
        _ordered.Add(model);
        owner.Maps.Add(model);
        _work.Enqueue((model, RenderMode.Runtime));
        return model;
    }

    /// <summary>Gets the map for a type pair, creating it automatically when allowed.</summary>
    private MapModel? GetOrCreateNestedMap(ITypeSymbol source, ITypeSymbol destination, MapModel requester, bool isEnum)
    {
        source = Strip(source);
        destination = Strip(destination);
        if (_maps.TryGetValue((source, destination), out var existing)) return existing;
        if (!isEnum && !requester.Options.AutoNestedMaps) return null;

        var def = new MapDefinition { Source = MapModel.Display(source), Destination = MapModel.Display(destination) };
        var model = Register(source, destination, requester.Owner, def, requester.Options with { PreserveReferences = requester.Options.PreserveReferences }, isExplicit: false);
        if (model is not null)
        {
            model.RequestedBy = requester;
            model.GenerateCreate = true;
        }
        return model;
    }

    private MapDefinition BuildReverseDefinition(MapDefinition def, MapModel forward)
    {
        var reverse = new MapDefinition
        {
            Source = def.Destination,
            Destination = def.Source,
            Comment = "Reverse of " + forward.Id,
        };
        if (def.Members is null) return reverse;

        foreach (var (member, cfg) in def.Members)
        {
            if (cfg.From is not { Length: > 0 } from || member.Contains('.')) continue;
            reverse.Members ??= new Dictionary<string, MemberConfig>(StringComparer.OrdinalIgnoreCase);
            // Destination member X read from path A.B becomes: destination path A.B read from X.
            var path = from.Replace("()", "", StringComparison.Ordinal);
            if (path.Split('.').Any(s => s.StartsWith("Get", StringComparison.Ordinal) && FindMethodOnly(forward.Source, s))) continue;
            reverse.Members[path] = new MemberConfig { From = member };
        }
        return reverse;
    }

    private bool FindMethodOnly(ITypeSymbol type, string name) =>
        _facts.GetSourceMembers(type).Any(m => m.Kind == SourceMemberKind.Method && m.Name == name);

    private void ResolveIncludes()
    {
        var explicitMaps = _ordered.Where(m => m.IsExplicit).ToList();
        foreach (var map in explicitMaps)
        {
            var def = map.Definition;
            if (def.Include is { } includes)
            {
                foreach (var pair in includes)
                {
                    if (!_resolver.TryResolve(pair.Source, out var s, out var error) || !_resolver.TryResolve(pair.Destination, out var d, out error))
                    {
                        Report(DiagnosticIds.TypeNotFound, Severity.Error, error!, map.Id);
                        continue;
                    }
                    var derived = GetOrCreateNestedMap(s!, d!, map, isEnum: false)
                        ?? Register(Strip(s!), Strip(d!), map.Owner, new MapDefinition { Source = pair.Source, Destination = pair.Destination }, map.Options, isExplicit: false);
                    AddInclude(map, derived);
                }
            }

            if (def.IncludeAllDerived == true)
            {
                foreach (var other in explicitMaps)
                {
                    if (other == map) continue;
                    if (InheritsFrom(other.Source, map.Source) && InheritsFrom(other.Destination, map.Destination))
                    {
                        AddInclude(map, other);
                    }
                }
            }

            if (def.IncludeBase is { } basePair)
            {
                if (!_resolver.TryResolve(basePair.Source, out var bs, out var error) || !_resolver.TryResolve(basePair.Destination, out var bd, out error))
                {
                    Report(DiagnosticIds.TypeNotFound, Severity.Error, error!, map.Id);
                    continue;
                }
                if (!_maps.TryGetValue((Strip(bs!), Strip(bd!)), out var baseMap))
                {
                    Report(DiagnosticIds.InvalidConfiguration, Severity.Error, $"includeBase refers to {basePair.Source} -> {basePair.Destination}, which is not configured.", map.Id);
                    continue;
                }
                AddInclude(baseMap, map);
            }
        }

        foreach (var map in _ordered)
        {
            // Most derived source types first so the switch picks the most specific map.
            var sorted = map.Includes.OrderByDescending(i => Depth(i.Source)).ToList();
            map.Includes.Clear();
            map.Includes.AddRange(sorted);
        }
    }

    private void AddInclude(MapModel baseMap, MapModel? derived)
    {
        if (derived is null || baseMap.Includes.Contains(derived)) return;
        if (!InheritsFrom(derived.Source, baseMap.Source) || !InheritsFrom(derived.Destination, baseMap.Destination))
        {
            Report(DiagnosticIds.InvalidConfiguration, Severity.Error,
                $"Included map {derived.Id} must have a source deriving from {MapModel.Display(baseMap.Source)} and a destination deriving from {MapModel.Display(baseMap.Destination)}.", baseMap.Id);
            return;
        }
        baseMap.Includes.Add(derived);
    }

    private static bool InheritsFrom(ITypeSymbol type, ITypeSymbol baseType)
    {
        if (SymbolEqualityComparer.Default.Equals(type, baseType)) return false;
        for (var t = type.BaseType; t is not null; t = t.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(t, baseType)) return true;
        }
        return type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, baseType));
    }

    private static int Depth(ITypeSymbol type)
    {
        var depth = 0;
        for (var t = type.BaseType; t is not null; t = t.BaseType) depth++;
        return depth;
    }

    // ---------------------------------------------------------------- planning

    private void PlanMap(MapModel map, RenderMode mode)
    {
        if (map.Kind == MapKind.Enum)
        {
            if (map.EnumPlan is null) map.EnumPlan = PlanEnum(map);
            return;
        }

        if (mode == RenderMode.Runtime)
        {
            if (map.Plan is not null) return;
            map.Plan = PlanComplex(map, RenderMode.Runtime);
            if (map.GenerateProjection && map.ProjectionPlan is null) _work.Enqueue((map, RenderMode.Projection));
        }
        else
        {
            if (map.ProjectionPlan is not null) return;
            map.ProjectionPlan = PlanComplex(map, RenderMode.Projection);
            foreach (var nested in map.ProjectionPlan.Members.Select(m => m.Value.Conversion).Concat(map.ProjectionPlan.ConstructorArguments.Select(a => a?.Conversion))
                         .Where(c => c is not null).SelectMany(c => c!.Maps).Distinct())
            {
                if (nested.Kind == MapKind.Complex && nested.ProjectionPlan is null) _work.Enqueue((nested, RenderMode.Projection));
            }
        }
    }

    private EnumMapPlan PlanEnum(MapModel map)
    {
        var plan = new EnumMapPlan();
        var flags = HasFlags(map.Source) || HasFlags(map.Destination);
        if (map.Options.EnumMapping == EnumMappingStrategy.ByValue || flags)
        {
            plan.ByValue = true;
            if (flags && map.Options.EnumMapping == EnumMappingStrategy.ByName)
            {
                Report(DiagnosticIds.EnumMemberUnmatched, Severity.Info, "Flags enums are converted by value.", map.Id);
            }
            return plan;
        }

        var destFields = map.Destination.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).ToList();
        var seenValues = new HashSet<object?>();
        foreach (var field in map.Source.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue))
        {
            if (!seenValues.Add(field.ConstantValue)) continue; // aliases share a case label
            var match = destFields.FirstOrDefault(d => d.Name == field.Name)
                ?? destFields.FirstOrDefault(d => string.Equals(d.Name, field.Name, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                plan.Unmatched.Add(field);
                Report(DiagnosticIds.EnumMemberUnmatched, Severity.Warning,
                    $"{map.Source.Name}.{field.Name} has no member with the same name in {map.Destination.Name}; mapping it throws ArgumentOutOfRangeException.", map.Id);
                continue;
            }
            plan.Cases.Add((field, match));
        }
        return plan;
    }

    private static bool HasFlags(ITypeSymbol type) =>
        type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.FlagsAttribute");

    private sealed class MemberConfigs
    {
        private readonly Dictionary<string, MemberConfig> _byName;
        private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);

        public MemberConfigs(Dictionary<string, MemberConfig>? members)
        {
            _byName = new Dictionary<string, MemberConfig>(members ?? [], StringComparer.OrdinalIgnoreCase);
        }

        public MemberConfig? Get(string name)
        {
            if (!_byName.TryGetValue(name, out var cfg)) return null;
            _used.Add(name);
            return cfg;
        }

        public IEnumerable<KeyValuePair<string, MemberConfig>> Paths => _byName.Where(kv => kv.Key.Contains('.'));

        public IEnumerable<string> Unused => _byName.Keys.Where(k => !k.Contains('.') && !_used.Contains(k));
    }

    /// <summary>The definition with member configuration inherited through includeBase merged in.</summary>
    private Dictionary<string, MemberConfig> EffectiveMembers(MapModel map)
    {
        var result = new Dictionary<string, MemberConfig>(StringComparer.OrdinalIgnoreCase);
        var chain = new List<MapModel>();
        for (var m = map; m is not null && chain.Count < 16; m = BaseMapOf(m)) chain.Insert(0, m);
        foreach (var m in chain)
        {
            if (m.Definition.Members is null) continue;
            foreach (var (k, v) in m.Definition.Members) result[k] = v;
        }
        return result;
    }

    private MapModel? BaseMapOf(MapModel map) => _ordered.FirstOrDefault(m => m.Includes.Contains(map));

    private ComplexMapPlan PlanComplex(MapModel map, RenderMode mode)
    {
        var plan = new ComplexMapPlan();
        var def = map.Definition;
        var configs = new MemberConfigs(EffectiveMembers(map));
        var destination = map.Destination;

        if (def.ConvertUsing == true)
        {
            if (mode == RenderMode.Projection)
            {
                Report(DiagnosticIds.ProjectionUnsupported, Severity.Error, "Maps with convertUsing cannot be projected.", map.Id);
            }
            plan.Construction = ConstructionKind.Convert;
            plan.Convert = Hook(map, HookKind.Convert, null, "ConvertTo" + TypeNamer.IdentifierFor(destination), destination,
                [new HookParameter(map.Source, "source")], $"Converts {MapModel.Display(map.Source)} to {MapModel.Display(destination)} (replaces the generated map).");
            return plan;
        }

        // ---- construction
        var coveredByConstructor = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (def.ConstructUsing == true)
        {
            if (mode == RenderMode.Projection)
            {
                Report(DiagnosticIds.ProjectionUnsupported, Severity.Error, "Maps with constructUsing cannot be projected.", map.Id);
            }
            plan.Construction = ConstructionKind.Factory;
            plan.Factory = Hook(map, HookKind.Construct, null, "Create" + TypeNamer.IdentifierFor(destination), destination,
                [new HookParameter(map.Source, "source")], $"Creates the {MapModel.Display(destination)} instance that members are copied into.");
        }
        else if (destination.IsAbstract || destination.TypeKind == TypeKind.Interface)
        {
            plan.Construction = ConstructionKind.None;
            if (map.Includes.Count == 0)
            {
                Report(DiagnosticIds.AbstractDestination, Severity.Error,
                    $"{MapModel.Display(destination)} is abstract; configure 'include' maps for derived types or 'constructUsing'.", map.Id);
            }
        }
        else
        {
            ChooseConstructor(map, plan, configs, mode, coveredByConstructor);
        }

        // ---- members
        foreach (var member in _facts.GetDestinationMembers(destination))
        {
            if (coveredByConstructor.Contains(member.Name)) continue;
            var cfg = configs.Get(member.Name);

            if (member.WriteKind == DestinationWriteKind.ReadOnly)
            {
                if (cfg is not null && cfg.Ignore != true)
                {
                    Report(DiagnosticIds.MemberSkipped, Severity.Warning, "The member is read-only and cannot be mapped.", map.Id, member.Name);
                }
                continue;
            }

            if (cfg?.Ignore == true)
            {
                plan.Ignored.Add(member.Name);
                continue;
            }

            if (mode == RenderMode.Projection && member.WriteKind == DestinationWriteKind.FillCollection)
            {
                Report(DiagnosticIds.ProjectionUnsupported, Severity.Info, "Get-only collections cannot be filled in a projection; the member is skipped.", map.Id, member.Name);
                continue;
            }

            var value = ResolveValue(map, member.Name, member.Type, cfg, mode);
            if (value is null)
            {
                if (cfg?.From is null && cfg?.Custom != true)
                {
                    if (member.IsRequired)
                    {
                        Report(DiagnosticIds.UnmappedMember, Severity.Error,
                            $"Required member has no matching source member; configure 'from', 'custom' or a constructor.", map.Id, member.Name);
                    }
                    if (mode == RenderMode.Runtime) plan.Unmapped.Add(member.Name);
                }
                continue;
            }

            var memberPlan = new MemberPlan(member, value)
            {
                Placement = member.WriteKind == DestinationWriteKind.FillCollection ? MemberPlacement.FillCollection : MemberPlacement.Initializer,
            };

            if (cfg?.Condition == true)
            {
                if (mode == RenderMode.Projection)
                {
                    Report(DiagnosticIds.ProjectionUnsupported, Severity.Warning, "Conditions are ignored in projections.", map.Id, member.Name);
                }
                else if (member.WriteKind == DestinationWriteKind.InitOnly)
                {
                    Report(DiagnosticIds.InvalidConfiguration, Severity.Error, "A condition cannot be applied to an init-only member.", map.Id, member.Name);
                }
                else
                {
                    memberPlan.Condition = Hook(map, HookKind.Condition, member.Name, "ShouldMap" + TypeNamer.IdentifierFor(destination) + member.Name,
                        _compilation.GetSpecialType(SpecialType.System_Boolean), [new HookParameter(map.Source, "source")],
                        $"Decides whether {MapModel.Display(destination)}.{member.Name} is assigned.");
                    if (memberPlan.Placement == MemberPlacement.Initializer) memberPlan.Placement = MemberPlacement.Statement;
                }
            }

            if (cfg?.UseDestinationValue == true && mode == RenderMode.Runtime)
            {
                memberPlan.UseDestinationValue = true;
                if (value.Conversion is MapCallConversion { Map.Kind: MapKind.Complex } call)
                {
                    memberPlan.NestedMap = call.Map;
                    call.Map.GenerateUpdate = true;
                }
            }

            plan.Members.Add(memberPlan);
        }

        foreach (var unused in configs.Unused)
        {
            if (!coveredByConstructor.Contains(unused))
            {
                Report(DiagnosticIds.UnknownMember, Severity.Error, $"'{unused}' is not a writable member or constructor parameter of {MapModel.Display(destination)}.", map.Id, unused);
            }
        }

        if (mode == RenderMode.Runtime)
        {
            foreach (var (path, cfg) in configs.Paths)
            {
                if (cfg.Ignore == true) continue;
                PlanPathAssignment(map, plan, path, cfg);
            }

            if (map.Options.Unflattening && plan.Unmapped.Count > 0)
            {
                PlanUnflattening(map, plan);
            }

            if (def.BeforeMap == true)
            {
                plan.Before = Hook(map, HookKind.BeforeMap, null, "BeforeMap", null,
                    [new HookParameter(map.Source, "source"), new HookParameter(destination, "destination")], "Runs after the destination is created and before members are copied.");
            }
            if (def.AfterMap == true)
            {
                plan.After = Hook(map, HookKind.AfterMap, null, "AfterMap", null,
                    [new HookParameter(map.Source, "source"), new HookParameter(destination, "destination")], "Runs after all members are copied.");
            }

            ReportUnmapped(map, plan);
        }
        else if (def.BeforeMap == true || def.AfterMap == true)
        {
            Report(DiagnosticIds.ProjectionUnsupported, Severity.Info, "BeforeMap/AfterMap hooks do not run in projections.", map.Id);
        }

        return plan;
    }

    private void ReportUnmapped(MapModel map, ComplexMapPlan plan)
    {
        if (plan.Unmapped.Count == 0) return;
        var severity = map.Options.UnmappedMembers switch
        {
            UnmappedMemberHandling.Error => Severity.Error,
            UnmappedMemberHandling.Ignore => Severity.Info,
            _ => Severity.Warning,
        };
        foreach (var name in plan.Unmapped)
        {
            if (map.Options.UnmappedMembers == UnmappedMemberHandling.Ignore) continue;
            Report(DiagnosticIds.UnmappedMember, severity,
                $"No source member found; add \"{name}\": {{ \"ignore\": true }} or {{ \"from\": \"...\" }} to the map's members.", map.Id, name);
        }
    }

    private void ChooseConstructor(MapModel map, ComplexMapPlan plan, MemberConfigs configs, RenderMode mode, HashSet<string> covered)
    {
        var destination = (INamedTypeSymbol)map.Destination;
        var constructors = destination.InstanceConstructors
            .Where(c => _facts.IsAccessible(c))
            .Where(c => !(c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, destination)))
            .OrderByDescending(c => c.Parameters.Length)
            .ToList();

        if (constructors.Count == 0)
        {
            if (destination.IsValueType)
            {
                plan.Constructor = null; // default struct constructor
                return;
            }
            Report(DiagnosticIds.NoConstructor, Severity.Error, $"{MapModel.Display(destination)} has no accessible constructor; use 'constructUsing'.", map.Id);
            plan.Construction = ConstructionKind.None;
            return;
        }

        (IMethodSymbol Ctor, List<MemberValue?> Args, int Missing)? best = null;
        var silent = new List<MapDiagnostic>();
        foreach (var ctor in constructors)
        {
            var args = new List<MemberValue?>();
            var missing = 0;
            var before = _diagnostics.Count;
            foreach (var parameter in ctor.Parameters)
            {
                var cfg = configs.Get(parameter.Name);
                var value = cfg?.Ignore == true ? null : ResolveValue(map, parameter.Name, parameter.Type, cfg, mode);
                if (value is null && !parameter.IsOptional && !parameter.IsParams) missing++;
                args.Add(value);
            }
            // Diagnostics from constructors that are not chosen are dropped.
            silent.AddRange(_diagnostics.Skip(before));
            _diagnostics.RemoveRange(before, _diagnostics.Count - before);

            if (best is null || missing < best.Value.Missing) best = (ctor, args, missing);
            if (missing == 0) break;
        }

        var chosen = best!.Value;
        // Re-run the chosen constructor's resolution to keep its diagnostics.
        chosen.Args.Clear();
        foreach (var parameter in chosen.Ctor.Parameters)
        {
            var cfg = configs.Get(parameter.Name);
            var value = cfg?.Ignore == true ? null : ResolveValue(map, parameter.Name, parameter.Type, cfg, mode);
            chosen.Args.Add(value);
            if (value is null && !parameter.IsOptional && !parameter.IsParams)
            {
                Report(DiagnosticIds.NoConstructor, Severity.Error,
                    $"Constructor parameter '{parameter.Name}' has no matching source member; configure \"{parameter.Name}\": {{ \"from\": \"...\" }} or {{ \"custom\": true }}, or use 'constructUsing'.",
                    map.Id, parameter.Name);
            }
            covered.Add(parameter.Name);
        }
        plan.Constructor = chosen.Ctor.Parameters.Length == 0 && chosen.Ctor.IsImplicitlyDeclared ? null : chosen.Ctor;
        plan.ConstructorArguments.AddRange(chosen.Args);
    }

    private MemberValue? ResolveValue(MapModel map, string memberName, ITypeSymbol destinationType, MemberConfig? cfg, RenderMode mode)
    {
        if (cfg?.Custom == true)
        {
            var hookName = cfg.Method ?? "Map" + TypeNamer.IdentifierFor(map.Destination) + Pascal(memberName.Replace(".", "", StringComparison.Ordinal));
            if (mode == RenderMode.Projection)
            {
                // Query providers cannot call a method: the value comes from a hand-written expression that is spliced into the projection.
                var expressionType = _compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1");
                var funcType = _compilation.GetTypeByMetadataName("System.Func`2");
                if (expressionType is null || funcType is null)
                {
                    Report(DiagnosticIds.ProjectionUnsupported, Severity.Warning, "Members with a custom resolver are not part of projections.", map.Id, memberName);
                    return null;
                }
                var projectionName = cfg.Method is { } method ? method + "Expression" : "Project" + hookName["Map".Length..];
                var returnType = expressionType.Construct(funcType.Construct(map.Source, destinationType));
                var projectionHook = Hook(map, HookKind.ProjectionValue, memberName, projectionName, returnType, [],
                    $"Expression producing {MapModel.Display(map.Destination)}.{memberName} in projections; it must be translatable by the query provider.");
                return MemberValue.FromHook(projectionHook);
            }
            if (!SyntaxFacts.IsValidIdentifier(hookName))
            {
                Report(DiagnosticIds.InvalidConfiguration, Severity.Error, $"Method name '{hookName}' is not a valid identifier.", map.Id, memberName);
                return null;
            }
            var hook = Hook(map, HookKind.MemberValue, memberName, hookName, destinationType, [new HookParameter(map.Source, "source")],
                $"Produces the value of {MapModel.Display(map.Destination)}.{memberName}.");
            return MemberValue.FromHook(hook);
        }

        SourcePath? path;
        if (cfg?.From is { Length: > 0 } from)
        {
            path = ResolveExplicitPath(map.Source, from);
            if (path is null)
            {
                Report(DiagnosticIds.PathNotFound, Severity.Error, $"Source member path '{from}' was not found on {MapModel.Display(map.Source)}.", map.Id, memberName);
                return null;
            }
        }
        else
        {
            path = FindByConvention(map, memberName);
            if (path is null) return null;
        }

        var sourceType = RenderContext.PathType(map.Source, path, _nulls, _compilation, mode);
        var conversion = ResolveConversion(sourceType, destinationType, map, memberName);
        if (conversion is null)
        {
            Report(DiagnosticIds.NoConversion, Severity.Error,
                $"Cannot convert {path.Display} ({MapModel.Display(sourceType)}) to {MapModel.Display(destinationType)}; configure 'custom', 'from' or a map for these types.", map.Id, memberName);
            return null;
        }
        var value = MemberValue.FromPath(path, conversion);
        if (cfg?.NullSubstitute is { Length: > 0 } substitute) value.NullSubstitute = substitute;
        return value;
    }

    private void PlanPathAssignment(MapModel map, ComplexMapPlan plan, string path, MemberConfig cfg)
    {
        var segments = path.Split('.');
        var members = new List<DestinationMember>();
        ITypeSymbol current = map.Destination;
        foreach (var segment in segments)
        {
            var member = _facts.GetDestinationMembers(Unwrap(current)).FirstOrDefault(m => string.Equals(m.Name, segment, StringComparison.OrdinalIgnoreCase));
            if (member is null)
            {
                Report(DiagnosticIds.UnknownMember, Severity.Error, $"'{segment}' in '{path}' is not a member of {MapModel.Display(current)}.", map.Id, path);
                return;
            }
            members.Add(member);
            current = member.Type;
        }

        var last = members[^1];
        if (last.WriteKind is not (DestinationWriteKind.Settable))
        {
            Report(DiagnosticIds.InvalidConfiguration, Severity.Error, $"'{path}' must end in a settable member.", map.Id, path);
            return;
        }
        for (var i = 0; i < members.Count - 1; i++)
        {
            var m = members[i];
            if (!m.CanRead || m.Type.IsValueType || m.Type is not INamedTypeSymbol nt || !_facts.HasAccessibleConstructor(nt, p => p.Count == 0) && m.WriteKind == DestinationWriteKind.Settable)
            {
                Report(DiagnosticIds.InvalidConfiguration, Severity.Error,
                    $"'{m.Name}' in '{path}' must be a readable class member that can be created with a parameterless constructor.", map.Id, path);
                return;
            }
        }

        var value = ResolveValue(map, path, last.Type, cfg, RenderMode.Runtime);
        if (value is null)
        {
            if (cfg.From is null && cfg.Custom != true)
            {
                Report(DiagnosticIds.InvalidConfiguration, Severity.Error, $"Path member '{path}' needs 'from' or 'custom'.", map.Id, path);
            }
            return;
        }
        plan.PathAssignments.Add(new PathAssignmentPlan(members, value));
        // The first segment counts as mapped.
        plan.Unmapped.RemoveAll(u => string.Equals(u, members[0].Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Destination Customer.Name from source CustomerName.</summary>
    private void PlanUnflattening(MapModel map, ComplexMapPlan plan)
    {
        var sourceMembers = _facts.GetSourceMembers(map.Source);
        foreach (var name in plan.Unmapped.ToList())
        {
            var member = _facts.GetDestinationMembers(map.Destination).First(m => m.Name == name);
            if (member.WriteKind != DestinationWriteKind.Settable || member.Type.IsValueType || TypeFacts.IsScalar(member.Type)
                || _facts.GetEnumerableElement(member.Type) is not null || member.Type is not INamedTypeSymbol named
                || named.IsAbstract || !_facts.HasAccessibleConstructor(named, p => p.Count == 0))
            {
                continue;
            }

            var found = false;
            foreach (var inner in _facts.GetDestinationMembers(member.Type).Where(m => m.WriteKind == DestinationWriteKind.Settable))
            {
                var flatName = name + inner.Name;
                var source = sourceMembers.FirstOrDefault(s => s.Kind != SourceMemberKind.Method && string.Equals(s.Name, flatName, StringComparison.OrdinalIgnoreCase));
                if (source is null) continue;
                var path = SourcePath.Root.Append(source);
                var conversion = ResolveConversion(RenderContext.PathType(map.Source, path, _nulls, _compilation, RenderMode.Runtime), inner.Type, map, flatName);
                if (conversion is null) continue;
                plan.PathAssignments.Add(new PathAssignmentPlan([member, inner], MemberValue.FromPath(path, conversion)));
                found = true;
            }
            if (found) plan.Unmapped.Remove(name);
        }
    }

    private static ITypeSymbol Unwrap(ITypeSymbol type) => TypeFacts.IsNullableValueType(type, out var u) ? u : type;

    // ---------------------------------------------------------------- member matching

    private SourcePath? ResolveExplicitPath(ITypeSymbol sourceType, string path)
    {
        var steps = new List<SourceMember>();
        ITypeSymbol current = sourceType;
        foreach (var raw in path.Split('.'))
        {
            var segment = raw.Trim();
            if (segment.EndsWith("()", StringComparison.Ordinal)) segment = segment[..^2];
            var members = _facts.GetSourceMembers(Unwrap(current));
            var member = members.FirstOrDefault(m => m.Name == segment)
                ?? members.FirstOrDefault(m => string.Equals(m.Name, segment, StringComparison.OrdinalIgnoreCase));
            if (member is null) return null;
            steps.Add(member);
            current = member.Type;
        }
        return new SourcePath(steps);
    }

    private SourcePath? FindByConvention(MapModel map, string name)
    {
        var roots = new List<SourcePath> { SourcePath.Root };
        if (map.Definition.IncludeMembers is { } includeMembers)
        {
            foreach (var include in includeMembers)
            {
                var root = ResolveExplicitPath(map.Source, include);
                if (root is null)
                {
                    Report(DiagnosticIds.PathNotFound, Severity.Error, $"includeMembers path '{include}' was not found.", map.Id);
                    continue;
                }
                roots.Add(root);
            }
        }

        foreach (var root in roots)
        {
            var rootType = root.Steps.Count == 0 ? map.Source : root.Steps[^1].Type;
            var steps = Match(rootType, name, map.Options, 0);
            if (steps is not null) return new SourcePath([.. root.Steps, .. steps]);
        }
        return null;
    }

    private List<SourceMember>? Match(ITypeSymbol type, string name, EffectiveOptions options, int depth)
    {
        var members = _facts.GetSourceMembers(Unwrap(type));
        var direct = FindMember(members, name, options);
        if (direct is not null) return [direct];

        if (!options.Flattening || depth >= 4) return null;
        var words = SplitWords(name);
        for (var i = words.Count - 1; i >= 1; i--)
        {
            var prefix = string.Concat(words.Take(i));
            var rest = string.Concat(words.Skip(i));
            var member = FindMember(members, prefix, options);
            if (member is null) continue;
            var tail = Match(member.Type, rest, options, depth + 1);
            if (tail is not null) return [member, .. tail];
        }
        return null;
    }

    private static SourceMember? FindMember(IReadOnlyList<SourceMember> members, string name, EffectiveOptions options)
    {
        return members.FirstOrDefault(m => m.Kind != SourceMemberKind.Method && m.Name == name)
            ?? members.FirstOrDefault(m => m.Kind != SourceMemberKind.Method && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? (options.GetMethods
                ? members.FirstOrDefault(m => m.Kind == SourceMemberKind.Method && string.Equals(m.Name, "Get" + name, StringComparison.OrdinalIgnoreCase))
                  ?? members.FirstOrDefault(m => m.Kind == SourceMemberKind.Method && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                : null);
    }

    /// <summary>Splits PascalCase / camelCase / snake_case names into words: "HTMLContentId" -> HTML, Content, Id.</summary>
    public static List<string> SplitWords(string name)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c == '_')
            {
                if (current.Length > 0) words.Add(current.ToString());
                current.Clear();
                continue;
            }
            if (current.Length > 0 && char.IsUpper(c))
            {
                var prev = name[i - 1];
                var nextIsLower = i + 1 < name.Length && char.IsLower(name[i + 1]);
                if (!char.IsUpper(prev) || nextIsLower)
                {
                    words.Add(current.ToString());
                    current.Clear();
                }
            }
            current.Append(c);
        }
        if (current.Length > 0) words.Add(current.ToString());
        return words;
    }

    private static string Pascal(string name) => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name[1..];

    // ---------------------------------------------------------------- conversions

    /// <summary>Finds how to convert a value of <paramref name="source"/> to <paramref name="destination"/>.</summary>
    public Conversion? ResolveConversion(ITypeSymbol source, ITypeSymbol destination, MapModel requester, string context, int depth = 0)
    {
        if (depth > 8) return null;

        // Configured maps (including convertUsing type converters) take precedence.
        if (_maps.TryGetValue((Strip(source), Strip(destination)), out var configured) && configured.IsExplicit)
        {
            return configured.Kind == MapKind.Enum && configured.Options.EnumMapping == EnumMappingStrategy.ByValue
                ? new CastConversion(source, destination)
                : new MapCallConversion(source, destination, configured);
        }

        var sourceNullable = TypeFacts.IsNullableValueType(source, out var sourceUnderlying);
        var destNullable = TypeFacts.IsNullableValueType(destination, out var destUnderlying);
        if (sourceNullable && destNullable)
        {
            var inner = ResolveConversion(sourceUnderlying, destUnderlying, requester, context, depth + 1);
            if (inner is null) return null;
            return inner.IsDirect ? new DirectConversion(source, destination) : new NullableLiftConversion(source, destination, inner);
        }
        if (sourceNullable)
        {
            if (TypeFacts.IsString(destination) && requester.Options.ToStringConversion) return new ToStringConversion(source, destination);
            if (destination.SpecialType == SpecialType.System_Object) return new DirectConversion(source, destination);
            var inner = ResolveConversion(sourceUnderlying, destination, requester, context, depth + 1);
            return inner is null ? null : new NullableUnwrapConversion(source, destination, inner);
        }
        if (destNullable)
        {
            var inner = ResolveConversion(source, destUnderlying, requester, context, depth + 1);
            if (inner is null) return null;
            return inner.IsDirect ? new DirectConversion(source, destination) : new NullableWrapConversion(source, destination, inner);
        }

        // Collections and dictionaries are always copied.
        var destDictionary = _facts.GetDictionary(destination, asDestination: true);
        var sourceDictionary = destDictionary is null ? null : _facts.GetDictionary(source, asDestination: false);
        if (destDictionary is not null && sourceDictionary is not null)
        {
            var key = ResolveConversion(sourceDictionary.KeyType, destDictionary.KeyType, requester, context, depth + 1);
            var value = ResolveConversion(sourceDictionary.ValueType, destDictionary.ValueType, requester, context, depth + 1);
            if (key is null || value is null) return null;
            return new DictionaryConversion(source, destination, destDictionary.Shape, sourceDictionary.KeyType, sourceDictionary.ValueType,
                destDictionary.KeyType, destDictionary.ValueType, key, value, requester.Options.EmptyForNull());
        }

        var destCollection = _facts.GetCollection(destination, asDestination: true);
        var sourceElement = destCollection is null ? null : _facts.GetEnumerableElement(source);
        if (destCollection is not null && sourceElement is not null && destDictionary is null)
        {
            var element = ResolveConversion(sourceElement, destCollection.ElementType, requester, context, depth + 1);
            if (element is null) return null;
            return new CollectionConversion(source, destination, destCollection.Shape, destCollection.ElementType, element, requester.Options.EmptyForNull());
        }

        if (SymbolEqualityComparer.Default.Equals(source, destination)) return new DirectConversion(source, destination);

        // Enums
        var sourceIsEnum = TypeFacts.IsEnum(source);
        var destIsEnum = TypeFacts.IsEnum(destination);
        if (sourceIsEnum && destIsEnum)
        {
            if (requester.Options.EnumMapping == EnumMappingStrategy.ByValue) return new CastConversion(source, destination);
            var enumMap = GetOrCreateNestedMap(source, destination, requester, isEnum: true);
            if (enumMap is null) return null;
            return enumMap.EnumPlan is { ByValue: true } || HasFlags(source) || HasFlags(destination)
                ? new CastConversion(source, destination)
                : new MapCallConversion(source, destination, enumMap);
        }
        if (sourceIsEnum && TypeFacts.IsString(destination)) return new ToStringConversion(source, destination);
        if (TypeFacts.IsString(source) && destIsEnum) return new EnumParseConversion(source, destination);
        if (sourceIsEnum && TypeFacts.IsNumeric(destination)) return new CastConversion(source, destination);
        if (TypeFacts.IsNumeric(source) && destIsEnum) return new CastConversion(source, destination);

        // Implicit conversions (numeric widening, upcasts, boxing, user-defined implicit operators).
        var classified = ((CSharpCompilation)_compilation).ClassifyConversion(source, destination);
        if (classified.Exists && classified.IsImplicit) return new DirectConversion(source, destination);

        if (TypeFacts.IsString(destination) && requester.Options.ToStringConversion) return new ToStringConversion(source, destination);

        var convert = _compilation.GetTypeByMetadataName("System.Convert")!;
        if (TypeFacts.IsNumeric(destination) || destination.SpecialType is SpecialType.System_Boolean or SpecialType.System_DateTime)
        {
            if (TypeFacts.IsNumeric(source) || TypeFacts.IsString(source) || source.SpecialType is SpecialType.System_Boolean)
            {
                var method = "To" + destination.Name;
                if (convert.GetMembers(method).OfType<IMethodSymbol>().Any(m => m.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(m.Parameters[0].Type, source)))
                {
                    return new StaticCallConversion(source, destination, convert, method, acceptsNull: true);
                }
            }
        }

        if (TypeFacts.IsString(source) && destination is INamedTypeSymbol parseable)
        {
            var parse = parseable.GetMembers("Parse").OfType<IMethodSymbol>()
                .FirstOrDefault(m => m.IsStatic && m.Parameters.Length == 1 && TypeFacts.IsString(m.Parameters[0].Type)
                                     && SymbolEqualityComparer.Default.Equals(m.ReturnType, destination) && _facts.IsAccessible(m));
            if (parse is not null) return new StaticCallConversion(source, destination, destination, "Parse", acceptsNull: false);
        }

        if (classified.Exists && classified.IsUserDefined) return new CastConversion(source, destination);

        // Complex types: nested map.
        if (IsComplex(source) && IsComplex(destination))
        {
            var nested = GetOrCreateNestedMap(source, destination, requester, isEnum: false);
            if (nested is not null) return new MapCallConversion(source, destination, nested);
        }

        return null;
    }

    private bool IsComplex(ITypeSymbol type) =>
        !TypeFacts.IsScalar(type) && type.TypeKind is TypeKind.Class or TypeKind.Struct or TypeKind.Interface
        && _facts.GetEnumerableElement(type) is null && type.SpecialType == SpecialType.None;

    // ---------------------------------------------------------------- hooks

    private readonly Dictionary<HookKey, HookModel> _hooks = [];

    private HookModel Hook(MapModel map, HookKind kind, string? member, string name, ITypeSymbol? returnType, HookParameter[] parameters, string description)
    {
        var key = HookKey.For(map, kind, member);
        if (_hooks.TryGetValue(key, out var existing)) return existing;
        var hook = new HookModel(key, name, returnType, parameters, map, description);
        _hooks[key] = hook;
        return hook;
    }

    public IEnumerable<HookModel> AllHooks => _hooks.Values;

    // ---------------------------------------------------------------- references & names

    /// <summary>Finds maps that are part of a cycle and turns on reference tracking for them.</summary>
    private void ResolveReferenceTracking()
    {
        var complex = _ordered.Where(m => m.Kind == MapKind.Complex && m.Plan is not null).ToList();
        var edges = complex.ToDictionary(m => m, m => DependenciesOf(m).Where(d => d.Kind == MapKind.Complex).Distinct().ToList());

        // Tarjan's strongly connected components.
        var index = 0;
        var stack = new Stack<MapModel>();
        var indices = new Dictionary<MapModel, int>();
        var low = new Dictionary<MapModel, int>();
        var onStack = new HashSet<MapModel>();
        var components = new List<List<MapModel>>();

        void Connect(MapModel v)
        {
            indices[v] = low[v] = index++;
            stack.Push(v);
            onStack.Add(v);
            foreach (var w in edges.TryGetValue(v, out var e) ? e : [])
            {
                if (!indices.ContainsKey(w))
                {
                    Connect(w);
                    low[v] = Math.Min(low[v], low[w]);
                }
                else if (onStack.Contains(w))
                {
                    low[v] = Math.Min(low[v], indices[w]);
                }
            }
            if (low[v] == indices[v])
            {
                var component = new List<MapModel>();
                MapModel w;
                do
                {
                    w = stack.Pop();
                    onStack.Remove(w);
                    component.Add(w);
                } while (w != v);
                components.Add(component);
            }
        }

        foreach (var m in complex)
        {
            if (!indices.ContainsKey(m)) Connect(m);
        }

        foreach (var component in components)
        {
            var cyclic = component.Count > 1 || edges[component[0]].Contains(component[0]);
            foreach (var m in component)
            {
                if (m.Options.PreserveReferences == true)
                {
                    m.TracksReferences = true;
                }
                else if (cyclic && m.Options.PreserveReferences is null)
                {
                    m.TracksReferences = true;
                }
            }
            if (cyclic)
            {
                var names = string.Join(", ", component.Select(c => c.Id));
                var tracked = component.All(c => c.TracksReferences);
                Report(DiagnosticIds.CyclicGraph, tracked ? Severity.Info : Severity.Warning,
                    tracked
                        ? $"The maps {names} form a cycle; already mapped instances are tracked so cyclic object graphs map correctly."
                        : $"The maps {names} form a cycle and preserveReferences is off; cyclic object graphs will overflow the stack.",
                    component[0].Id);
            }
        }

    }

    private static IEnumerable<MapModel> DependenciesOf(MapModel map)
    {
        var plan = map.Plan!;
        var conversions = plan.Members.Select(m => m.Value.Conversion)
            .Concat(plan.ConstructorArguments.Select(a => a?.Conversion))
            .Concat(plan.PathAssignments.Select(p => p.Value.Conversion));
        foreach (var c in conversions)
        {
            if (c is null) continue;
            foreach (var m in c.Maps) yield return m;
        }
        foreach (var include in map.Includes) yield return include;
    }

    private void AssignUniqueNames()
    {
        // Extension methods with the same name and the same source type would be ambiguous.
        var seen = new Dictionary<(string, ITypeSymbol), MapModel>(new NameTypeComparer());
        foreach (var map in _ordered)
        {
            var key = (map.CreateMethodName, map.Source);
            if (seen.TryGetValue(key, out var other))
            {
                var renamed = map.CreateMethodName + "From" + TypeNamer.IdentifierFor(map.Source);
                Report(map.IsExplicit ? DiagnosticIds.InvalidConfiguration : DiagnosticIds.DuplicateMap, map.IsExplicit ? Severity.Warning : Severity.Info,
                    $"Method name {map.CreateMethodName} is already used by {other.Id}; using {renamed}. Set 'methodName' to choose a name.", map.Id);
                map.CreateMethodName = renamed;
                map.CollectionMethodName = renamed + "List";
            }
            seen[(map.CreateMethodName, map.Source)] = map;
        }

        foreach (var cls in _classes)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var map in cls.Maps.Where(m => m.GenerateProjection))
            {
                if (!names.Add(map.ProjectionName))
                {
                    map.ProjectionName = TypeNamer.IdentifierFor(map.Destination) + "From" + TypeNamer.IdentifierFor(map.Source) + "Projection";
                    names.Add(map.ProjectionName);
                }
            }

            // Hooks: same name and same parameter types would collide.
            var signatures = new HashSet<string>(StringComparer.Ordinal);
            foreach (var hook in _hooks.Values.Where(h => h.Map.Owner == cls).OrderBy(h => cls.Maps.IndexOf(h.Map)))
            {
                var baseName = hook.Name;
                var n = 1;
                while (!signatures.Add(hook.Name + "(" + string.Join(",", hook.Parameters.Select(p => p.Type.ToDisplayString())) + ")"))
                {
                    hook.Name = baseName + (++n);
                }
            }
        }

        // Base map before/after hooks are also called by derived maps (includeBase).
        foreach (var map in _ordered)
        {
            var baseMap = BaseMapOf(map);
            if (baseMap?.Plan is null) continue;
            if (baseMap.Plan.Before is { } before) map.InheritedHooks.Add(before);
            if (baseMap.Plan.After is { } after) map.InheritedHooks.Add(after);
        }
    }

    private void Report(string id, Severity severity, string message, string? map = null, string? member = null) =>
        _diagnostics.Add(new MapDiagnostic(id, severity, message, map, member));

    private sealed class PairComparer : IEqualityComparer<(ITypeSymbol, ITypeSymbol)>
    {
        public static readonly PairComparer Instance = new();
        public bool Equals((ITypeSymbol, ITypeSymbol) x, (ITypeSymbol, ITypeSymbol) y) =>
            SymbolEqualityComparer.Default.Equals(x.Item1, y.Item1) && SymbolEqualityComparer.Default.Equals(x.Item2, y.Item2);
        public int GetHashCode((ITypeSymbol, ITypeSymbol) obj) =>
            HashCode.Combine(SymbolEqualityComparer.Default.GetHashCode(obj.Item1), SymbolEqualityComparer.Default.GetHashCode(obj.Item2));
    }

    private sealed class NameTypeComparer : IEqualityComparer<(string, ITypeSymbol)>
    {
        public bool Equals((string, ITypeSymbol) x, (string, ITypeSymbol) y) => x.Item1 == y.Item1 && SymbolEqualityComparer.Default.Equals(x.Item2, y.Item2);
        public int GetHashCode((string, ITypeSymbol) obj) => HashCode.Combine(obj.Item1, SymbolEqualityComparer.Default.GetHashCode(obj.Item2));
    }
}
