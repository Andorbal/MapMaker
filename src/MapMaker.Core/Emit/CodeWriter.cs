using System.Text;

namespace MapMaker.Emit;

/// <summary>Minimal indented text writer that always uses '\n' line endings and four-space indentation.</summary>
public sealed class CodeWriter
{
    private readonly StringBuilder _sb = new();
    private int _indent;

    public int Indent
    {
        get => _indent;
        set => _indent = Math.Max(0, value);
    }

    public CodeWriter Line(string text = "")
    {
        if (text.Length == 0)
        {
            _sb.Append('\n');
            return this;
        }

        // Multi-line text keeps its relative indentation.
        foreach (var line in text.Split('\n'))
        {
            if (line.Length == 0)
            {
                _sb.Append('\n');
                continue;
            }
            _sb.Append(' ', _indent * 4).Append(line).Append('\n');
        }
        return this;
    }

    public CodeWriter Open(string? header = null)
    {
        if (header is not null) Line(header);
        Line("{");
        _indent++;
        return this;
    }

    public CodeWriter Close(string suffix = "")
    {
        _indent--;
        Line("}" + suffix);
        return this;
    }

    /// <summary>Removes a trailing blank line, if any.</summary>
    public void TrimTrailingBlankLine()
    {
        if (_sb.Length >= 2 && _sb[^1] == '\n' && _sb[^2] == '\n') _sb.Length--;
    }

    public override string ToString() => _sb.ToString();
}
