using System.Globalization;
using System.Numerics;

namespace Veyra.Labs.Simulated;

/// <summary>
/// A value in awk: a number, text, text from the input, which counts as a number when it looks like one, or nothing
/// yet, which is both "" and 0.
/// </summary>
internal readonly struct AwkValue
{
    private enum Sort { Nothing, Number, Text, Input }

    private readonly Sort _sort;
    private readonly string? _text;
    private readonly double _number;

    private AwkValue(Sort sort, string? text, double number) => (_sort, _text, _number) = (sort, text, number);

    public static AwkValue Of(double number) => new(Sort.Number, null, number);
    public static AwkValue Of(bool truth) => Of(truth ? 1 : 0);
    public static AwkValue Of(string text) => new(Sort.Text, text, 0);
    public static AwkValue Input(string text) => new(Sort.Input, text, 0);

    public bool IsUnset => _sort == Sort.Nothing;
    public bool IsNumber => _sort == Sort.Number;

    /// <summary>The name gawk's typeof gives it.</summary>
    public string Type => _sort switch
    {
        Sort.Nothing => "untyped", Sort.Number => "number", Sort.Input when LooksNumeric => "strnum", _ => "string",
    };

    /// <summary>The value as text. A whole number is written in full, and any other by a format such as %.6g.</summary>
    public string ToText(string format, bool gawk)
    {
        if (_sort != Sort.Number) return _text ?? "";
        if (double.IsNaN(_number) || double.IsInfinity(_number))
            return (double.IsNegative(_number) ? "-" : gawk ? "+" : "") + (double.IsNaN(_number) ? "nan" : "inf");
        if (_number == Math.Floor(_number))
        {
            if (Math.Abs(_number) < 1e15) return ((long)_number).ToString(CultureInfo.InvariantCulture);
            if (gawk || Math.Abs(_number) <= 1L << 53) return new BigInteger(_number).ToString(CultureInfo.InvariantCulture);
        }
        return format == "%.6g" ? CFormat.Real(_number, 'g') : AwkRunner.Format(format, [this], format, gawk);
    }

    public bool LooksNumeric => _sort is Sort.Number || _sort == Sort.Input && Leading(_text!, out var end) is var _ && end > 0 && string.IsNullOrWhiteSpace(_text![end..]);

    public double ToNumber() => _sort switch { Sort.Number => _number, Sort.Nothing => 0, _ => Leading(_text!, out _) };

    public bool Truth => _sort switch
    {
        Sort.Number => _number != 0,
        Sort.Input when LooksNumeric => ToNumber() != 0,
        Sort.Nothing => false,
        _ => _text!.Length > 0,
    };

    /// <summary>Whether two values are compared as numbers: neither is plain text.</summary>
    public static bool AsNumbers(AwkValue left, AwkValue right) =>
        (left.LooksNumeric || left.IsUnset) && (right.LooksNumeric || right.IsUnset) && !(left.IsUnset && right.IsUnset);

    // The number a text begins with, and where it ends: "12abc" is 12, and "abc" is 0 with an end of 0.
    private static double Leading(string text, out int end)
    {
        end = 0;
        var i = 0;
        while (i < text.Length && text[i] is ' ' or '\t' or '\n' or '\r' or '\f' or '\v') i++;
        var start = i;
        if (i < text.Length && text[i] is '+' or '-') i++;
        if (i > start && text.AsSpan(i).StartsWith("inf", StringComparison.OrdinalIgnoreCase)) { end = i + 3; return text[start] == '-' ? double.NegativeInfinity : double.PositiveInfinity; }
        if (i > start && text.AsSpan(i).StartsWith("nan", StringComparison.OrdinalIgnoreCase)) { end = i + 3; return double.NaN; }
        var digits = i;
        while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
        var whole = i - digits;
        if (i < text.Length && text[i] == '.')
        {
            var point = i++;
            while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
            if (whole + i - point - 1 == 0) return 0;
        }
        else if (whole == 0) return 0;
        if (i < text.Length && text[i] is 'e' or 'E')
        {
            var power = i + 1;
            if (power < text.Length && text[power] is '+' or '-') power++;
            if (power < text.Length && char.IsAsciiDigit(text[power]))
                for (i = power; i < text.Length && char.IsAsciiDigit(text[i]);) i++;
        }
        end = i;
        return double.TryParse(text.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0;
    }
}

/// <summary>What a name stands for: one value, or an array.</summary>
internal sealed class AwkCell
{
    public AwkValue Value;
    public Dictionary<string, AwkValue>? Array;

    /// <summary>For a function's parameter: the caller's name, which gets the array when the function makes one.</summary>
    public AwkCell? Caller;
}

/// <summary>Text read one record at a time.</summary>
internal sealed class AwkReader(string text)
{
    private int _at;

    /// <summary>What a command that was read from ended with.</summary>
    public int Code { get; init; }

    /// <summary>The next record and what ended it, or null at the end.</summary>
    /// <param name="separator">RS: one character, a pattern, or "" for paragraphs.</param>
    public (string Record, string Ended)? Next(string separator, Func<string, System.Text.RegularExpressions.Regex> pattern)
    {
        if (separator.Length == 0) while (_at < text.Length && text[_at] == '\n') _at++;
        if (_at >= text.Length) return null;
        var start = _at;
        int end, next;
        if (separator.Length == 1)
        {
            end = text.IndexOf(separator[0], start);
            next = end < 0 ? text.Length : end + 1;
        }
        else if (separator.Length == 0)
        {
            end = text.IndexOf("\n\n", start, StringComparison.Ordinal);
            next = end < 0 ? text.Length : end;
            while (next < text.Length && text[next] == '\n') next++;
        }
        else
        {
            var match = pattern(separator).Match(text, start);
            while (match is { Success: true, Length: 0 }) match = match.NextMatch();
            end = match.Success ? match.Index : -1;
            next = match.Success ? match.Index + match.Length : text.Length;
        }
        if (end < 0)
        {
            end = text.Length;
            // The new line at the end of the text ends the last paragraph, and is no part of it.
            if (separator.Length == 0 && text[^1] == '\n') end--;
        }
        _at = next;
        return (text[start..end], text[end..next]);
    }
}
