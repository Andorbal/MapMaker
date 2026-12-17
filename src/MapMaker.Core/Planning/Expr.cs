using MapMaker.Analysis;
using MapMaker.Configuration;
using MapMaker.Emit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MapMaker.Planning;

public enum Precedence
{
    /// <summary>Member access, invocation, literals, parenthesized.</summary>
    Primary,
    /// <summary>Casts, unary operators.</summary>
    Unary,
    /// <summary>?? and ?: and comparisons.</summary>
    Low,
}

/// <summary>A rendered C# expression with what we know about it.</summary>
public sealed record Expr(string Text, ITypeSymbol Type, bool MaybeNull, Precedence Precedence = Precedence.Primary, bool Chain = false)
{
    /// <summary>Text usable as the receiver of a member access with '.'.</summary>
    public string Receiver => Precedence == Precedence.Primary && !Chain ? Text : "(" + Text + ")";

    /// <summary>Text usable as the receiver of a member access with '?.' (continues an existing chain).</summary>
    public string ConditionalReceiver => Precedence == Precedence.Primary ? Text : "(" + Text + ")";

    /// <summary>Text usable as the operand of a cast or unary operator.</summary>
    public string UnaryOperand => Precedence == Precedence.Primary ? Text : "(" + Text + ")";

    /// <summary>Text usable as the left operand of ?? or ==.</summary>
    public string LowOperand => Precedence == Precedence.Low ? "(" + Text + ")" : Text;
}

public enum RenderMode
{
    /// <summary>Ordinary method bodies.</summary>
    Runtime,
    /// <summary>Expression trees (IQueryable projections): no statements, no ?. , no pattern matching, no hooks.</summary>
    Projection,
}

/// <summary>Rules deciding whether a value may be null.</summary>
public sealed class NullRules
{
    public NullRules(bool nullableOutput) => NullableOutput = nullableOutput;

    /// <summary>True when the generated file has nullable reference types enabled.</summary>
    public bool NullableOutput { get; }

    /// <summary>
    /// Whether a value of the type should be treated as possibly null. Oblivious reference types (no annotations)
    /// are treated as possibly null when the output has no nullable annotations (AutoMapper-like null safety),
    /// and trusted as non-null when it does (avoids a flood of compiler warnings).
    /// </summary>
    public bool MaybeNull(ITypeSymbol type)
    {
        if (TypeFacts.IsNullableValueType(type, out _)) return true;
        if (type.IsValueType) return false;
        if (type is ITypeParameterSymbol) return true;
        return type.NullableAnnotation switch
        {
            NullableAnnotation.Annotated => true,
            NullableAnnotation.NotAnnotated => false,
            _ => !NullableOutput,
        };
    }
}

/// <summary>State shared while rendering one method.</summary>
public sealed class RenderContext
{
    private readonly Dictionary<string, int> _names = new(StringComparer.Ordinal);
    private int _lambdaDepth;

    public RenderContext(TypeNamer namer, TargetCapabilities capabilities, NullRules nulls, MapperClassModel currentClass, Compilation compilation, RenderMode mode)
    {
        Namer = namer;
        Capabilities = capabilities;
        Nulls = nulls;
        CurrentClass = currentClass;
        Compilation = compilation;
        Mode = mode;
        foreach (var reserved in new[] { "source", "destination", "references", "existing" }) _names[reserved] = 1;
    }

    public TypeNamer Namer { get; }
    public TargetCapabilities Capabilities { get; }
    public NullRules Nulls { get; }
    public MapperClassModel CurrentClass { get; }
    public Compilation Compilation { get; }
    public RenderMode Mode { get; }
    public bool Projection => Mode == RenderMode.Projection;

    /// <summary>True when the expression being rendered is directly assigned to a typed location (collection expressions allowed).</summary>
    public bool TargetTyped { get; set; }

    /// <summary>Renders a nested map inline (projection mode).</summary>
    public Func<MapModel, Expr, RenderContext, Expr>? InlineMap { get; set; }

    /// <summary>Maps currently being inlined (projection mode cycle guard).</summary>
    public Stack<MapModel> InlineStack { get; } = new();

    public int LambdaDepth => _lambdaDepth;

    /// <summary>Name of the reference tracking dictionary in scope, if any.</summary>
    public string? References { get; set; }

    public string Type(ITypeSymbol type) => Namer.Name(type);

    public string TypeNotNull(ITypeSymbol type) => Namer.NameNotNull(type);

    public string UniqueName(string baseName)
    {
        if (!_names.TryGetValue(baseName, out var count))
        {
            _names[baseName] = 1;
            return baseName;
        }
        _names[baseName] = count + 1;
        return baseName + (count + 1);
    }

    /// <summary>Lambda parameter names only need to differ from enclosing lambdas: x, x2, x3 by nesting depth.</summary>
    public string EnterLambda(string baseName)
    {
        _lambdaDepth++;
        return _lambdaDepth == 1 ? baseName : baseName + _lambdaDepth;
    }

    public void ExitLambda() => _lambdaDepth--;

    public string NullCheck(string operand) => Projection ? operand + " == null" : operand + " is null";

    public string NotNullCheck(string operand) => Projection ? operand + " != null"
        : Capabilities.IsPatternNot ? operand + " is not null" : operand + " != null";

    /// <summary>"default" literal typed by context, or default(T) when the context cannot type it.</summary>
    public string Default(ITypeSymbol type, bool typedByContext) => typedByContext ? "default" : "default(" + Type(type) + ")";

    /// <summary>Renders a source path starting at <paramref name="root"/>.</summary>
    public Expr RenderPath(Expr root, SourcePath path)
    {
        var text = root.Text;
        var chain = root.Chain;
        var maybeNull = root.MaybeNull;
        ITypeSymbol current = root.Type;
        var precedence = root.Precedence;

        foreach (var step in path.Steps)
        {
            var access = step.Kind == SourceMemberKind.Method ? step.Name + "()" : step.Name;
            if (maybeNull && !Projection)
            {
                text = (precedence == Precedence.Primary ? text : "(" + text + ")") + "?." + access;
                chain = true;
            }
            else if (maybeNull && Projection && TypeFacts.IsNullableValueType(current, out _))
            {
                text = (precedence == Precedence.Primary ? text : "(" + text + ")") + ".Value." + access;
            }
            else if (maybeNull && Projection)
            {
                // Query providers handle nulls in member chains (SQL semantics); only tell the compiler.
                text = (precedence == Precedence.Primary ? text : "(" + text + ")") + (Nulls.NullableOutput ? "!." : ".") + access;
            }
            else
            {
                text = (precedence == Precedence.Primary ? text : "(" + text + ")") + "." + access;
            }
            precedence = Precedence.Primary;
            current = step.Type;
            maybeNull = Nulls.MaybeNull(step.Type);
        }

        if (chain)
        {
            if (current.IsValueType && !TypeFacts.IsNullableValueType(current, out _))
            {
                current = Compilation.GetSpecialType(SpecialType.System_Nullable_T).Construct(current);
            }
            return new Expr(text, current, true, Precedence.Primary, Chain: true);
        }
        return new Expr(text, current, maybeNull, precedence);
    }

    /// <summary>The type a path produces (after null-conditional lifting) in this mode.</summary>
    public static ITypeSymbol PathType(ITypeSymbol rootType, SourcePath path, NullRules nulls, Compilation compilation, RenderMode mode)
    {
        if (path.Steps.Count == 0) return rootType;
        var chain = false;
        var maybeNull = false;
        foreach (var step in path.Steps)
        {
            if (maybeNull && mode == RenderMode.Runtime) chain = true;
            maybeNull = nulls.MaybeNull(step.Type);
        }
        var last = path.Steps[^1].Type;
        if (chain && last.IsValueType && !TypeFacts.IsNullableValueType(last, out _))
        {
            return compilation.GetSpecialType(SpecialType.System_Nullable_T).Construct(last);
        }
        return last;
    }
}

internal static class LanguageVersionExtensions
{
    public static bool AtLeast(this TargetCapabilities caps, LanguageVersion version) => caps.LanguageVersion >= version;
}

internal static class OptionsExtensions
{
    public static bool EmptyForNull(this EffectiveOptions options) => options.NullCollections == NullCollectionHandling.Empty;
}
