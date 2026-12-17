using System.Diagnostics;
using MapMaker.Analysis;
using MapMaker.Configuration;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;

namespace MapMaker.Cli;

/// <summary>The compilations the generated code is planned against and verified with.</summary>
public sealed class LoadedTarget
{
    public required IReadOnlyList<Compilation> Compilations { get; init; }

    /// <summary>One label per compilation, normally the target framework.</summary>
    public required IReadOnlyList<string> Labels { get; init; }

    /// <summary>Set in assembly mode, where nothing can be detected from a project.</summary>
    public TargetCapabilities? Capabilities { get; init; }

    public string Description { get; init; } = "";
}

/// <summary>Loads a C# project (every target framework) or a set of compiled assemblies.</summary>
public static class ProjectLoader
{
    public static async Task<LoadedTarget> LoadAsync(MapMakerConfig config, string configDirectory, LoadOptions options, IReporter reporter,
        CancellationToken cancellationToken)
    {
        if (config.Project is { Length: > 0 } project)
        {
            var path = Path.GetFullPath(Path.Combine(configDirectory, project));
            return await LoadProjectAsync(path, config.CodeGen?.TargetFramework, options, reporter, cancellationToken);
        }
        if (config.Assemblies is { Count: > 0 } assemblies)
        {
            return LoadAssemblies(assemblies.Select(a => Path.GetFullPath(Path.Combine(configDirectory, a))).ToList(), config.CodeGen, reporter);
        }
        throw new MapMakerException("The configuration names neither a \"project\" nor \"assemblies\" to read types from.");
    }

    public static async Task<LoadedTarget> LoadProjectAsync(string projectPath, string? targetFramework, LoadOptions options, IReporter reporter,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(projectPath)) throw new MapMakerException($"Project not found: {projectPath}");
        if (!projectPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            throw new MapMakerException($"Only C# projects (.csproj) are supported: {projectPath}");

        if (options.Restore) await RestoreAsync(projectPath, reporter, cancellationToken);

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Design-time build: no compilation, no analyzers; we only need the compiler command line.
            ["DesignTimeBuild"] = "true",
            ["BuildingInsideVisualStudio"] = "true",
            ["SkipCompilerExecution"] = "true",
            ["ProvideCommandLineArgs"] = "true",
            ["RunAnalyzers"] = "false",
        };
        if (options.Configuration is { } configuration) properties["Configuration"] = configuration;

        reporter.Verbose($"Loading {projectPath}");
        using var workspace = MSBuildWorkspace.Create(properties);
        var failures = new List<string>();
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            if (e.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure) failures.Add(e.Diagnostic.Message);
        });

        await workspace.OpenProjectAsync(projectPath, cancellationToken: cancellationToken);
        var full = Path.GetFullPath(projectPath);
        var projects = workspace.CurrentSolution.Projects
            .Where(p => p.FilePath is { } f && string.Equals(Path.GetFullPath(f), full, StringComparison.OrdinalIgnoreCase))
            .Where(p => p.Language == LanguageNames.CSharp)
            .ToList();

        foreach (var failure in failures.Distinct()) reporter.Warning($"MSBuild: {failure}");
        if (projects.Count == 0) throw new MapMakerException($"Could not load {projectPath}.");

        if (targetFramework is { Length: > 0 })
        {
            var selected = projects.Where(p => string.Equals(TargetFrameworkOf(p), targetFramework, StringComparison.OrdinalIgnoreCase)).ToList();
            if (selected.Count == 0)
            {
                throw new MapMakerException($"Target framework '{targetFramework}' is not one of the project's: "
                                            + string.Join(", ", projects.Select(TargetFrameworkOf)));
            }
            projects = selected;
        }

        var compilations = new List<Compilation>();
        var labels = new List<string>();
        foreach (var project in projects)
        {
            var compilation = await project.GetCompilationAsync(cancellationToken)
                              ?? throw new MapMakerException($"Could not compile {project.Name}.");
            var label = TargetFrameworkOf(project) ?? project.Name;
            ReportProjectHealth(compilation, label, reporter);
            compilations.Add(compilation);
            labels.Add(label);
        }

        return new LoadedTarget
        {
            Compilations = compilations,
            Labels = labels,
            Description = $"{Path.GetFileName(projectPath)} ({string.Join(", ", labels)})",
        };
    }

    /// <summary>
    /// Assembly mode: types come from compiled assemblies, the code generation target from
    /// <c>codeGen.targetFramework</c> (default netstandard2.0, the safest choice).
    /// </summary>
    public static LoadedTarget LoadAssemblies(IReadOnlyList<string> assemblies, CodeGenConfig? codeGen, IReporter reporter)
    {
        var references = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        void Add(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!references.ContainsKey(name)) references[name] = MetadataReference.CreateFromFile(path);
        }

        foreach (var assembly in assemblies)
        {
            if (!File.Exists(assembly)) throw new MapMakerException($"Assembly not found: {assembly}");
            Add(assembly);
        }
        // Dependencies next to the assemblies.
        foreach (var directory in assemblies.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (directory is null) continue;
            foreach (var dll in Directory.EnumerateFiles(directory, "*.dll")) Add(dll);
        }
        // The running framework supplies the core library (it forwards the .NET Framework and .NET Standard type names).
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (var dll in tpa.Split(Path.PathSeparator)) Add(dll);
        }

        var targetFramework = codeGen?.TargetFramework ?? "netstandard2.0";
        var capabilities = TargetCapabilities.ForTargetFramework(targetFramework);
        var compilation = CSharpCompilation.Create("MapMaker.Generated",
            references: references.Values,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: capabilities.NullableReferenceTypes ? NullableContextOptions.Enable : NullableContextOptions.Disable));
        reporter.Verbose($"Assembly mode: {string.Join(", ", assemblies.Select(Path.GetFileName))}, generating for {targetFramework}");

        return new LoadedTarget
        {
            Compilations = [compilation],
            Labels = [targetFramework],
            Capabilities = capabilities,
            Description = $"{string.Join(", ", assemblies.Select(Path.GetFileName))} (assumed {targetFramework})",
        };
    }

    /// <summary>The target framework of one of the per-framework projects MSBuildWorkspace creates for a multi-targeted project.</summary>
    private static string? TargetFrameworkOf(Project project)
    {
        var name = project.Name;
        var open = name.LastIndexOf('(');
        if (open > 0 && name.EndsWith(')')) return name[(open + 1)..^1];
        // Single target: ask the parse options for nothing; fall back to the preprocessor symbols.
        var symbols = project.ParseOptions?.PreprocessorSymbolNames ?? [];
        return symbols.Select(TfmFromSymbol).FirstOrDefault(t => t is not null);
    }

    private static string? TfmFromSymbol(string symbol)
    {
        // NET10_0, NET8_0, NETSTANDARD2_0, NET48 (the most specific symbol has no _OR_GREATER suffix).
        if (symbol.EndsWith("_OR_GREATER", StringComparison.Ordinal)) return null;
        if (symbol.StartsWith("NETSTANDARD", StringComparison.Ordinal) && symbol.Length > "NETSTANDARD".Length)
            return "netstandard" + symbol["NETSTANDARD".Length..].Replace('_', '.');
        if (symbol.StartsWith("NETCOREAPP", StringComparison.Ordinal) && symbol.Length > "NETCOREAPP".Length)
            return "netcoreapp" + symbol["NETCOREAPP".Length..].Replace('_', '.');
        if (symbol.StartsWith("NET", StringComparison.Ordinal) && symbol.Length > 3 && char.IsDigit(symbol[3]))
        {
            var version = symbol[3..];
            return version.Contains('_') ? "net" + version.Replace('_', '.') : "net" + version;
        }
        return null;
    }

    private static void ReportProjectHealth(Compilation compilation, string label, IReporter reporter)
    {
        // Unresolved references make types invisible and produce misleading results; say so up front.
        var missing = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error && d.Id is "CS0006" or "CS0009" or "CS0012")
            .Take(3).ToList();
        foreach (var diagnostic in missing) reporter.Warning($"[{label}] {diagnostic.GetMessage()}");
        if (compilation.References.Count() <= 1)
        {
            reporter.Warning($"[{label}] The project has no resolved references. Was it restored? (run 'dotnet restore' or omit --no-restore)");
        }
    }

    private static async Task RestoreAsync(string projectPath, IReporter reporter, CancellationToken cancellationToken)
    {
        reporter.Verbose($"dotnet restore {projectPath}");
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("restore");
        start.ArgumentList.Add(projectPath);
        start.ArgumentList.Add("--verbosity");
        start.ArgumentList.Add("quiet");
        start.ArgumentList.Add("-nologo");

        using var process = Process.Start(start) ?? throw new MapMakerException("Could not start 'dotnet restore'.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
        {
            throw new MapMakerException($"'dotnet restore' failed for {projectPath}:{Environment.NewLine}{(await stdout).Trim()}{Environment.NewLine}{(await stderr).Trim()}");
        }
    }
}

public sealed record LoadOptions(bool Restore = true, string? Configuration = null);
