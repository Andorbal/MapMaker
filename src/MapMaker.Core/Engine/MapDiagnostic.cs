namespace MapMaker.Engine;

public enum Severity
{
    Info,
    Warning,
    Error,
}

/// <summary>A message about the configuration, the types or the generated code.</summary>
public sealed record MapDiagnostic(string Id, Severity Severity, string Message, string? Map = null, string? Member = null)
{
    public override string ToString()
    {
        var where = Map is null ? "" : Member is null ? $" [{Map}]" : $" [{Map} :: {Member}]";
        return $"{Severity.ToString().ToLowerInvariant()} {Id}{where}: {Message}";
    }
}

/// <summary>Diagnostic identifiers.</summary>
public static class DiagnosticIds
{
    public const string UnmappedMember = "MM1001";
    public const string TypeNotFound = "MM1002";
    public const string NoConversion = "MM1003";
    public const string NoConstructor = "MM1004";
    public const string CyclicGraph = "MM1005";
    public const string NullableMismatch = "MM1006";
    public const string UnknownMember = "MM1007";
    public const string PathNotFound = "MM1008";
    public const string MemberSkipped = "MM1009";
    public const string ProjectionUnsupported = "MM1010";
    public const string GeneratedCodeError = "MM1011";
    public const string CustomizationError = "MM1012";
    public const string EnumMemberUnmatched = "MM1013";
    public const string DuplicateMap = "MM1014";
    public const string InvalidConfiguration = "MM1015";
    public const string AbstractDestination = "MM1016";
    public const string HookScaffolded = "MM1017";

    public const string ImportUnsupported = "MM2001";
    public const string ImportReview = "MM2002";
    public const string ImportInfo = "MM2003";
}
