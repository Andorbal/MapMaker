using MapMaker.Analysis;
using Microsoft.CodeAnalysis;

namespace MapMaker.Planning;

/// <summary>
/// Turns a value of <see cref="Source"/> into a value of <see cref="Destination"/>.
/// Conversions render themselves; possibly-null reference inputs are handled centrally in <see cref="Render"/>.
/// </summary>
public abstract class Conversion
{
    protected Conversion(ITypeSymbol source, ITypeSymbol destination)
    {
        Source = source;
        Destination = destination;
    }

    public ITypeSymbol Source { get; }
    public ITypeSymbol Destination { get; }

    /// <summary>No code is needed: the value can be assigned as is.</summary>
    public virtual bool IsDirect => false;

    /// <summary>True if a null reference input must not reach <see cref="RenderNotNull"/>.</summary>
    protected virtual bool NeedsNullGuard => true;

    /// <summary>Conversions that are a member access/invocation on the input can be rendered as <c>input?.X</c>.</summary>
    protected internal virtual Expr? RenderConditional(Expr input, RenderContext ctx) => null;

    protected internal abstract Expr RenderNotNull(Expr input, RenderContext ctx);

    /// <summary>Maps used by this conversion (including nested element conversions).</summary>
    public virtual IEnumerable<MapModel> Maps => [];

    public virtual Expr Render(Expr input, RenderContext ctx)
    {
        if (!input.MaybeNull || input.Type.IsValueType || !NeedsNullGuard)
        {
            return RenderNotNull(input, ctx);
        }

        if (!ctx.Projection && RenderConditional(input, ctx) is { } conditional)
        {
            if (Destination.IsValueType && !TypeFacts.IsNullableValueType(Destination, out _))
            {
                return new Expr(conditional.Text + " ?? default", Destination, false, Precedence.Low);
            }
            return conditional;
        }

        var inner = RenderNotNull(input with { MaybeNull = false }, ctx);
        string fallback;
        var resultMaybeNull = true;
        if (TypeFacts.IsNullableValueType(Destination, out _)) fallback = "default(" + ctx.Type(Destination) + ")";
        else if (Destination.IsValueType)
        {
            fallback = ctx.Projection ? "default(" + ctx.Type(Destination) + ")" : "default";
            resultMaybeNull = false;
        }
        else fallback = ctx.Projection ? "(" + ctx.Type(Destination) + ")null" : "null";

        return new Expr($"{ctx.NullCheck(input.LowOperand)} ? {fallback} : {inner.Text}", Destination, resultMaybeNull, Precedence.Low);
    }

    public override string ToString() => GetType().Name + "(" + Source + " -> " + Destination + ")";
}

/// <summary>Same type, or an implicit conversion (widening, upcast, T to T?).</summary>
public sealed class DirectConversion(ITypeSymbol source, ITypeSymbol destination) : Conversion(source, destination)
{
    public override bool IsDirect => true;
    protected override bool NeedsNullGuard => false;

    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx) => input with { Type = Destination };
}

/// <summary>An explicit cast: numeric narrowing, enum to/from its underlying type, enum by value, user-defined explicit operators.</summary>
public sealed class CastConversion(ITypeSymbol source, ITypeSymbol destination) : Conversion(source, destination)
{
    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx) =>
        new($"({ctx.Type(Destination)}){input.UnaryOperand}", Destination, false, Precedence.Unary);
}

/// <summary>A static method call such as <c>Convert.ToInt32(x)</c> or <c>Guid.Parse(x)</c>.</summary>
public sealed class StaticCallConversion : Conversion
{
    private readonly ITypeSymbol _containingType;
    private readonly string _method;
    private readonly bool _acceptsNull;
    private readonly string? _extraArguments;

    public StaticCallConversion(ITypeSymbol source, ITypeSymbol destination, ITypeSymbol containingType, string method, bool acceptsNull, string? extraArguments = null)
        : base(source, destination)
    {
        _containingType = containingType;
        _method = method;
        _acceptsNull = acceptsNull;
        _extraArguments = extraArguments;
    }

    protected override bool NeedsNullGuard => !_acceptsNull;

    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx)
    {
        var extra = _extraArguments is null ? "" : ", " + _extraArguments;
        return new Expr($"{ctx.TypeNotNull(_containingType)}.{_method}({input.Text}{extra})", Destination, false);
    }
}

/// <summary><c>x.ToString()</c></summary>
public sealed class ToStringConversion(ITypeSymbol source, ITypeSymbol destination) : Conversion(source, destination)
{
    protected internal override Expr? RenderConditional(Expr input, RenderContext ctx) =>
        new($"{input.ConditionalReceiver}?.ToString()", Destination, true, Precedence.Primary, Chain: true);

    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx)
    {
        if (TypeFacts.IsNullableValueType(input.Type, out _) && !ctx.Projection)
        {
            // int? -> string: null stays null
            return new Expr($"{input.ConditionalReceiver}?.ToString()", Destination, true, Precedence.Primary, Chain: true);
        }
        return new Expr($"{input.Receiver}.ToString()", Destination, false);
    }
}

/// <summary>string to enum.</summary>
public sealed class EnumParseConversion(ITypeSymbol source, ITypeSymbol destination) : Conversion(source, destination)
{
    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx)
    {
        var enumType = ctx.Compilation.GetSpecialType(SpecialType.System_Enum);
        var e = ctx.TypeNotNull(enumType);
        var t = ctx.Type(Destination);
        if (ctx.Capabilities.GenericEnumParse && !ctx.Projection)
        {
            return new Expr($"{e}.Parse<{t}>({input.Text}, true)", Destination, false);
        }
        return new Expr($"({t}){e}.Parse(typeof({t}), {input.Text}, true)", Destination, false, Precedence.Unary);
    }
}

/// <summary>Calls a generated map method: <c>x.ToOrderDto()</c>.</summary>
public sealed class MapCallConversion(ITypeSymbol source, ITypeSymbol destination, MapModel map) : Conversion(source, destination)
{
    public MapModel Map { get; } = map;

    public override IEnumerable<MapModel> Maps => [Map];

    protected internal override Expr? RenderConditional(Expr input, RenderContext ctx)
    {
        ctx.Namer.AddUsing(Map.Owner.Namespace);
        return new Expr($"{input.ConditionalReceiver}?.{Map.CreateMethodName}({Arguments(ctx)})", Destination, true, Precedence.Primary, Chain: true);
    }

    private string Arguments(RenderContext ctx) => Map.TracksReferences && ctx.References is { } references ? references : "";

    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx)
    {
        if (ctx.Projection && ctx.InlineMap is not null) return ctx.InlineMap(Map, input, ctx);
        ctx.Namer.AddUsing(Map.Owner.Namespace);
        return new Expr($"{input.Receiver}.{Map.CreateMethodName}({Arguments(ctx)})", Destination, false);
    }

    public override Expr Render(Expr input, RenderContext ctx)
    {
        if (ctx.Projection && ctx.InlineMap is not null)
        {
            // Inline maps render their own null handling.
            return ctx.InlineMap(Map, input, ctx);
        }
        return base.Render(input, ctx);
    }
}

/// <summary>T? to U (null becomes default(U)).</summary>
public sealed class NullableUnwrapConversion(ITypeSymbol source, ITypeSymbol destination, Conversion inner) : Conversion(source, destination)
{
    public Conversion Inner { get; } = inner;
    public override IEnumerable<MapModel> Maps => Inner.Maps;

    public override Expr Render(Expr input, RenderContext ctx) => RenderNotNull(input, ctx);

    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx)
    {
        var underlying = ((INamedTypeSymbol)input.Type).TypeArguments[0];
        if (Inner.IsDirect)
        {
            if (ctx.Projection)
            {
                return new Expr($"{input.LowOperand} ?? {ctx.Default(underlying, typedByContext: false)}", Destination, false, Precedence.Low);
            }
            return new Expr($"{input.LowOperand} ?? default", Destination, false, Precedence.Low);
        }

        if (ctx.Projection)
        {
            var value = new Expr($"{input.Receiver}.Value", underlying, false);
            var converted = Inner.Render(value, ctx);
            return new Expr($"{input.Receiver}.HasValue ? {converted.Text} : {ctx.Default(Destination, false)}", Destination, false, Precedence.Low);
        }

        var name = ctx.UniqueName("value");
        var v = Inner.Render(new Expr(name, underlying, false), ctx);
        return new Expr($"{input.LowOperand} is {ctx.Type(underlying)} {name} ? {v.Text} : default", Destination, false, Precedence.Low);
    }
}

/// <summary>T to U? where T is not nullable: convert to U and let the implicit conversion wrap it.</summary>
public sealed class NullableWrapConversion(ITypeSymbol source, ITypeSymbol destination, Conversion inner) : Conversion(source, destination)
{
    public Conversion Inner { get; } = inner;
    public override bool IsDirect => Inner.IsDirect;
    public override IEnumerable<MapModel> Maps => Inner.Maps;

    public override Expr Render(Expr input, RenderContext ctx)
    {
        if (input.MaybeNull && !input.Type.IsValueType)
        {
            // Null stays null: input?.ToX() or input is null ? default(U?) : convert(input)
            if (!ctx.Projection && Inner.RenderConditional(input, ctx) is { } conditional)
            {
                return conditional with { Type = Destination };
            }
            var inner = Inner.RenderNotNull(input with { MaybeNull = false }, ctx);
            var fallback = ctx.Projection ? $"({ctx.Type(Destination)})null" : $"default({ctx.Type(Destination)})";
            var converted = ctx.Projection ? $"({ctx.Type(Destination)}){inner.UnaryOperand}" : inner.Text;
            return new Expr($"{ctx.NullCheck(input.LowOperand)} ? {fallback} : {converted}", Destination, true, Precedence.Low);
        }
        return Inner.Render(input, ctx) with { Type = Destination };
    }

    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx) => Render(input, ctx);
}

/// <summary>T? to U? with a conversion between T and U.</summary>
public sealed class NullableLiftConversion(ITypeSymbol source, ITypeSymbol destination, Conversion inner) : Conversion(source, destination)
{
    public Conversion Inner { get; } = inner;
    public override IEnumerable<MapModel> Maps => Inner.Maps;

    public override Expr Render(Expr input, RenderContext ctx) => RenderNotNull(input, ctx);

    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx)
    {
        var underlying = ((INamedTypeSymbol)input.Type).TypeArguments[0];
        if (ctx.Projection)
        {
            var value = new Expr($"{input.Receiver}.Value", underlying, false);
            var converted = Inner.Render(value, ctx);
            return new Expr($"{input.Receiver}.HasValue ? ({ctx.Type(Destination)}){converted.UnaryOperand} : null", Destination, true, Precedence.Low);
        }
        var name = ctx.UniqueName("value");
        var v = Inner.Render(new Expr(name, underlying, false), ctx);
        return new Expr($"{input.LowOperand} is {ctx.Type(underlying)} {name} ? {v.Text} : default({ctx.Type(Destination)})", Destination, true, Precedence.Low);
    }
}

/// <summary>Enumerable to a destination collection, converting each element.</summary>
public sealed class CollectionConversion : Conversion
{
    public CollectionConversion(ITypeSymbol source, ITypeSymbol destination, CollectionShape shape, ITypeSymbol destinationElement, Conversion element, bool emptyForNull)
        : base(source, destination)
    {
        Shape = shape;
        DestinationElement = destinationElement;
        Element = element;
        EmptyForNull = emptyForNull;
    }

    public CollectionShape Shape { get; }
    public ITypeSymbol DestinationElement { get; }
    public Conversion Element { get; }
    public bool EmptyForNull { get; }

    public override IEnumerable<MapModel> Maps => Element.Maps;

    private static readonly HashSet<CollectionShape> CollectionExpressionShapes =
        [CollectionShape.Array, CollectionShape.List, CollectionShape.HashSet, CollectionShape.ImmutableArray];

    public override Expr Render(Expr input, RenderContext ctx)
    {
        var useCollectionExpression = ctx.Capabilities.CollectionExpressions && ctx.TargetTyped && ctx.LambdaDepth == 0
            && !ctx.Projection && CollectionExpressionShapes.Contains(Shape);
        ctx.TargetTyped = false;

        if (!input.MaybeNull || input.Type.IsValueType || ctx.Projection)
        {
            return useCollectionExpression ? new Expr($"[.. {Sequence(input, ctx).Text}]", Destination, false) : Build(input, ctx);
        }

        if (useCollectionExpression)
        {
            var seq = Sequence(input with { MaybeNull = false }, ctx);
            var empty = EmptyForNull ? "[]" : "null";
            return new Expr($"{ctx.NullCheck(input.LowOperand)} ? {empty} : [.. {seq.Text}]", Destination, !EmptyForNull, Precedence.Low);
        }

        // input?.Select(...).ToList() ?? new List<T>()
        if (!ctx.Projection && ConditionalBuild(input, ctx) is { } conditional)
        {
            if (!EmptyForNull) return conditional;
            return new Expr($"{conditional.Text} ?? {Empty(ctx)}", Destination, false, Precedence.Low);
        }

        var built = Build(input with { MaybeNull = false }, ctx);
        var fallback = EmptyForNull ? Empty(ctx) : ctx.Projection ? $"({ctx.Type(Destination)})null" : "null";
        return new Expr($"{ctx.NullCheck(input.LowOperand)} ? {fallback} : {built.Text}", Destination, !EmptyForNull, Precedence.Low);
    }

    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx) => Build(input, ctx);

    /// <summary>The element sequence: <c>input</c> or <c>input.Select(x => ...)</c>. Used to fill existing collections.</summary>
    public Expr Sequence(Expr input, RenderContext ctx, bool conditional = false)
    {
        if (Element.IsDirect && SymbolEqualityComparer.Default.Equals(ElementOf(input.Type, ctx), DestinationElement))
        {
            return input;
        }
        var lambda = Lambda(ctx);
        ctx.Namer.AddUsing("System.Linq");
        var receiver = conditional ? input.ConditionalReceiver + "?" : input.Receiver;
        return new Expr($"{receiver}.Select({lambda})", ctx.Compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T).Construct(DestinationElement), conditional, Precedence.Primary, Chain: conditional);
    }

    private static ITypeSymbol? ElementOf(ITypeSymbol type, RenderContext ctx) => new TypeFacts(ctx.Compilation).GetEnumerableElement(type);

    private string Lambda(RenderContext ctx)
    {
        var sourceElement = ElementOf(Source, ctx) ?? Source;
        var name = ctx.EnterLambda("x");
        try
        {
            // Elements of queried collections are never null.
            var element = Element.Render(new Expr(name, sourceElement, !ctx.Projection && ctx.Nulls.MaybeNull(sourceElement)), ctx);
            return $"{name} => {CastIfNeeded(element, sourceElement, DestinationElement, Element, ctx)}";
        }
        finally
        {
            ctx.ExitLambda();
        }
    }

    /// <summary>Lambdas infer their return type, so implicit element conversions need an explicit cast.</summary>
    internal static string CastIfNeeded(Expr element, ITypeSymbol sourceType, ITypeSymbol destinationType, Conversion conversion, RenderContext ctx)
    {
        if (!conversion.IsDirect || SymbolEqualityComparer.Default.Equals(sourceType, destinationType)) return element.Text;
        return $"({ctx.Type(destinationType)}){element.UnaryOperand}";
    }

    private Expr? ConditionalBuild(Expr input, RenderContext ctx)
    {
        var seq = Sequence(input, ctx, conditional: true);
        var isSelect = !ReferenceEquals(seq, input);
        string? text = Shape switch
        {
            CollectionShape.List => Terminal(seq, isSelect, "ToList()", ctx),
            CollectionShape.Array => Terminal(seq, isSelect, "ToArray()", ctx),
            CollectionShape.HashSet when ctx.Capabilities.EnumerableToHashSet => Terminal(seq, isSelect, "ToHashSet()", ctx),
            CollectionShape.ImmutableArray => ImmutableTerminal(seq, isSelect, "ToImmutableArray()", ctx),
            CollectionShape.ImmutableList => ImmutableTerminal(seq, isSelect, "ToImmutableList()", ctx),
            CollectionShape.ImmutableHashSet => ImmutableTerminal(seq, isSelect, "ToImmutableHashSet()", ctx),
            _ => null,
        };
        return text is null ? null : new Expr(text, Destination, true, Precedence.Primary, Chain: true);
    }

    private static string Terminal(Expr seq, bool isSelect, string call, RenderContext ctx)
    {
        ctx.Namer.AddUsing("System.Linq");
        return isSelect ? $"{seq.Text}.{call}" : $"{seq.ConditionalReceiver}?.{call}";
    }

    private static string ImmutableTerminal(Expr seq, bool isSelect, string call, RenderContext ctx)
    {
        ctx.Namer.AddUsing("System.Collections.Immutable");
        return isSelect ? $"{seq.Text}.{call}" : $"{seq.ConditionalReceiver}?.{call}";
    }

    private Expr Build(Expr input, RenderContext ctx)
    {
        var seq = Sequence(input, ctx);
        var element = ctx.Type(DestinationElement);
        string text;
        switch (Shape)
        {
            case CollectionShape.List:
                ctx.Namer.AddUsing("System.Linq");
                text = $"{seq.Receiver}.ToList()";
                break;
            case CollectionShape.Array:
                ctx.Namer.AddUsing("System.Linq");
                text = $"{seq.Receiver}.ToArray()";
                break;
            case CollectionShape.HashSet:
                if (ctx.Capabilities.EnumerableToHashSet && !ctx.Projection)
                {
                    ctx.Namer.AddUsing("System.Linq");
                    text = $"{seq.Receiver}.ToHashSet()";
                }
                else
                {
                    text = $"new {ctx.TypeNotNull(new TypeFacts(ctx.Compilation).HashSetOf(DestinationElement))}({seq.Text})";
                }
                break;
            case CollectionShape.ImmutableArray:
                ctx.Namer.AddUsing("System.Collections.Immutable");
                text = $"{seq.Receiver}.ToImmutableArray()";
                break;
            case CollectionShape.ImmutableList:
                ctx.Namer.AddUsing("System.Collections.Immutable");
                text = $"{seq.Receiver}.ToImmutableList()";
                break;
            case CollectionShape.ImmutableHashSet:
                ctx.Namer.AddUsing("System.Collections.Immutable");
                text = $"{seq.Receiver}.ToImmutableHashSet()";
                break;
            case CollectionShape.ReadOnlyCollection:
                ctx.Namer.AddUsing("System.Linq");
                text = $"new {ctx.TypeNotNull(Destination)}({seq.Receiver}.ToList())";
                break;
            case CollectionShape.EnumerableConstructor:
                text = $"new {ctx.TypeNotNull(Destination)}({seq.Text})";
                break;
            case CollectionShape.AddMethod:
                ctx.CurrentClass.Helpers.Add(HelperKind.AddItems);
                text = $"AddItems(new {ctx.TypeNotNull(Destination)}(), {seq.Text})";
                break;
            default:
                throw new InvalidOperationException($"Unsupported collection shape {Shape}.");
        }
        _ = element;
        return new Expr(text, Destination, false);
    }

    /// <summary>An empty destination collection.</summary>
    public string Empty(RenderContext ctx)
    {
        var element = ctx.Type(DestinationElement);
        return Shape switch
        {
            CollectionShape.Array => $"{ctx.TypeNotNull(ctx.Compilation.GetSpecialType(SpecialType.System_Array))}.Empty<{element}>()",
            CollectionShape.List => $"new {ctx.TypeNotNull(new TypeFacts(ctx.Compilation).ListOf(DestinationElement))}()",
            CollectionShape.HashSet => $"new {ctx.TypeNotNull(new TypeFacts(ctx.Compilation).HashSetOf(DestinationElement))}()",
            CollectionShape.ImmutableArray => Immutable(ctx, "ImmutableArray", element),
            CollectionShape.ImmutableList => Immutable(ctx, "ImmutableList", element),
            CollectionShape.ImmutableHashSet => Immutable(ctx, "ImmutableHashSet", element),
            CollectionShape.ReadOnlyCollection => $"new {ctx.TypeNotNull(Destination)}(new {ctx.TypeNotNull(new TypeFacts(ctx.Compilation).ListOf(DestinationElement))}())",
            CollectionShape.EnumerableConstructor or CollectionShape.AddMethod => $"new {ctx.TypeNotNull(Destination)}()",
            _ => "null",
        };
    }

    private static string Immutable(RenderContext ctx, string type, string element)
    {
        ctx.Namer.AddUsing("System.Collections.Immutable");
        return $"{type}<{element}>.Empty";
    }
}

/// <summary>Dictionary (or enumerable of key/value pairs) to a destination dictionary.</summary>
public sealed class DictionaryConversion : Conversion
{
    public DictionaryConversion(ITypeSymbol source, ITypeSymbol destination, DictionaryShape shape, ITypeSymbol sourceKey, ITypeSymbol sourceValue,
        ITypeSymbol destinationKey, ITypeSymbol destinationValue, Conversion key, Conversion value, bool emptyForNull)
        : base(source, destination)
    {
        Shape = shape;
        SourceKey = sourceKey;
        SourceValue = sourceValue;
        DestinationKey = destinationKey;
        DestinationValue = destinationValue;
        Key = key;
        Value = value;
        EmptyForNull = emptyForNull;
    }

    public DictionaryShape Shape { get; }
    public ITypeSymbol SourceKey { get; }
    public ITypeSymbol SourceValue { get; }
    public ITypeSymbol DestinationKey { get; }
    public ITypeSymbol DestinationValue { get; }
    public Conversion Key { get; }
    public Conversion Value { get; }
    public bool EmptyForNull { get; }

    public override IEnumerable<MapModel> Maps => Key.Maps.Concat(Value.Maps);

    public override Expr Render(Expr input, RenderContext ctx)
    {
        ctx.TargetTyped = false;
        if (!input.MaybeNull || input.Type.IsValueType || ctx.Projection) return RenderNotNull(input, ctx);

        if (!ctx.Projection && Shape is DictionaryShape.Dictionary or DictionaryShape.ImmutableDictionary)
        {
            var call = Call(ctx);
            var text = $"{input.ConditionalReceiver}?.{call}";
            return EmptyForNull
                ? new Expr($"{text} ?? {Empty(ctx)}", Destination, false, Precedence.Low)
                : new Expr(text, Destination, true, Precedence.Primary, Chain: true);
        }

        var built = RenderNotNull(input with { MaybeNull = false }, ctx);
        var fallback = EmptyForNull ? Empty(ctx) : "null";
        return new Expr($"{ctx.NullCheck(input.LowOperand)} ? {fallback} : {built.Text}", Destination, !EmptyForNull, Precedence.Low);
    }

    private string Call(RenderContext ctx)
    {
        var name = ctx.EnterLambda("kv");
        try
        {
            var k = Key.Render(new Expr(name + ".Key", SourceKey, ctx.Nulls.MaybeNull(SourceKey)), ctx);
            var v = Value.Render(new Expr(name + ".Value", SourceValue, ctx.Nulls.MaybeNull(SourceValue)), ctx);
            var kt = CollectionConversion.CastIfNeeded(k, SourceKey, DestinationKey, Key, ctx);
            var vt = CollectionConversion.CastIfNeeded(v, SourceValue, DestinationValue, Value, ctx);
            k = k with { Text = kt };
            v = v with { Text = vt };
            if (Shape == DictionaryShape.ImmutableDictionary)
            {
                ctx.Namer.AddUsing("System.Collections.Immutable");
                return $"ToImmutableDictionary({name} => {k.Text}, {name} => {v.Text})";
            }
            ctx.Namer.AddUsing("System.Linq");
            return $"ToDictionary({name} => {k.Text}, {name} => {v.Text})";
        }
        finally
        {
            ctx.ExitLambda();
        }
    }

    protected internal override Expr RenderNotNull(Expr input, RenderContext ctx)
    {
        var call = Call(ctx);
        var text = Shape switch
        {
            DictionaryShape.Dictionary or DictionaryShape.ImmutableDictionary => $"{input.Receiver}.{call}",
            DictionaryShape.DictionaryConstructor => $"new {ctx.TypeNotNull(Destination)}({input.Receiver}.{call})",
            _ => throw new InvalidOperationException($"Unsupported dictionary shape {Shape}."),
        };
        return new Expr(text, Destination, false);
    }

    private string Empty(RenderContext ctx) => Shape switch
    {
        DictionaryShape.ImmutableDictionary => $"ImmutableDictionary<{ctx.Type(DestinationKey)}, {ctx.Type(DestinationValue)}>.Empty",
        DictionaryShape.Dictionary => $"new {ctx.TypeNotNull(new TypeFacts(ctx.Compilation).DictionaryOf(DestinationKey, DestinationValue))}()",
        _ => $"new {ctx.TypeNotNull(Destination)}()",
    };
}
