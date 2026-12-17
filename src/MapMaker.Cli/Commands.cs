using System.Text;
using MapMaker.Analysis;
using MapMaker.Configuration;
using MapMaker.Emit;
using MapMaker.Engine;
using MapMaker.Import;
using MapMaker.Planning;

namespace MapMaker.Cli;

public static class ExitCodes
{
    public const int Success = 0;
    public const int Errors = 1;
    public const int OutOfDate = 2;
    public const int Usage = 3;
}

public sealed record CommonOptions(string ConfigPath, bool Restore, string? Configuration, bool Verbose)
{
    public string ConfigDirectory => Path.GetDirectoryName(Path.GetFullPath(ConfigPath))!;
    public LoadOptions Load => new(Restore, Configuration);
}

public static class Commands
{
    public const string DefaultConfigFile = "mapmaker.json";

    // ---------------------------------------------------------------- init

    public static int Init(CommonOptions common, string? project, string? ns, string? output, bool force)
    {
        var configPath = Path.GetFullPath(common.ConfigPath);
        if (File.Exists(configPath) && !force)
        {
            Console.Error.WriteLine($"error: {configPath} already exists (use --force to overwrite).");
            return ExitCodes.Usage;
        }

        var directory = Path.GetDirectoryName(configPath)!;
        project ??= FindProject(directory);
        var config = new MapMakerConfig
        {
            Project = project is null ? null : RelativePath(directory, Path.GetFullPath(project)),
            Output = output ?? "Mapping",
            Namespace = ns ?? (project is null ? "Mapping" : Path.GetFileNameWithoutExtension(project) + ".Mapping"),
            Mappers =
            [
                new MapperConfig { Class = "Mappings", Maps = [] },
            ],
        };
        Directory.CreateDirectory(directory);
        ConfigSerializer.Save(config, configPath);
        Console.WriteLine($"Created {configPath}");
        if (project is null) Console.WriteLine("No project found: set \"project\" (or \"assemblies\") in the file.");
        Console.WriteLine("Add maps with 'mapmaker add <Source> <Destination>', then run 'mapmaker generate'.");
        return ExitCodes.Success;
    }

    // ---------------------------------------------------------------- add

    public static int Add(CommonOptions common, string source, string destination, string? mapper, IReadOnlyList<string>? methods,
        bool reverse, string? methodName)
    {
        var configPath = Path.GetFullPath(common.ConfigPath);
        var config = ConfigSerializer.Load(configPath);

        MapperConfig target;
        if (mapper is not null)
        {
            target = config.Mappers.FirstOrDefault(m => string.Equals(m.Class, mapper, StringComparison.Ordinal))
                     ?? AddMapper(config, mapper);
        }
        else if (config.Mappers.Count == 1)
        {
            target = config.Mappers[0];
        }
        else if (config.Mappers.Count == 0)
        {
            target = AddMapper(config, "Mappings");
        }
        else
        {
            Console.Error.WriteLine("error: the configuration has several mappers; choose one with --mapper: "
                                    + string.Join(", ", config.Mappers.Select(m => m.Class)));
            return ExitCodes.Usage;
        }

        if (config.Mappers.SelectMany(m => m.Maps).Any(m => m.Source == source && m.Destination == destination))
        {
            Console.Error.WriteLine($"error: a map from {source} to {destination} already exists.");
            return ExitCodes.Usage;
        }

        foreach (var method in methods ?? [])
        {
            if (!MapMethodKinds.All.Contains(method, StringComparer.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"error: unknown method kind '{method}' (expected {string.Join(", ", MapMethodKinds.All)}).");
                return ExitCodes.Usage;
            }
        }

        target.Maps.Add(new MapDefinition
        {
            Source = source,
            Destination = destination,
            MethodName = methodName,
            Methods = methods is { Count: > 0 } ? methods.Select(m => m.ToLowerInvariant()).ToList() : null,
            Reverse = reverse ? true : null,
        });
        ConfigSerializer.Save(config, configPath);
        Console.WriteLine($"Added {source} -> {destination}{(reverse ? " (and reverse)" : "")} to {target.Class}.");
        return ExitCodes.Success;
    }

    private static MapperConfig AddMapper(MapMakerConfig config, string name)
    {
        var mapper = new MapperConfig { Class = name };
        config.Mappers.Add(mapper);
        return mapper;
    }

    // ---------------------------------------------------------------- generate / check

    public static async Task<int> GenerateAsync(CommonOptions common, bool check, bool verify, CancellationToken cancellationToken)
    {
        var configPath = Path.GetFullPath(common.ConfigPath);
        var reporter = new ConsoleReporter(common.Verbose, Path.GetFileName(configPath));
        var config = ConfigSerializer.Load(configPath);
        var target = await ProjectLoader.LoadAsync(config, common.ConfigDirectory, common.Load, reporter, cancellationToken);

        var result = Run(config, common.ConfigDirectory, target, verify, null, null, reporter);
        return check ? Check(result, reporter) : Write(result, reporter);
    }

    private static GenerationResult Run(MapMakerConfig config, string configDirectory, LoadedTarget target, bool verify,
        IReadOnlyDictionary<HookKey, HookImplementation>? hooks, IReadOnlyDictionary<string, ClassImportArtifacts>? artifacts, IReporter reporter)
    {
        var result = MapMakerEngine.Generate(new GenerationRequest
        {
            Config = config,
            OutputDirectory = Path.Combine(configDirectory, config.Output),
            Compilations = target.Compilations,
            CompilationLabels = target.Labels,
            Capabilities = target.Capabilities,
            Verify = verify,
            HookImplementations = hooks,
            ClassArtifacts = artifacts,
        });

        reporter.Verbose($"Target: {target.Description}");
        reporter.Verbose($"Generating C# {Describe(result.Capabilities)}");
        foreach (var diagnostic in result.Diagnostics) reporter.Diagnostic(diagnostic);
        return result;
    }

    private static string Describe(TargetCapabilities caps)
    {
        var parts = new List<string> { Microsoft.CodeAnalysis.CSharp.LanguageVersionFacts.ToDisplayString(caps.LanguageVersion) };
        if (caps.NullableReferenceTypes) parts.Add("nullable");
        if (caps.CollectionExpressions) parts.Add("collection expressions");
        if (caps.FileScopedNamespaces) parts.Add("file-scoped namespaces");
        if (caps.ArgumentNullExceptionThrowIfNull) parts.Add("ThrowIfNull");
        return string.Join(", ", parts);
    }

    private static int Write(GenerationResult result, IReporter reporter)
    {
        var written = 0;
        var unchanged = 0;
        foreach (var file in result.Files)
        {
            var existing = File.Exists(file.Path) ? File.ReadAllText(file.Path) : null;
            if (existing == file.Content)
            {
                unchanged++;
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
            File.WriteAllText(file.Path, file.Content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            written++;
            var verb = existing is null ? "created" : file.Kind == GeneratedFileKind.Customization ? "added stubs to" : "updated";
            reporter.Info($"  {verb} {RelativePath(Environment.CurrentDirectory, file.Path)}");
        }
        foreach (var stale in result.StaleFiles)
        {
            File.Delete(stale);
            reporter.Info($"  deleted {RelativePath(Environment.CurrentDirectory, stale)} (no longer configured)");
        }

        var errors = result.Diagnostics.Count(d => d.Severity == Severity.Error);
        var warnings = result.Diagnostics.Count(d => d.Severity == Severity.Warning);
        var maps = result.Classes.Sum(c => c.Maps.Count);
        reporter.Info($"{maps} map(s) in {result.Classes.Count} class(es): {written} file(s) written, {unchanged} unchanged, "
                      + $"{result.StaleFiles.Count} deleted; {errors} error(s), {warnings} warning(s).");
        return errors > 0 ? ExitCodes.Errors : ExitCodes.Success;
    }

    private static int Check(GenerationResult result, IReporter reporter)
    {
        var outOfDate = new List<string>();
        foreach (var file in result.Files)
        {
            var existing = File.Exists(file.Path) ? File.ReadAllText(file.Path) : null;
            if (existing == file.Content) continue;
            outOfDate.Add(existing is null ? $"missing: {file.Path}"
                : file.Kind == GeneratedFileKind.Customization ? $"missing hook stubs: {file.Path}"
                : $"out of date: {file.Path}");
        }
        outOfDate.AddRange(result.StaleFiles.Select(f => $"stale: {f}"));
        foreach (var line in outOfDate) reporter.Warning(line);

        if (result.HasErrors) return ExitCodes.Errors;
        if (outOfDate.Count > 0)
        {
            reporter.Error("Generated mapping code is out of date; run 'mapmaker generate'.");
            return ExitCodes.OutOfDate;
        }
        reporter.Info("Generated mapping code is up to date.");
        return ExitCodes.Success;
    }

    // ---------------------------------------------------------------- import-automapper

    public static async Task<int> ImportAutoMapperAsync(CommonOptions common, string? project, string? ns, string? output,
        IReadOnlyList<string>? methods, bool scanUsages, bool generate, bool force, string? reportPath, CancellationToken cancellationToken)
    {
        var configPath = Path.GetFullPath(common.ConfigPath);
        var directory = common.ConfigDirectory;
        var reporter = new ConsoleReporter(common.Verbose, null);
        if (File.Exists(configPath) && !force)
        {
            reporter.Error($"{configPath} already exists (use --force to replace it).");
            return ExitCodes.Usage;
        }

        project ??= FindProject(directory) ?? throw new MapMakerException("No project found: pass --project.");
        var projectPath = Path.GetFullPath(project);
        var target = await ProjectLoader.LoadProjectAsync(projectPath, null, common.Load, reporter, cancellationToken);

        var importer = new AutoMapperImporter(target.Compilations[0], new AutoMapperImportOptions
        {
            Namespace = ns,
            BaseDirectory = directory,
            ScanUsages = scanUsages,
            DefaultMethods = methods is { Count: > 0 } ? methods : [MapMethodKinds.Create],
        });
        var import = importer.Import();
        import.Config.Project = RelativePath(directory, projectPath);
        if (output is not null) import.Config.Output = output;
        import.Config.Namespace ??= ns;

        foreach (var diagnostic in import.Diagnostics) reporter.Diagnostic(diagnostic);
        if (import.MapCount == 0)
        {
            reporter.Error("No AutoMapper CreateMap calls were found in the project.");
            return ExitCodes.Errors;
        }

        ConfigSerializer.Save(import.Config, configPath);
        reporter.Info($"Imported {import.MapCount} map(s) from {import.ProfileCount} profile(s) into {RelativePath(Environment.CurrentDirectory, configPath)}");

        var exit = ExitCodes.Success;
        GenerationResult? result = null;
        if (generate)
        {
            // Hook bodies only go into customization files that do not exist yet; existing files keep what they have.
            result = Run(import.Config, directory, target, verify: true, import.Hooks, import.Artifacts, reporter);
            exit = Write(result, reporter);
        }

        reportPath ??= Path.Combine(directory, "automapper-migration.md");
        File.WriteAllText(reportPath, MigrationReport(import, result));
        reporter.Info($"Migration notes: {RelativePath(Environment.CurrentDirectory, reportPath)}");
        if (import.CallSites.Count > 0)
            reporter.Info($"{import.CallSites.Count} AutoMapper call site(s) to replace; see the migration notes.");
        return exit;
    }

    private static string MigrationReport(AutoMapperImportResult import, GenerationResult? result)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# AutoMapper migration notes");
        sb.AppendLine();
        sb.AppendLine($"Imported {import.MapCount} map(s) from {import.ProfileCount} profile(s).");
        sb.AppendLine();
        sb.AppendLine("1. Review the generated `*.g.cs` files and the hand-written `*.cs` files next to them.");
        sb.AppendLine("   Search the hand-written files for `TODO` and `REVIEW`: these mark behavior that was configured");
        sb.AppendLine("   in AutoMapper and could not be translated automatically.");
        sb.AppendLine("2. Replace the call sites below.");
        sb.AppendLine("3. Delete the AutoMapper profiles, the `IMapper` registrations and the package reference.");
        sb.AppendLine("4. Run `mapmaker generate` whenever the types change (`mapmaker check` in CI).");
        sb.AppendLine();

        if (import.CallSites.Count > 0)
        {
            sb.AppendLine("## Call sites");
            sb.AppendLine();
            sb.AppendLine("| Location | AutoMapper | Replacement |");
            sb.AppendLine("|---|---|---|");
            foreach (var site in import.CallSites)
            {
                sb.AppendLine($"| {Cell(site.Location)} | `{Cell(site.Original)}` | `{Cell(site.Replacement)}` |");
            }
            sb.AppendLine();
        }

        var notes = import.Diagnostics.Concat(result?.Diagnostics ?? []).Where(d => d.Severity >= Severity.Warning || d.Id is DiagnosticIds.ImportReview).ToList();
        if (notes.Count > 0)
        {
            sb.AppendLine("## Diagnostics");
            sb.AppendLine();
            foreach (var diagnostic in notes) sb.AppendLine($"- {diagnostic}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string Cell(string text) => text.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");

    // ---------------------------------------------------------------- info

    public static async Task<int> InfoAsync(CommonOptions common, CancellationToken cancellationToken)
    {
        var configPath = Path.GetFullPath(common.ConfigPath);
        var reporter = new ConsoleReporter(common.Verbose, Path.GetFileName(configPath));
        var config = ConfigSerializer.Load(configPath);
        var target = await ProjectLoader.LoadAsync(config, common.ConfigDirectory, common.Load, reporter, cancellationToken);

        Console.WriteLine($"Target: {target.Description}");
        var perTarget = target.Capabilities is { } fixedCaps
            ? [fixedCaps]
            : target.Compilations.Select((c, i) => TargetCapabilities.FromCompilation(c, target.Labels[i])).ToList();
        foreach (var caps in perTarget) Console.WriteLine($"  {caps.Description}: C# {Describe(caps)}");
        var effective = TargetCapabilities.Intersect(perTarget).Apply(config.CodeGen ?? new CodeGenConfig());
        Console.WriteLine($"Generated code uses: C# {Describe(effective)}");
        Console.WriteLine($"Mappers: {config.Mappers.Count}, maps: {config.Mappers.Sum(m => m.Maps.Count)}");
        return ExitCodes.Success;
    }

    // ---------------------------------------------------------------- helpers

    private static string? FindProject(string directory)
    {
        var projects = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.csproj") : [];
        return projects.Length == 1 ? projects[0] : null;
    }

    private static string RelativePath(string from, string to)
    {
        var relative = Path.GetRelativePath(from, to);
        return relative.Replace('\\', '/');
    }
}
