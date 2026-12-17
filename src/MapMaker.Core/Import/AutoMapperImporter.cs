using MapMaker.Configuration;
using MapMaker.Emit;
using MapMaker.Engine;
using MapMaker.Planning;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MapMaker.Import;

public sealed class AutoMapperImportOptions
{
    /// <summary>Namespace of the generated mapper classes. Default: the namespace of each profile.</summary>
    public string? Namespace { get; init; }

    /// <summary>Base directory used to show relative file paths in comments.</summary>
    public string? BaseDirectory { get; init; }

    /// <summary>Methods generated for every map in addition to what call sites show is needed.</summary>
    public IReadOnlyList<string> DefaultMethods { get; init; } = [MapMethodKinds.Create];

    /// <summary>Scan the code for IMapper usages to decide which methods (update, projection, list) each map needs.</summary>
    public bool ScanUsages { get; init; } = true;
}

public sealed class AutoMapperImportResult
{
    public MapMakerConfig Config { get; } = new();
    public Dictionary<HookKey, HookImplementation> Hooks { get; } = [];
    public Dictionary<string, ClassImportArtifacts> Artifacts { get; } = new(StringComparer.Ordinal);
    public List<MapDiagnostic> Diagnostics { get; } = [];
    public List<CallSite> CallSites { get; } = [];
    public int ProfileCount { get; set; }
    public int MapCount { get; set; }
}

/// <summary>An IMapper usage found in the code and how to replace it.</summary>
public sealed record CallSite(string Location, string Original, string Replacement);

/// <summary>
/// Reads AutoMapper configuration (CreateMap chains in profiles or MapperConfiguration lambdas) and produces
/// an equivalent MapMaker configuration plus the hand-written code AutoMapper's lambdas represented.
/// </summary>
public sealed class AutoMapperImporter
{
    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted)
        .WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.ExpandNullable);

    private readonly Compilation _compilation;
    private readonly AutoMapperImportOptions _options;
    private readonly AutoMapperImportResult _result = new();
    private readonly List<ImportedMap> _maps = [];
    private readonly Dictionary<string, MapperConfig> _mappers = new(StringComparer.Ordinal);

    public AutoMapperImporter(Compilation compilation, AutoMapperImportOptions? options = null)
    {
        _compilation = compilation;
        _options = options ?? new AutoMapperImportOptions();
    }

    private sealed class ImportedMap
    {
        public required ITypeSymbol Source { get; init; }
        public required ITypeSymbol Destination { get; init; }
        public required MapDefinition Definition { get; init; }
        public required MapperConfig Mapper { get; init; }
        public required string MapperFullName { get; init; }
        public ImportedMap? ReverseOf { get; set; }
        public HashSet<string> Methods { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> BeforeBodies { get; } = [];
        public List<string> AfterBodies { get; } = [];
        public string Location { get; init; } = "";
    }

    public AutoMapperImportResult Import()
    {
        var profiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tree in _compilation.SyntaxTrees)
        {
            var model = _compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();

            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (!IsCreateMap(invocation, out var typeArgs)) continue;
                var owner = invocation.Ancestors().OfType<ClassDeclarationSyntax>().FirstOrDefault();
                if (owner is not null) profiles.Add(owner.Identifier.ValueText);
                ImportChain(invocation, typeArgs, model, owner);
            }

            foreach (var owner in root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(c => profiles.Contains(c.Identifier.ValueText)))
            {
                ImportProfileSettings(owner, model);
            }
        }

        FinishReverseMaps();
        if (_options.ScanUsages) ScanUsages();

        foreach (var map in _maps)
        {
            var methods = map.Methods.Count > 0 ? map.Methods : [];
            foreach (var m in _options.DefaultMethods) methods.Add(m);
            map.Definition.Methods = MapMethodKinds.All.Where(methods.Contains).ToList();
            if (map.Definition.Methods.SequenceEqual([MapMethodKinds.Create])) map.Definition.Methods = null;
            AddBeforeAfter(map, HookKind.BeforeMap, map.BeforeBodies);
            AddBeforeAfter(map, HookKind.AfterMap, map.AfterBodies);
        }

        _result.Config.Mappers.AddRange(_mappers.Values);
        _result.ProfileCount = profiles.Count;
        _result.MapCount = _maps.Count;
        return _result;
    }

    // ------------------------------------------------------------------ CreateMap chains

    private static bool IsCreateMap(InvocationExpressionSyntax invocation, out SeparatedSyntaxList<TypeSyntax> typeArgs)
    {
        typeArgs = default;
        var name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax ma => ma.Name,
            SimpleNameSyntax sn => sn,
            _ => null,
        };
        if (name?.Identifier.ValueText != "CreateMap") return false;
        if (name is GenericNameSyntax { TypeArgumentList.Arguments.Count: 2 } g)
        {
            typeArgs = g.TypeArgumentList.Arguments;
            return true;
        }
        return invocation.ArgumentList.Arguments.Count >= 2;
    }

    private void ImportChain(InvocationExpressionSyntax createMap, SeparatedSyntaxList<TypeSyntax> typeArgs, SemanticModel model, ClassDeclarationSyntax? owner)
    {
        var location = Where(createMap);
        ITypeSymbol? source, destination;
        if (typeArgs.Count == 2)
        {
            source = model.GetTypeInfo(typeArgs[0]).Type;
            destination = model.GetTypeInfo(typeArgs[1]).Type;
        }
        else
        {
            var args = createMap.ArgumentList.Arguments;
            source = args[0].Expression is TypeOfExpressionSyntax t0 ? model.GetTypeInfo(t0.Type).Type : null;
            destination = args[1].Expression is TypeOfExpressionSyntax t1 ? model.GetTypeInfo(t1.Type).Type : null;
            if (source is INamedTypeSymbol { IsUnboundGenericType: true } || destination is INamedTypeSymbol { IsUnboundGenericType: true })
            {
                Unsupported(owner, createMap, "Open generic maps (CreateMap(typeof(X<>), typeof(Y<>))) are not supported; configure a map per closed type.");
                return;
            }
        }

        if (source is null or IErrorTypeSymbol || destination is null or IErrorTypeSymbol)
        {
            Unsupported(owner, createMap, "The source or destination type of this map could not be resolved.");
            return;
        }

        if (createMap.Parent is EqualsValueClauseSyntax or ArgumentSyntax or ReturnStatementSyntax or AssignmentExpressionSyntax)
        {
            Review(owner, createMap, "The map expression is stored or passed on; configuration applied to it elsewhere is not imported.");
        }

        var forward = AddMap(source, destination, owner, model, location);
        if (forward is null) return;
        var current = forward;

        SyntaxNode node = createMap;
        while (node.Parent is MemberAccessExpressionSyntax ma && ma.Expression == node && ma.Parent is InvocationExpressionSyntax call)
        {
            var name = ma.Name.Identifier.ValueText;
            if (name == "ReverseMap")
            {
                var reverse = AddMap(destination, source, owner, model, location);
                if (reverse is not null)
                {
                    reverse.ReverseOf = forward;
                    reverse.Definition.Options = new MapOptions { Unflattening = true };
                    current = reverse;
                }
            }
            else
            {
                ImportCall(current, name, ma.Name, call, model, owner);
            }
            node = call;
        }
    }

    private ImportedMap? AddMap(ITypeSymbol source, ITypeSymbol destination, ClassDeclarationSyntax? owner, SemanticModel model, string location)
    {
        var existing = _maps.FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.Source, source) && SymbolEqualityComparer.Default.Equals(m.Destination, destination));
        if (existing is not null)
        {
            Report(DiagnosticIds.ImportReview, Severity.Warning, $"CreateMap<{source.Name}, {destination.Name}> appears more than once ({existing.Location} and {location}); the first one is used.");
            return null;
        }

        var (className, ns) = MapperFor(owner, model);
        var key = ns.Length == 0 ? className : ns + "." + className;
        if (!_mappers.TryGetValue(key, out var mapper))
        {
            mapper = new MapperConfig { Class = className, Namespace = ns == (_options.Namespace ?? "") ? null : ns };
            _mappers[key] = mapper;
        }

        var def = new MapDefinition
        {
            Source = source.ToDisplayString(TypeFormat),
            Destination = destination.ToDisplayString(TypeFormat),
            Comment = "Imported from AutoMapper: " + (owner is null ? "" : owner.Identifier.ValueText + ", ") + location,
        };
        mapper.Maps.Add(def);
        var map = new ImportedMap { Source = Strip(source), Destination = Strip(destination), Definition = def, Mapper = mapper, MapperFullName = key, Location = location };
        _maps.Add(map);
        return map;
    }

    private static ITypeSymbol Strip(ITypeSymbol t) => t.WithNullableAnnotation(NullableAnnotation.NotAnnotated);

    private (string Class, string Namespace) MapperFor(ClassDeclarationSyntax? owner, SemanticModel model)
    {
        var ns = _options.Namespace;
        if (owner is null) return ("Mappings", ns ?? "");
        ns ??= model.GetDeclaredSymbol(owner)?.ContainingNamespace is { IsGlobalNamespace: false } n ? n.ToDisplayString() : "";
        var name = owner.Identifier.ValueText;
        foreach (var suffix in new[] { "MappingProfile", "MapperProfile", "AutoMapperProfile", "Profile" })
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length)
            {
                name = name[..^suffix.Length];
                break;
            }
        }
        if (name is "Profile" or "Mapping" or "Mappings" or "AutoMapper" or "Mapper") return ("Mappings", ns);
        return (name + "Mapper", ns);
    }

    // ------------------------------------------------------------------ fluent calls

    private void ImportCall(ImportedMap map, string name, SimpleNameSyntax nameSyntax, InvocationExpressionSyntax call, SemanticModel model, ClassDeclarationSyntax? owner)
    {
        var args = call.ArgumentList.Arguments;
        var def = map.Definition;
        switch (name)
        {
            case "ForMember" when args.Count == 2:
            case "ForCtorParam" when args.Count == 2:
            {
                var member = MemberName(args[0].Expression, map.Destination);
                if (member is null)
                {
                    Unsupported(owner, call, "The destination member could not be determined.");
                    return;
                }
                if (member.Contains('.'))
                {
                    ImportMemberOptions(map, member, args[1].Expression, call, model, owner, isPath: true);
                    return;
                }
                ImportMemberOptions(map, member, args[1].Expression, call, model, owner, isPath: false);
                return;
            }
            case "ForPath" when args.Count == 2:
            {
                var member = MemberName(args[0].Expression, map.Destination);
                if (member is null)
                {
                    Unsupported(owner, call, "The destination path could not be determined.");
                    return;
                }
                ImportMemberOptions(map, member, args[1].Expression, call, model, owner, isPath: true);
                return;
            }
            case "ForSourceMember":
            case "DisableCtorValidation":
            case "IgnoreAllPropertiesWithAnInaccessibleSetter":
            case "IgnoreAllSourcePropertiesWithAnInaccessibleSetter":
                // MapMaker never writes inaccessible setters and does not validate source members.
                return;
            case "ForAllMembers":
            case "ForAllOtherMembers":
                if (args.Count == 1 && LambdaCalls(args[0].Expression).All(c => c.Name == "Ignore"))
                {
                    def.Options ??= new MapOptions();
                    def.Options.UnmappedMembers = UnmappedMemberHandling.Ignore;
                    if (name == "ForAllMembers")
                    {
                        Review(owner, call, "ForAllMembers(o => o.Ignore()) ignores every member; imported as 'unmappedMembers: ignore' (members that match by name are still mapped).");
                    }
                    return;
                }
                Unsupported(owner, call, $"{name} with options other than Ignore() is not supported.");
                return;
            case "ValidateMemberList":
                def.Options ??= new MapOptions();
                def.Options.UnmappedMembers = UnmappedMemberHandling.Ignore;
                return;
            case "ReverseMap":
                return;
            case "BeforeMap":
            case "AfterMap":
            {
                var bodies = name == "BeforeMap" ? map.BeforeBodies : map.AfterBodies;
                if (args.Count == 1 && args[0].Expression is LambdaExpressionSyntax lambda)
                {
                    var body = Transplant(lambda, ["source", "destination"], out var usesExtra);
                    if (usesExtra) Review(owner, call, $"The {name} action uses AutoMapper's ResolutionContext; port that part by hand.");
                    bodies.Add($"// From AutoMapper {name} at {Where(call)}");
                    bodies.Add(lambda.Body is BlockSyntax ? Unbrace(body) : body + ";");
                    return;
                }
                if (nameSyntax is GenericNameSyntax g && g.TypeArgumentList.Arguments.Count == 1)
                {
                    bodies.Add($"// TODO(MapMaker): port the AutoMapper mapping action {g.TypeArgumentList.Arguments[0]} ({Where(call)}).");
                    bodies.Add($"// new {g.TypeArgumentList.Arguments[0]}().Process(source, destination, context);");
                    Review(owner, call, $"{name}<{g.TypeArgumentList.Arguments[0]}>() needs to be ported by hand (a TODO stub was added).");
                    return;
                }
                Unsupported(owner, call, $"Unrecognized {name} form.");
                return;
            }
            case "ConstructUsing":
                if (args.Count == 1 && args[0].Expression is LambdaExpressionSyntax construct)
                {
                    def.ConstructUsing = true;
                    var body = Transplant(construct, ["source"], out var usesExtra);
                    AddHook(map, HookKind.Construct, null, body, construct.Body is not BlockSyntax, call,
                        usesExtra ? ["TODO(MapMaker): the original used AutoMapper's ResolutionContext."] : []);
                    return;
                }
                Unsupported(owner, call, "Unrecognized ConstructUsing form.");
                return;
            case "ConvertUsing":
                def.ConvertUsing = true;
                if (args.Count == 1 && args[0].Expression is LambdaExpressionSyntax convert)
                {
                    var body = Transplant(convert, ["source", "destination"], out var usesExtra);
                    var usesDestination = convert is ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: >= 2 } p
                                          && UsesParameter(convert, p.ParameterList.Parameters[1].Identifier.ValueText);
                    var comments = new List<string>();
                    if (usesExtra) comments.Add("TODO(MapMaker): the original used AutoMapper's ResolutionContext.");
                    if (usesDestination) comments.Add("TODO(MapMaker): the original read the existing destination, which a create method does not have.");
                    AddHook(map, HookKind.Convert, null, body, convert.Body is not BlockSyntax, call, comments);
                    return;
                }
                AddHook(map, HookKind.Convert, null, "throw new System.NotImplementedException(\"Port the AutoMapper type converter.\");", false, call,
                    [$"TODO(MapMaker): port the AutoMapper type converter: {CallText(call)}"], block: true);
                Review(owner, call, "ConvertUsing with a converter type/instance needs to be ported by hand (a TODO stub was added).");
                return;
            case "Include" when nameSyntax is GenericNameSyntax { TypeArgumentList.Arguments.Count: 2 } include:
            case "IncludeBase" when nameSyntax is GenericNameSyntax { TypeArgumentList.Arguments.Count: 2 }:
            {
                var g = (GenericNameSyntax)nameSyntax;
                var s = model.GetTypeInfo(g.TypeArgumentList.Arguments[0]).Type;
                var d = model.GetTypeInfo(g.TypeArgumentList.Arguments[1]).Type;
                if (s is null or IErrorTypeSymbol || d is null or IErrorTypeSymbol)
                {
                    Unsupported(owner, call, "The included types could not be resolved.");
                    return;
                }
                var pair = new TypePair { Source = s.ToDisplayString(TypeFormat), Destination = d.ToDisplayString(TypeFormat) };
                if (name == "Include") (def.Include ??= []).Add(pair);
                else def.IncludeBase = pair;
                return;
            }
            case "IncludeAllDerived":
                def.IncludeAllDerived = true;
                return;
            case "IncludeMembers":
                foreach (var arg in args)
                {
                    if (arg.Expression is LambdaExpressionSyntax l && SourcePath(l) is { } path) (def.IncludeMembers ??= []).Add(path);
                    else Unsupported(owner, call, "IncludeMembers argument is not a simple member path.");
                }
                return;
            case "PreserveReferences":
                def.Options ??= new MapOptions();
                def.Options.PreserveReferences = true;
                return;
            case "MaxDepth":
                def.Options ??= new MapOptions();
                def.Options.PreserveReferences = true;
                Review(owner, call, "MaxDepth is not supported; reference tracking (preserveReferences) is enabled instead.");
                return;
            default:
                Unsupported(owner, call, $"'{name}' is not supported.");
                return;
        }
    }

    private void ImportMemberOptions(ImportedMap map, string member, ExpressionSyntax options, InvocationExpressionSyntax call, SemanticModel model,
        ClassDeclarationSyntax? owner, bool isPath)
    {
        var def = map.Definition;
        def.Members ??= new Dictionary<string, MemberConfig>(StringComparer.OrdinalIgnoreCase);
        if (!def.Members.TryGetValue(member, out var cfg)) def.Members[member] = cfg = new MemberConfig();

        foreach (var (optionName, optionCall) in LambdaCalls(options))
        {
            var args = optionCall.ArgumentList.Arguments;
            switch (optionName)
            {
                case "Ignore":
                    cfg.Ignore = true;
                    break;
                case "MapFrom" when args.Count == 1 && args[0].Expression is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal:
                    cfg.From = literal.Token.ValueText;
                    break;
                case "MapFrom" when args.Count == 1 && args[0].Expression is LambdaExpressionSyntax lambda:
                {
                    var parameters = Parameters(lambda);
                    if (lambda.ExpressionBody is { } expression && SourcePath(lambda, model) is { } path && !IsInterpolated(expression))
                    {
                        cfg.From = path;
                        break;
                    }
                    var body = Transplant(lambda, ["source", "destination"], out var usesExtra);
                    var comments = new List<string>();
                    if (parameters.Count >= 2 && UsesParameter(lambda, parameters[1]))
                    {
                        comments.Add("TODO(MapMaker): the original read the destination object, which is not available here.");
                    }
                    if (usesExtra) comments.Add("TODO(MapMaker): the original used AutoMapper's ResolutionContext or source member value.");
                    if (lambda.ExpressionBody is not null && HasMemberChain(lambda))
                    {
                        comments.Add("Review: AutoMapper evaluated MapFrom expressions null-safely; this code throws if an intermediate value is null.");
                    }
                    cfg.Custom = true;
                    AddHook(map, HookKind.MemberValue, member, body, lambda.Body is not BlockSyntax, call, comments);
                    if (lambda.ExpressionBody is not null && parameters.Count == 1 && !usesExtra)
                    {
                        // The same expression serves projections (ProjectTo); used only if the map gets a projection.
                        AddHook(map, HookKind.ProjectionValue, member, "source => " + body, true, call,
                            ["Used in projections: the query provider translates this expression (no method calls it cannot translate)."]);
                    }
                    break;
                }
                case "MapFrom":
                {
                    // MapFrom<TResolver>() / MapFrom(resolver) / MapFrom<TResolver, TMember>(s => s.X)
                    cfg.Custom = true;
                    AddHook(map, HookKind.MemberValue, member, "throw new System.NotImplementedException(\"Port the AutoMapper value resolver.\");", false, call,
                        [$"TODO(MapMaker): port the AutoMapper value resolver: {CallText(optionCall)}"], block: true);
                    Review(owner, call, $"A value resolver for '{member}' needs to be ported by hand (a TODO stub was added).");
                    break;
                }
                case "Condition" or "PreCondition" when args.Count == 1 && args[0].Expression is LambdaExpressionSyntax condition:
                {
                    var parameters = Parameters(condition);
                    var body = Transplant(condition, ["source", "destination"], out var usesExtra);
                    var comments = new List<string>();
                    if (parameters.Count >= 2 && UsesParameter(condition, parameters[1]))
                    {
                        comments.Add("TODO(MapMaker): the original read the destination object, which is not available here.");
                    }
                    if (usesExtra || parameters.Count >= 3 && parameters.Skip(2).Any(p => UsesParameter(condition, p)))
                    {
                        comments.Add("TODO(MapMaker): the original used the source/destination member values or AutoMapper's ResolutionContext.");
                    }
                    if (isPath)
                    {
                        Unsupported(owner, call, "Conditions on ForPath are not supported.");
                        break;
                    }
                    cfg.Condition = true;
                    AddHook(map, HookKind.Condition, member, body, condition.Body is not BlockSyntax, call, comments);
                    break;
                }
                case "NullSubstitute" when args.Count == 1:
                    cfg.NullSubstitute = Qualify(args[0].Expression, model);
                    break;
                case "UseDestinationValue":
                    cfg.UseDestinationValue = true;
                    break;
                case "DoNotUseDestinationValue":
                case "SetMappingOrder":
                case "ExplicitExpansion":
                case "AllowNull":
                case "DoNotAllowNull":
                    break;
                default:
                    Unsupported(owner, call, $"Member option '{optionName}' is not supported (member '{member}').");
                    break;
            }
        }

        if (cfg.Ignore is null && cfg.From is null && cfg.Custom is null && cfg.Condition is null && cfg.NullSubstitute is null && cfg.UseDestinationValue is null)
        {
            def.Members.Remove(member);
            if (def.Members.Count == 0) def.Members = null;
        }
    }

    /// <summary>Calls on the options parameter: <c>o =&gt; o.MapFrom(...)</c> or <c>o =&gt; { o.Condition(...); o.MapFrom(...); }</c>.</summary>
    private static IEnumerable<(string Name, InvocationExpressionSyntax Call)> LambdaCalls(ExpressionSyntax options)
    {
        if (options is not LambdaExpressionSyntax lambda) yield break;
        IEnumerable<ExpressionSyntax> expressions = lambda.Body switch
        {
            BlockSyntax block => block.Statements.OfType<ExpressionStatementSyntax>().Select(s => s.Expression),
            ExpressionSyntax e => [e],
            _ => [],
        };
        foreach (var expression in expressions)
        {
            // Options can be chained: o.Condition(..).MapFrom(..) is not valid AutoMapper, but nested calls on the same receiver are handled.
            if (expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } inv)
            {
                yield return (ma.Name.Identifier.ValueText, inv);
            }
        }
    }

    private static List<string> Parameters(LambdaExpressionSyntax lambda) => lambda switch
    {
        SimpleLambdaExpressionSyntax s => [s.Parameter.Identifier.ValueText],
        ParenthesizedLambdaExpressionSyntax p => p.ParameterList.Parameters.Select(x => x.Identifier.ValueText).ToList(),
        _ => [],
    };

    private static string? MemberName(ExpressionSyntax expression, ITypeSymbol destination)
    {
        switch (expression)
        {
            case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal:
                return literal.Token.ValueText;
            case InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } nameOf
                when nameOf.ArgumentList.Arguments.Count == 1:
                return nameOf.ArgumentList.Arguments[0].Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    _ => null,
                };
            case LambdaExpressionSyntax lambda:
            {
                var parameter = Parameters(lambda).FirstOrDefault();
                var names = new List<string>();
                var e = lambda.ExpressionBody;
                while (e is MemberAccessExpressionSyntax ma)
                {
                    names.Insert(0, ma.Name.Identifier.ValueText);
                    e = ma.Expression;
                }
                if (e is not IdentifierNameSyntax root || root.Identifier.ValueText != parameter || names.Count == 0) return null;
                // Use the member's declared casing.
                var member = destination.GetMembers().Concat(BaseMembers(destination)).FirstOrDefault(m => m.Name == names[0]);
                if (member is not null) names[0] = member.Name;
                return string.Join(".", names);
            }
            default:
                return null;
        }
    }

    private static IEnumerable<ISymbol> BaseMembers(ITypeSymbol type)
    {
        for (var t = type.BaseType; t is not null; t = t.BaseType)
        {
            foreach (var m in t.GetMembers()) yield return m;
        }
    }

    /// <summary>
    /// "A.B.GetC()" if the lambda body is a chain of member reads on its parameter (properties, fields and
    /// parameterless instance methods); null otherwise.
    /// </summary>
    private static string? SourcePath(LambdaExpressionSyntax lambda, SemanticModel? model = null)
    {
        var parameter = Parameters(lambda).FirstOrDefault();
        if (parameter is null) return null;
        var parts = new List<string>();
        var e = lambda.ExpressionBody;
        while (true)
        {
            switch (e)
            {
                case MemberAccessExpressionSyntax ma when ma.IsKind(SyntaxKind.SimpleMemberAccessExpression):
                    parts.Insert(0, ma.Name.Identifier.ValueText);
                    e = ma.Expression;
                    continue;
                case InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0, Expression: MemberAccessExpressionSyntax target } inv:
                {
                    // Only instance methods (not LINQ extension methods) are plain member reads.
                    var symbol = model?.GetSymbolInfo(inv).Symbol as IMethodSymbol;
                    if (symbol is null || symbol.IsExtensionMethod || symbol.IsStatic) return null;
                    parts.Insert(0, target.Name.Identifier.ValueText + "()");
                    e = target.Expression;
                    continue;
                }
                case IdentifierNameSyntax id when id.Identifier.ValueText == parameter && parts.Count > 0:
                    return string.Join(".", parts);
                default:
                    return null;
            }
        }
    }

    private static bool IsInterpolated(ExpressionSyntax e) => e is InterpolatedStringExpressionSyntax;

    private static bool HasMemberChain(LambdaExpressionSyntax lambda)
    {
        var parameter = Parameters(lambda).FirstOrDefault();
        return lambda.Body.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>()
            .Any(ma => ma.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax id } && id.Identifier.ValueText == parameter);
    }

    private static bool UsesParameter(LambdaExpressionSyntax lambda, string name) =>
        lambda.Body.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(i => i.Identifier.ValueText == name && !IsMemberName(i));

    private static bool IsMemberName(IdentifierNameSyntax id) =>
        id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id
        || id.Parent is MemberBindingExpressionSyntax
        || id.Parent is NameColonSyntax
        || id.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax } assignment && assignment.Left == id;

    // ------------------------------------------------------------------ transplanting code

    /// <summary>
    /// The lambda body with its parameters renamed (first to <c>source</c>, second to <c>destination</c>, ...).
    /// <paramref name="usesExtra"/> is set when further parameters (ResolutionContext, member values) are used.
    /// </summary>
    private string Transplant(LambdaExpressionSyntax lambda, string[] names, out bool usesExtra)
    {
        var parameters = Parameters(lambda);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        usesExtra = false;
        for (var i = 0; i < parameters.Count && i < names.Length; i++)
        {
            if (parameters[i] != "_") renames[parameters[i]] = names[i];
        }

        var extra = parameters.Skip(names.Length).Where(p => p != "_").ToHashSet(StringComparer.Ordinal);
        var rewriter = new Renamer(renames, this);
        var rewritten = (CSharpSyntaxNode)rewriter.Visit(lambda.Body);
        // Parameters beyond source/destination (member values, ResolutionContext) that are still used after rewriting.
        usesExtra = rewritten.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(i => extra.Contains(i.Identifier.ValueText) && !IsMemberName(i));
        return rewritten.ToFullString().Trim();
    }

    private sealed class Renamer(Dictionary<string, string> renames, AutoMapperImporter importer) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (!IsMemberName(node) && renames.TryGetValue(node.Identifier.ValueText, out var replacement))
            {
                return node.WithIdentifier(SyntaxFactory.Identifier(node.Identifier.LeadingTrivia, replacement, node.Identifier.TrailingTrivia));
            }
            return base.VisitIdentifierName(node);
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            // ctx.Mapper.Map<TDest>(value) / mapper.Map<TDest>(value) -> value.ToTDest()
            if (node.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.ValueText: "Map", TypeArgumentList.Arguments.Count: 1 } g }
                && node.ArgumentList.Arguments.Count == 1)
            {
                var target = g.TypeArgumentList.Arguments[0];
                var argument = (ExpressionSyntax)Visit(node.ArgumentList.Arguments[0].Expression)!;
                var receiver = argument is IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax
                    ? argument.WithoutTrivia().ToFullString()
                    : "(" + argument.WithoutTrivia().ToFullString() + ")";
                string? replacement = null;
                if (importer.MethodFor(target) is { } method)
                {
                    replacement = $"{receiver}.{method}()";
                }
                else if (target is GenericNameSyntax { TypeArgumentList.Arguments.Count: 1 } list
                         && list.Identifier.ValueText is "List" or "IList" or "ICollection" or "IEnumerable" or "IReadOnlyList" or "IReadOnlyCollection"
                         && importer.MethodFor(list.TypeArgumentList.Arguments[0]) is { } elementMethod)
                {
                    replacement = $"{receiver}.Select(x => x.{elementMethod}()).ToList()";
                }
                else if (target is ArrayTypeSyntax array && importer.MethodFor(array.ElementType) is { } arrayMethod)
                {
                    replacement = $"{receiver}.Select(x => x.{arrayMethod}()).ToArray()";
                }
                if (replacement is not null) return SyntaxFactory.ParseExpression(replacement).WithTriviaFrom(node);
            }
            return base.VisitInvocationExpression(node);
        }
    }

    /// <summary>The create method name for a destination type written in code, if that type has an imported map.</summary>
    private string? MethodFor(TypeSyntax type)
    {
        var name = type switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText,
            QualifiedNameSyntax q => q.Right.Identifier.ValueText,
            _ => null,
        };
        if (name is null) return null;
        var matches = _maps.Where(m => m.Destination.Name == name).Select(m => m.Destination).Distinct(SymbolEqualityComparer.Default).ToList();
        return matches.Count == 1 ? "To" + TypeNamer.IdentifierFor((ITypeSymbol)matches[0]!) : null;
    }

    /// <summary>Rewrites type references in an expression to fully qualified names so it can be used anywhere.</summary>
    private static string Qualify(ExpressionSyntax expression, SemanticModel model)
    {
        if (expression is LiteralExpressionSyntax) return expression.ToString();
        var symbol = model.GetSymbolInfo(expression).Symbol;
        if (symbol is IFieldSymbol or IPropertySymbol && symbol.IsStatic && symbol.ContainingType is { } type)
        {
            return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + symbol.Name;
        }
        return expression.ToString();
    }

    private void AddHook(ImportedMap map, HookKind kind, string? member, string body, bool isExpression, InvocationExpressionSyntax origin,
        IEnumerable<string> extraComments, bool block = false)
    {
        var key = new HookKey(HookKey.Normalize(map.Source), HookKey.Normalize(map.Destination), kind, member);
        var comments = new List<string> { $"Imported from AutoMapper ({Where(origin)}):" };
        comments.AddRange(CallText(origin).Split('\n').Select(l => "  " + l));
        comments.AddRange(extraComments);
        _result.Hooks[key] = new HookImplementation
        {
            Body = block ? "{\n    " + body + "\n}" : body,
            IsExpression = isExpression && !block,
            Usings = UsingsFor(origin),
            Comments = comments,
        };
    }

    private void AddBeforeAfter(ImportedMap map, HookKind kind, List<string> bodies)
    {
        if (bodies.Count == 0) return;
        if (kind == HookKind.BeforeMap) map.Definition.BeforeMap = true;
        else map.Definition.AfterMap = true;
        var key = new HookKey(HookKey.Normalize(map.Source), HookKey.Normalize(map.Destination), kind, null);
        var lines = string.Join("\n", bodies.SelectMany(b => b.Split('\n'))).Split('\n').Select(l => "    " + l.TrimEnd());
        _result.Hooks[key] = new HookImplementation
        {
            Body = "{\n" + string.Join("\n", lines) + "\n}",
            Usings = UsingsFor(null, map),
            Comments = ["Imported from AutoMapper " + kind + " actions."],
        };
    }

    private readonly Dictionary<SyntaxTree, List<string>> _usings = [];

    private List<string> UsingsFor(SyntaxNode? origin, ImportedMap? map = null)
    {
        var tree = origin?.SyntaxTree ?? _compilation.SyntaxTrees.FirstOrDefault(t => map is not null && t.FilePath.Length > 0 && map.Location.StartsWith(Relative(t.FilePath), StringComparison.Ordinal));
        if (tree is null) return [];
        if (_usings.TryGetValue(tree, out var cached)) return cached;
        var root = (CompilationUnitSyntax)tree.GetRoot();
        var usings = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
            .Where(u => u.Alias is null && u.StaticKeyword.IsKind(SyntaxKind.None) && u.Name is not null)
            .Select(u => u.Name!.ToString())
            .Where(n => n != "AutoMapper" && !n.StartsWith("AutoMapper.", StringComparison.Ordinal))
            .ToList();
        // Types in the profile's own namespace are in scope there.
        foreach (var ns in root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>()) usings.Add(ns.Name.ToString());
        _usings[tree] = usings = usings.Distinct().ToList();
        return usings;
    }

    // ------------------------------------------------------------------ profile-level settings

    private void ImportProfileSettings(ClassDeclarationSyntax owner, SemanticModel model)
    {
        foreach (var assignment in owner.DescendantNodes().OfType<AssignmentExpressionSyntax>())
        {
            if (assignment.Left is not IdentifierNameSyntax { Identifier.ValueText: var name }) continue;
            switch (name)
            {
                case "AllowNullCollections":
                {
                    var (className, ns) = MapperFor(owner, model);
                    var key = ns.Length == 0 ? className : ns + "." + className;
                    if (_mappers.TryGetValue(key, out var mapper) && assignment.Right is LiteralExpressionSyntax literal)
                    {
                        mapper.Options ??= new MapOptions();
                        mapper.Options.NullCollections = literal.IsKind(SyntaxKind.TrueLiteralExpression) ? NullCollectionHandling.Null : NullCollectionHandling.Empty;
                    }
                    break;
                }
                case "AllowNullDestinationValues":
                    break;
                case "ShouldMapProperty":
                case "ShouldMapField":
                case "ShouldMapMethod":
                case "SourceMemberNamingConvention":
                case "DestinationMemberNamingConvention":
                    Unsupported(owner, assignment, $"The profile setting '{name}' is not supported; configure affected members explicitly.");
                    break;
            }
        }

        foreach (var invocation in owner.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var name = invocation.Expression is IdentifierNameSyntax id ? id.Identifier.ValueText : null;
            if (name is "RecognizePrefixes" or "RecognizePostfixes" or "RecognizeDestinationPrefixes" or "RecognizeDestinationPostfixes"
                or "ReplaceMemberName" or "AddGlobalIgnore" or "ClearPrefixes" or "ValueTransformers" or "ForAllMaps" or "ForAllPropertyMaps")
            {
                Unsupported(owner, invocation, $"The profile setting '{name}' is not supported; configure affected members explicitly.");
            }
        }
    }

    // ------------------------------------------------------------------ reverse maps

    private void FinishReverseMaps()
    {
        foreach (var reverse in _maps.Where(m => m.ReverseOf is not null))
        {
            var forward = reverse.ReverseOf!;
            if (forward.Definition.Members is null) continue;
            foreach (var (member, cfg) in forward.Definition.Members)
            {
                if (cfg.From is not { Length: > 0 } from || member.Contains('.') || from.Contains("()", StringComparison.Ordinal)) continue;
                reverse.Definition.Members ??= new Dictionary<string, MemberConfig>(StringComparer.OrdinalIgnoreCase);
                if (!reverse.Definition.Members.ContainsKey(from)) reverse.Definition.Members[from] = new MemberConfig { From = member };
            }
        }
    }

    // ------------------------------------------------------------------ usages

    private void ScanUsages()
    {
        foreach (var tree in _compilation.SyntaxTrees)
        {
            var model = _compilation.GetSemanticModel(tree);
            foreach (var invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is not MemberAccessExpressionSyntax ma) continue;
                var name = ma.Name.Identifier.ValueText;
                if (name is not ("Map" or "ProjectTo")) continue;
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method) continue;
                var containing = method.ContainingType?.ToDisplayString() ?? "";
                if (!containing.StartsWith("AutoMapper.", StringComparison.Ordinal)) continue;

                var args = invocation.ArgumentList.Arguments;
                if (name == "ProjectTo" && method.TypeArguments.Length >= 1)
                {
                    // AutoMapper declares ProjectTo on the non-generic IQueryable: take the element type from the query expression.
                    var query = method.ReducedFrom is not null ? ma.Expression : args.Count > 0 ? args[0].Expression : null;
                    var element = query is null ? null : ElementOf(model.GetTypeInfo(query).Type);
                    var target = FindMap(element, method.TypeArguments[0]);
                    if (target is not null)
                    {
                        target.Methods.Add(MapMethodKinds.Projection);
                        var cls = target.Mapper.Class;
                        var receiver = method.IsExtensionMethod ? ma.Expression.ToString() : args.Count > 0 ? args[0].Expression.ToString() : "query";
                        _result.CallSites.Add(new CallSite(Where(invocation), invocation.ToString(),
                            $"{receiver}.Select({cls}.{TypeNamer.IdentifierFor(Strip(target.Destination))}Projection)"));
                    }
                    continue;
                }

                if (name != "Map") continue;
                if (args.Count == 1 && method.TypeArguments.Length >= 1)
                {
                    var sourceType = model.GetTypeInfo(args[0].Expression).Type;
                    var destination = method.TypeArguments[^1];
                    var map = FindMap(sourceType, destination);
                    if (map is not null)
                    {
                        map.Methods.Add(MapMethodKinds.Create);
                        _result.CallSites.Add(new CallSite(Where(invocation), invocation.ToString(), $"{Receiver(args[0].Expression)}.{CreateName(map)}()"));
                        continue;
                    }
                    // Collections: Map<List<Dto>>(entities)
                    if (ElementOf(sourceType) is { } se && ElementOf(destination) is { } de && FindMap(se, de) is { } elementMap)
                    {
                        elementMap.Methods.Add(MapMethodKinds.Collection);
                        _result.CallSites.Add(new CallSite(Where(invocation), invocation.ToString(),
                            $"{Receiver(args[0].Expression)}.{CreateName(elementMap)}List()"));
                    }
                }
                else if (args.Count >= 2)
                {
                    var sourceType = model.GetTypeInfo(args[0].Expression).Type;
                    var destinationType = model.GetTypeInfo(args[1].Expression).Type;
                    var map = FindMap(sourceType, destinationType);
                    if (map is not null)
                    {
                        map.Methods.Add(MapMethodKinds.Update);
                        _result.CallSites.Add(new CallSite(Where(invocation), invocation.ToString(),
                            $"{Receiver(args[0].Expression)}.MapTo({args[1].Expression})"));
                    }
                }
            }
        }

        static string Receiver(ExpressionSyntax e) => e is IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax or ThisExpressionSyntax
            ? e.ToString()
            : "(" + e + ")";
    }

    private static string CreateName(ImportedMap map) => map.Definition.MethodName ?? "To" + TypeNamer.IdentifierFor(map.Destination);

    private ITypeSymbol? ElementOf(ITypeSymbol? type)
    {
        if (type is null || type.SpecialType == SpecialType.System_String) return null;
        if (type is IArrayTypeSymbol array) return array.ElementType;
        var enumerable = _compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T);
        if (type is INamedTypeSymbol named && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, enumerable)) return named.TypeArguments[0];
        return type.AllInterfaces.FirstOrDefault(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, enumerable))?.TypeArguments[0];
    }

    private ImportedMap? FindMap(ITypeSymbol? source, ITypeSymbol? destination)
    {
        if (source is null || destination is null) return null;
        var exact = _maps.FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.Source, source) && SymbolEqualityComparer.Default.Equals(m.Destination, destination));
        if (exact is not null) return exact;
        // The static type of the argument may be derived from the map's source type.
        for (var t = source.BaseType; t is not null; t = t.BaseType)
        {
            var match = _maps.FirstOrDefault(m => SymbolEqualityComparer.Default.Equals(m.Source, t) && SymbolEqualityComparer.Default.Equals(m.Destination, destination));
            if (match is not null) return match;
        }
        return null;
    }

    // ------------------------------------------------------------------ reporting

    private void Unsupported(ClassDeclarationSyntax? owner, SyntaxNode node, string message)
    {
        Report(DiagnosticIds.ImportUnsupported, Severity.Warning, $"{Where(node)}: {message}");
        Todo(owner, node, message);
    }

    private void Review(ClassDeclarationSyntax? owner, SyntaxNode node, string message)
    {
        Report(DiagnosticIds.ImportReview, Severity.Warning, $"{Where(node)}: {message}");
        Todo(owner, node, message);
    }

    private void Todo(ClassDeclarationSyntax? owner, SyntaxNode node, string message)
    {
        var model = _compilation.GetSemanticModel(node.SyntaxTree);
        var (className, ns) = MapperFor(owner, model);
        var key = ns.Length == 0 ? className : ns + "." + className;
        if (!_result.Artifacts.TryGetValue(key, out var artifacts)) _result.Artifacts[key] = artifacts = new ClassImportArtifacts();
        if (artifacts.Comments.Count == 0)
        {
            artifacts.Comments.Add("TODO(MapMaker): AutoMapper configuration that was not translated automatically.");
            artifacts.Comments.Add("Port it by hand (see the MapMaker README for the equivalent options), then delete these comments.");
        }
        artifacts.Comments.Add("");
        artifacts.Comments.Add($"{Where(node)}: {message}");
        foreach (var line in CallText(node).Split('\n')) artifacts.Comments.Add("    " + line);
    }

    private void Report(string id, Severity severity, string message) => _result.Diagnostics.Add(new MapDiagnostic(id, severity, message));

    private string Where(SyntaxNode node)
    {
        var span = Anchor(node).GetLocation().GetLineSpan();
        return $"{Relative(span.Path)}:{span.StartLinePosition.Line + 1}";
    }

    private string Relative(string path)
    {
        if (string.IsNullOrEmpty(path)) return "<source>";
        if (_options.BaseDirectory is { } baseDir)
        {
            var relative = Path.GetRelativePath(baseDir, path);
            if (!relative.StartsWith("..", StringComparison.Ordinal)) return relative.Replace('\\', '/');
        }
        return Path.GetFileName(path);
    }

    /// <summary>The text of one fluent call (".ForMember(...)") rather than the whole chain before it.</summary>
    private static string CallText(SyntaxNode node) =>
        node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } inv && ma.Expression is InvocationExpressionSyntax
            ? OneLine(SyntaxFactory.ParseExpression("_." + ma.Name + inv.ArgumentList.ToFullString()))[1..]
            : OneLine(node);

    private static SyntaxNode Anchor(SyntaxNode node) =>
        node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } ? ma.Name : node;

    private static string OneLine(SyntaxNode node)
    {
        var text = node.ToString();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length == 1) return text.Trim();
        var indent = lines.Skip(1).Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        return string.Join("\n", lines.Select((l, i) => i == 0 ? l.Trim() : l.Length >= indent ? l[indent..].TrimEnd() : l.Trim()));
    }

    private static string Unbrace(string block)
    {
        var trimmed = block.Trim();
        if (trimmed.StartsWith('{') && trimmed.EndsWith('}')) trimmed = trimmed[1..^1];
        var lines = trimmed.Split('\n').SkipWhile(l => l.Trim().Length == 0).Reverse().SkipWhile(l => l.Trim().Length == 0).Reverse().ToList();
        var indent = lines.Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        return string.Join("\n", lines.Select(l => l.Length >= indent ? l[indent..].TrimEnd() : l.Trim()));
    }
}
