using MapMaker.Analysis;
using MapMaker.Engine;
using MapMaker.Planning;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MapMaker.Emit;

/// <summary>A hand-written hook implementation supplied by an importer (e.g. translated AutoMapper configuration).</summary>
public sealed class HookImplementation
{
    /// <summary>
    /// The method body: either an expression (rendered as <c>=&gt; expression;</c>) or a block including braces.
    /// Parameters are named <c>source</c> and <c>destination</c>.
    /// </summary>
    public required string Body { get; init; }

    public bool IsExpression { get; init; }

    /// <summary>Namespaces the body needs.</summary>
    public IReadOnlyList<string> Usings { get; init; } = [];

    /// <summary>Comment lines placed above the method (e.g. the original AutoMapper configuration).</summary>
    public IReadOnlyList<string> Comments { get; init; } = [];
}

/// <summary>Extra content for a customization file supplied by an importer.</summary>
public sealed class ClassImportArtifacts
{
    public List<string> Comments { get; } = [];
    public List<string> Usings { get; } = [];
}

/// <summary>
/// Creates the hand-written part of a mapper class, or adds stubs for new hooks to an existing one.
/// Existing code is never modified.
/// </summary>
public sealed class CustomizationEmitter
{
    private readonly TargetCapabilities _caps;
    private readonly IReadOnlyDictionary<HookKey, HookImplementation> _implementations;
    private readonly List<MapDiagnostic> _diagnostics;
    private readonly IReadOnlyList<string> _reservedNames;

    public CustomizationEmitter(TargetCapabilities caps, IReadOnlyDictionary<HookKey, HookImplementation>? implementations, List<MapDiagnostic> diagnostics, IReadOnlyList<string> reservedNames)
    {
        _caps = caps;
        _implementations = implementations ?? new Dictionary<HookKey, HookImplementation>();
        _diagnostics = diagnostics;
        _reservedNames = reservedNames;
    }

    /// <summary>
    /// Returns the new content of the customization file, or null if it does not need to exist / change.
    /// </summary>
    public string? Emit(MapperClassModel cls, string generatedFileName, string? existing, ClassImportArtifacts? artifacts, CSharpParseOptions parseOptions)
    {
        var hooks = MapperEmitter.HooksOf(cls).ToList();
        if (existing is null)
        {
            if (hooks.Count == 0 && (artifacts is null || artifacts.Comments.Count == 0)) return null;
            return CreateNew(cls, generatedFileName, hooks, artifacts);
        }
        return AppendMissing(cls, hooks, existing, parseOptions);
    }

    private string CreateNew(MapperClassModel cls, string generatedFileName, List<HookModel> hooks, ClassImportArtifacts? artifacts)
    {
        var namer = new TypeNamer(cls.Namespace, _caps.NullableReferenceTypes, _reservedNames);
        var body = new CodeWriter();
        var nested = cls.Namespace.Length > 0 && !_caps.FileScopedNamespaces;
        body.Indent = nested ? 1 : 0;
        body.Open($"static partial class {cls.Name}");

        if (artifacts is not null && artifacts.Comments.Count > 0)
        {
            foreach (var c in artifacts.Comments) body.Line("// " + c);
            if (hooks.Count > 0) body.Line();
        }

        var first = true;
        foreach (var hook in hooks)
        {
            if (!first) body.Line();
            first = false;
            WriteHook(body, hook, namer);
        }
        body.Close();

        foreach (var u in artifacts?.Usings ?? []) namer.AddUsing(u);

        var file = new CodeWriter();
        file.Line($"// Hand-written part of {cls.Name}. {MapperEmitter.ToolName} created this file once; it only ever appends");
        file.Line($"// stubs for newly configured hooks to it. The generated part is in {generatedFileName}.");
        if (_caps.NullableReferenceTypes) file.Line("#nullable enable");
        file.Line();
        if (namer.Usings.Count > 0)
        {
            foreach (var u in MapperEmitter.OrderUsings(namer.Usings)) file.Line($"using {u};");
            file.Line();
        }
        if (cls.Namespace.Length == 0) return file + body.ToString();
        if (_caps.FileScopedNamespaces)
        {
            file.Line($"namespace {cls.Namespace};");
            file.Line();
            return file + body.ToString();
        }
        file.Line($"namespace {cls.Namespace}");
        file.Line("{");
        return file + body.ToString() + "}\n";
    }

    private void WriteHook(CodeWriter w, HookModel hook, TypeNamer namer)
    {
        var signature = MapperEmitter.HookSignature(hook, namer, _caps);
        _implementations.TryGetValue(hook.Key, out var impl);
        foreach (var c in impl?.Comments ?? []) w.Line("// " + c);
        if (_caps.XmlDocs) w.Line($"/// <summary>{System.Security.SecurityElement.Escape(hook.Description)}</summary>");

        if (impl is not null)
        {
            foreach (var u in impl.Usings) namer.AddUsing(u);
            if (impl.IsExpression)
            {
                w.Line($"{signature} =>");
                w.Indent++;
                w.Line(impl.Body.Trim() + ";");
                w.Indent--;
            }
            else
            {
                w.Line(signature);
                w.Line(Reindent(impl.Body.Trim()));
            }
            return;
        }

        w.Line(signature);
        w.Line("{");
        if (hook.IsVoid)
        {
            w.Line("    // TODO: implement");
        }
        else
        {
            namer.AddUsing("System");
            w.Line("    throw new NotImplementedException();");
        }
        w.Line("}");
    }

    /// <summary>Removes the common leading indentation of a block so it can be re-indented.</summary>
    private static string Reindent(string block)
    {
        var lines = block.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length <= 1) return block;
        var rest = lines.Skip(1).Where(l => l.Trim().Length > 0).ToList();
        var min = rest.Count == 0 ? 0 : rest.Min(l => l.Length - l.TrimStart().Length);
        // The closing brace defines the base indentation of the block.
        var closing = lines[^1];
        var baseIndent = closing.Length - closing.TrimStart().Length;
        var strip = Math.Min(min, baseIndent);
        return string.Join("\n", lines.Select((l, i) => i == 0 || l.Length < strip ? l.TrimStart() : l[strip..]));
    }

    private string? AppendMissing(MapperClassModel cls, List<HookModel> hooks, string existing, CSharpParseOptions parseOptions)
    {
        var tree = CSharpSyntaxTree.ParseText(existing, parseOptions);
        var root = (CompilationUnitSyntax)tree.GetRoot();
        var classDecl = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .FirstOrDefault(c => c.Identifier.ValueText == cls.Name && c.Modifiers.Any(SyntaxKind.PartialKeyword));
        if (classDecl is null)
        {
            if (hooks.Count > 0)
            {
                _diagnostics.Add(new MapDiagnostic(DiagnosticIds.CustomizationError, Severity.Error,
                    $"The customization file does not contain 'static partial class {cls.Name}'; hooks cannot be added to it."));
            }
            return null;
        }

        var existingMethods = classDecl.Members.OfType<MethodDeclarationSyntax>()
            .Select(m => (m.Identifier.ValueText, m.ParameterList.Parameters.Count))
            .ToHashSet();
        var missing = hooks.Where(h => !existingMethods.Contains((h.Name, h.Parameters.Count))).ToList();
        if (missing.Count == 0) return null;

        // Render the stubs with the file's usings in scope.
        var imported = root.Usings.Select(u => u.Name?.ToString()).Where(n => n is not null).Cast<string>().ToHashSet(StringComparer.Ordinal);
        var ns = classDecl.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString() ?? "";
        var namer = new TypeNamer(ns, _caps.NullableReferenceTypes, _reservedNames);
        var stubs = new CodeWriter();
        var indent = IndentOf(classDecl) + 1;
        stubs.Indent = indent;
        foreach (var hook in missing)
        {
            stubs.Line();
            WriteHook(stubs, hook, namer);
            _diagnostics.Add(new MapDiagnostic(DiagnosticIds.HookScaffolded, Severity.Info,
                $"Added a stub for {hook.Name} to the customization file; implement it.", hook.Map.Id));
        }

        var closeBrace = classDecl.CloseBraceToken.SpanStart;
        var lineStart = existing.LastIndexOf('\n', Math.Max(0, closeBrace - 1)) + 1;
        var insertion = stubs.ToString();
        // Keep the closing brace on its own line.
        var text = existing[..lineStart].TrimEnd('\n', '\r', ' ', '\t') + "\n" + insertion + existing[lineStart..];

        var newUsings = namer.Usings.Where(u => !imported.Contains(u)).ToList();
        if (newUsings.Count > 0)
        {
            var reparsed = (CompilationUnitSyntax)CSharpSyntaxTree.ParseText(text, parseOptions).GetRoot();
            var position = reparsed.Usings.Count > 0 ? reparsed.Usings.Last().FullSpan.End : FirstCodePosition(reparsed);
            var block = string.Concat(newUsings.Select(u => $"using {u};\n"));
            text = text[..position] + block + (reparsed.Usings.Count == 0 ? "\n" : "") + text[position..];
        }
        return text;
    }

    private static int FirstCodePosition(CompilationUnitSyntax root)
    {
        var first = root.Members.FirstOrDefault();
        if (first is null) return root.FullSpan.End;
        // After leading comments of the first member (file header).
        var trivia = first.GetLeadingTrivia();
        var lastComment = trivia.LastOrDefault(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia) || t.IsDirective);
        if (lastComment == default) return first.SpanStart - (first.SpanStart - first.FullSpan.Start);
        var end = lastComment.FullSpan.End;
        var text = root.ToFullString();
        while (end < text.Length && text[end] is '\r' or '\n') end++;
        return end;
    }

    private static int IndentOf(SyntaxNode node)
    {
        var leading = node.GetLeadingTrivia().Where(t => t.IsKind(SyntaxKind.WhitespaceTrivia)).Select(t => t.ToString()).LastOrDefault() ?? "";
        var spaces = leading.Replace("\t", "    ", StringComparison.Ordinal).Length;
        return spaces / 4;
    }
}
