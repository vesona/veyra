using System.Globalization;
using System.Numerics;

namespace Veyra.Labs.Simulated;

/// <summary>Numbers and text as C's printf writes them, for awk's printf and the shell's.</summary>
internal static class CFormat
{
    // More digits than a double can come near a tie without being one.
    private const int Beyond = 25;

    /// <summary>A whole number for %d, %i, %u, %o, %x and %X. A precision is the fewest digits.</summary>
    public static string Whole(BigInteger value, char kind, string flags = "", int width = 0, int precision = -1)
    {
        var size = BigInteger.Abs(value);
        var digits = kind switch
        {
            'o' => Base(size, 8),
            'x' => Base(size, 16),
            'X' => Base(size, 16).ToUpperInvariant(),
            _ => size.ToString(CultureInfo.InvariantCulture),
        };
        if (precision == 0 && value.IsZero) digits = "";
        digits = digits.PadLeft(Math.Max(0, precision), '0');
        if (flags.Contains('#') && !value.IsZero) digits = kind switch { 'o' => "0", 'x' => "0x", 'X' => "0X", _ => "" } + digits;
        // A precision switches the "0" flag off.
        return Pad(Sign(value.Sign < 0, flags) + digits, precision >= 0 ? flags.Replace("0", "", StringComparison.Ordinal) : flags, width);
    }

    /// <summary>A number for %f, %e, %E, %g and %G, rounded as C does: a tie goes to the even digit.</summary>
    public static string Real(double value, char kind, string flags = "", int width = 0, int precision = -1)
    {
        if (!double.IsFinite(value))
        {
            var name = double.IsNaN(value) ? "nan" : "inf";
            return Pad(Sign(double.IsNegative(value), flags) + (char.IsUpper(kind) ? name.ToUpperInvariant() : name), flags.Replace("0", "", StringComparison.Ordinal), width);
        }
        if (precision < 0) precision = 6;
        var size = Math.Abs(value);
        var text = kind switch
        {
            'f' or 'F' => Fixed(size, precision),
            'e' or 'E' => Power(size, precision),
            _ => Short(size, Math.Max(1, precision), flags.Contains('#')),
        };
        if (kind is 'E' or 'G') text = text.ToUpperInvariant();
        return Pad(Sign(double.IsNegative(value), flags) + text, flags, width);
    }

    /// <summary>Text filled up to a width: on the right with "-", with zeros behind the sign with "0".</summary>
    public static string Pad(string text, string flags, int width)
    {
        if (text.Length >= width) return text;
        if (flags.Contains('-')) return text.PadRight(width);
        if (!flags.Contains('0')) return text.PadLeft(width);
        var sign = text.Length > 0 && text[0] is '-' or '+' or ' ' ? 1 : 0;
        if (text.AsSpan(sign).StartsWith("0x", StringComparison.OrdinalIgnoreCase)) sign += 2;
        return text[..sign] + new string('0', width - text.Length) + text[sign..];
    }

    private static string Sign(bool negative, string flags) => negative ? "-" : flags.Contains('+') ? "+" : flags.Contains(' ') ? " " : "";

    private static string Base(BigInteger value, int radix)
    {
        if (value.IsZero) return "0";
        var digits = new System.Text.StringBuilder();
        for (; !value.IsZero; value /= radix) digits.Insert(0, "0123456789abcdef"[(int)(value % radix)]);
        return digits.ToString();
    }

    private static string Fixed(double value, int precision)
    {
        var exact = value.ToString("F" + (precision + Beyond).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        return Even(exact, exact.Length) is { } tie ? tie : value.ToString("F" + precision.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    // C writes at least two digits of the power and .NET three.
    private static string Power(double value, int precision)
    {
        var exact = value.ToString("E" + (precision + Beyond).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        var text = value.ToString("E" + precision.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        var number = Even(exact, exact.IndexOf('E')) ?? text[..text.IndexOf('E')];
        var power = int.Parse(text[(text.IndexOf('E') + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return $"{number}e{(power < 0 ? '-' : '+')}{Math.Abs(power):00}";
    }

    // Exactly half way with an even digit in front: .NET would round up, and C leaves the digit.
    private static string? Even(string exact, int end)
    {
        var tail = exact.AsSpan(end - Beyond, Beyond);
        if (tail[0] != '5' || tail[1..].ContainsAnyExcept('0')) return null;
        var kept = exact[..(end - Beyond)].TrimEnd('.');
        return (kept[^1] - '0') % 2 == 0 ? kept : null;
    }

    // %g: the shorter of the two ways, with no zeros at the end.
    private static string Short(double value, int digits, bool keepZeros)
    {
        if (value == 0) return keepZeros ? "0." + new string('0', digits - 1) : "0";
        var written = Power(value, digits - 1);
        var at = written.IndexOf('e');
        var power = int.Parse(written[(at + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (power >= -4 && power < digits)
        {
            var plain = Fixed(value, digits - 1 - power);
            return keepZeros || !plain.Contains('.') ? plain : plain.TrimEnd('0').TrimEnd('.');
        }
        var number = written[..at];
        if (!keepZeros && number.Contains('.')) number = number.TrimEnd('0').TrimEnd('.');
        return number + written[at..];
    }
}
