using System.Reflection;
using System.Runtime.Loader;
using MapMaker.Analysis;
using MapMaker.Configuration;
using MapMaker.Emit;
using MapMaker.Engine;
using MapMaker.Planning;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MapMaker.Tests;

public enum Target
{
    Net10,
    NetStandard20,
    Net472,
}

/// <summary>Builds in-memory projects, runs the generator and executes the result.</summary>
public static class Harness
{
    public const string OutputDirectory = "/project/Mapping";

    public static IEnumerable<MetadataReference> References(Target target) => target switch
    {
        Target.Net10 => Basic.Reference.Assemblies.Net100.References.All,
        Target.NetStandard20 => Basic.Reference.Assemblies.NetStandard20.References.All,
        Target.Net472 => Basic.Reference.Assemblies.Net472.References.All,
        _ => throw new ArgumentOutOfRangeException(nameof(target)),
    };

    public static CSharpCompilation CreateCompilation(string source, Target target = Target.Net10, LanguageVersion? languageVersion = null,
        bool? nullable = null, IEnumerable<(string Path, string Content)>? extraFiles = null, IEnumerable<MetadataReference>? extraReferences = null)
    {
        var lang = languageVersion ?? (target == Target.Net10 ? LanguageVersion.CSharp14 : LanguageVersion.CSharp7_3);
        var nrt = nullable ?? lang >= LanguageVersion.CSharp8;
        var parse = new CSharpParseOptions(lang);
        var trees = new List<SyntaxTree> { CSharpSyntaxTree.ParseText(source, parse, "/project/Domain.cs") };
        foreach (var (path, content) in extraFiles ?? []) trees.Add(CSharpSyntaxTree.ParseText(content, parse, path));
        return CSharpCompilation.Create(
            "TestProject_" + Guid.NewGuid().ToString("N"),
            trees,
            References(target).Concat(extraReferences ?? []),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: nrt ? NullableContextOptions.Enable : NullableContextOptions.Disable));
    }

    public static Run Generate(string source, string configJson, Target target = Target.Net10, LanguageVersion? languageVersion = null,
        bool? nullable = null, Dictionary<string, string>? existingFiles = null,
        IReadOnlyDictionary<HookKey, HookImplementation>? hooks = null, IReadOnlyDictionary<string, ClassImportArtifacts>? artifacts = null,
        IEnumerable<CSharpCompilation>? additionalTargets = null)
    {
        var compilation = CreateCompilation(source, target, languageVersion, nullable,
            existingFiles?.Select(kv => (kv.Key, kv.Value)));
        var config = ConfigSerializer.Deserialize(configJson);
        var compilations = new List<Compilation> { compilation };
        compilations.AddRange(additionalTargets ?? []);
        var result = MapMakerEngine.Generate(new GenerationRequest
        {
            Config = config,
            OutputDirectory = OutputDirectory,
            Compilations = compilations,
            ReadFile = p => existingFiles is not null && existingFiles.TryGetValue(p, out var c) ? c : null,
            HookImplementations = hooks,
            ClassArtifacts = artifacts,
        });
        return new Run(compilation, result);
    }
}

public sealed class Run
{
    public Run(CSharpCompilation compilation, GenerationResult result)
    {
        Compilation = compilation;
        Result = result;
    }

    public CSharpCompilation Compilation { get; }
    public GenerationResult Result { get; }

    public string File(string name) => Result.Files.Single(f => Path.GetFileName(f.Path) == name).Content;

    public string AllGenerated => string.Join("\n\n", Result.Files.Select(f => "==== " + Path.GetFileName(f.Path) + "\n" + f.Content));

    public IEnumerable<MapDiagnostic> Errors => Result.Diagnostics.Where(d => d.Severity == Severity.Error);
    public IEnumerable<MapDiagnostic> Warnings => Result.Diagnostics.Where(d => d.Severity == Severity.Warning);

    /// <summary>Compiles the project with the generated files, replacing customization files with the given content.</summary>
    public CSharpCompilation Final(Dictionary<string, string>? customizations = null)
    {
        var parse = (CSharpParseOptions)Compilation.SyntaxTrees.First().Options;
        var files = Result.Files.Select(f =>
        {
            var name = Path.GetFileName(f.Path);
            var content = customizations is not null && customizations.TryGetValue(name, out var c) ? c : f.Content;
            return CSharpSyntaxTree.ParseText(content, parse, f.Path);
        });
        var existing = Result.Files.Select(f => f.Path).ToHashSet();
        var baseCompilation = Compilation.RemoveSyntaxTrees(Compilation.SyntaxTrees.Where(t => existing.Contains(t.FilePath)));
        return baseCompilation.AddSyntaxTrees(files);
    }

    /// <summary>Asserts there are no generator errors and that everything compiles without warnings.</summary>
    public Run AssertClean(bool allowWarnings = false)
    {
        var problems = Result.Diagnostics.Where(d => d.Severity == Severity.Error || !allowWarnings && d.Severity == Severity.Warning).ToList();
        if (problems.Count > 0)
        {
            throw new Xunit.Sdk.XunitException("Generator reported problems:\n" + string.Join("\n", problems) + "\n\n" + AllGenerated);
        }
        return this;
    }

    public Assembly Load(Dictionary<string, string>? customizations = null)
    {
        var compilation = Final(customizations);
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error || d.Severity == DiagnosticSeverity.Warning && d.Location.SourceTree?.FilePath.StartsWith(Harness.OutputDirectory, StringComparison.Ordinal) == true).ToList();
        if (!emit.Success || errors.Count > 0)
        {
            throw new Xunit.Sdk.XunitException("Compilation failed:\n" + string.Join("\n", errors) + "\n\n" + AllGenerated);
        }
        stream.Position = 0;
        var context = new AssemblyLoadContext(compilation.AssemblyName, isCollectible: true);
        return context.LoadFromStream(stream);
    }

    public object? Invoke(string type, string method, Dictionary<string, string>? customizations = null, params object?[] args)
    {
        var assembly = Load(customizations);
        var t = assembly.GetType(type) ?? throw new InvalidOperationException($"Type {type} not found.");
        var m = t.GetMethod(method, BindingFlags.Public | BindingFlags.Static) ?? throw new InvalidOperationException($"Method {method} not found.");
        try
        {
            return m.Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw new Xunit.Sdk.XunitException("Scenario threw: " + ex.InnerException + "\n\n" + AllGenerated);
        }
    }

    public string Scenario(Dictionary<string, string>? customizations = null) =>
        (string)Invoke("Demo.Scenario", "Run", customizations)!;
}
