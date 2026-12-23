using System.Globalization;

namespace DownKyi.Core.BiliApi.Video;

internal sealed class InteractiveExpression
{
    private readonly string _source;
    private readonly IReadOnlyDictionary<string, int> _variables;
    private int _position;
    private int _depth;

    private InteractiveExpression(string source, IReadOnlyDictionary<string, int> variables)
    {
        if (source.Length > 4096) throw Unsupported();
        _source = source;
        _variables = variables;
    }

    public static object? ParseCondition(string source, IReadOnlyDictionary<string, int> variables)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        var parser = new InteractiveExpression(source, variables);
        var result = parser.Expression(0);
        if (!parser.End()) throw Unsupported();
        return result;
    }

    public static object[] ParseActions(string source, IReadOnlyDictionary<string, int> variables)
    {
        var parser = new InteractiveExpression(source, variables);
        var result = new List<object>();
        while (!parser.End())
        {
            var variable = parser.Variable();
            var op = parser.TakeAny(["+=", "-=", "*=", "/=", "%=", "="])
                ?? throw Unsupported();
            var value = parser.Expression(0);
            result.Add(new object[] { variable, op, value });
            if (!parser.End() && !parser.Take(";")) throw Unsupported();
        }
        return result.ToArray();
    }

    private object Expression(int minimumPrecedence)
    {
        if (++_depth > 64) throw Unsupported();
        try
        {
            object left;
            if (TakeAny(["!", "+", "-"]) is { } unary)
                left = new object[] { "u" + unary, Expression(7) };
            else if (Take("("))
            {
                left = Expression(0);
                if (!Take(")")) throw Unsupported();
            }
            else if (Peek() == '$')
                left = new object[] { "v", Variable() };
            else
                left = Number();

            while (true)
            {
                var saved = _position;
                var op = TakeAny(["||", "&&", "===", "!==", "==", "!=", "<=", ">=", "<", ">", "+", "-", "*", "/", "%"]);
                var precedence = op switch
                {
                    "||" => 1,
                    "&&" => 2,
                    "==" or "!=" or "===" or "!==" => 3,
                    "<" or ">" or "<=" or ">=" => 4,
                    "+" or "-" => 5,
                    "*" or "/" or "%" => 6,
                    _ => -1
                };
                if (precedence < minimumPrecedence)
                {
                    _position = saved;
                    break;
                }
                left = new object[] { op!, left, Expression(precedence + 1) };
            }
            return left;
        }
        finally { _depth--; }
    }

    private string Variable()
    {
        SkipWhitespace();
        var start = _position;
        if (Peek() != '$') throw Unsupported();
        _position++;
        while (_position < _source.Length &&
               (char.IsAsciiLetterOrDigit(_source[_position]) || _source[_position] == '_')) _position++;
        var name = _source[start.._position];
        if (name.Length == 1 || !_variables.ContainsKey(name)) throw Unsupported();
        return name;
    }

    private double Number()
    {
        SkipWhitespace();
        var start = _position;
        while (_position < _source.Length && (char.IsAsciiDigit(_source[_position]) || _source[_position] == '.')) _position++;
        if (!double.TryParse(_source[start.._position], NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value)) throw Unsupported();
        return value;
    }

    private bool End() { SkipWhitespace(); return _position == _source.Length; }
    private char Peek() { SkipWhitespace(); return _position < _source.Length ? _source[_position] : '\0'; }
    private void SkipWhitespace() { while (_position < _source.Length && char.IsWhiteSpace(_source[_position])) _position++; }
    private bool Take(string value)
    {
        SkipWhitespace();
        if (!_source.AsSpan(_position).StartsWith(value, StringComparison.Ordinal)) return false;
        _position += value.Length;
        return true;
    }
    private string? TakeAny(string[] values)
    {
        foreach (var value in values) if (Take(value)) return value;
        return null;
    }
    private static NotSupportedException Unsupported() => new("Unsupported interactive expression.");
}
