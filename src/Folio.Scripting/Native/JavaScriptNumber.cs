using System.Globalization;
using System.Numerics;

namespace Folio.Scripting.Native;

/// <summary>ECMAScript conversions between Number values and strings, shared by the native evaluator, engine and JSON.</summary>
internal static class JavaScriptNumber
{
    /// <summary>Number::toString(x, 10) (6.1.6.1.20): the shortest digits that round-trip, laid out as JavaScript does.</summary>
    internal static string ToString(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (value == 0) return "0"; // both zeros
        if (double.IsInfinity(value)) return value > 0 ? "Infinity" : "-Infinity";

        // .NET's "R" is the shortest round-trip representation; take its digits and decimal exponent apart.
        var text = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var exponentAt = text.IndexOfAny(['E', 'e']);
        var exponent = exponentAt < 0 ? 0 : int.Parse(text.AsSpan(exponentAt + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = exponentAt < 0 ? text : text[..exponentAt];
        var point = mantissa.IndexOf('.');
        var integerDigits = point < 0 ? mantissa.Length : point;
        var digits = point < 0 ? mantissa : string.Concat(mantissa.AsSpan(0, point), mantissa.AsSpan(point + 1));
        var leadingZeros = digits.Length - digits.TrimStart('0').Length;
        digits = digits.Trim('0');
        // value = 0.d1d2...dk x 10^n
        var n = integerDigits + exponent - leadingZeros;
        var k = digits.Length;

        string body;
        if (k <= n && n <= 21) body = digits + new string('0', n - k);
        else if (0 < n && n <= 21) body = string.Concat(digits.AsSpan(0, n), ".", digits.AsSpan(n));
        else if (-6 < n && n <= 0) body = "0." + new string('0', -n) + digits;
        else
        {
            var e = n - 1;
            var sign = e < 0 ? "-" : "+";
            body = (k == 1 ? digits : string.Concat(digits.AsSpan(0, 1), ".", digits.AsSpan(1)))
                + "e" + sign + Math.Abs(e).ToString(CultureInfo.InvariantCulture);
        }
        return value < 0 ? "-" + body : body;
    }

    /// <summary>StringToNumber (7.1.4.1.1): whitespace-trimmed decimal, Infinity, or 0x/0o/0b integer; "" is 0, anything else NaN.</summary>
    internal static double FromString(string text)
    {
        var s = text.AsSpan().Trim(WhiteSpaceAndLineTerminators);
        if (s.IsEmpty) return 0;
        if (s.Length > 2 && s[0] == '0')
        {
            var radix = s[1] switch { 'x' or 'X' => 16, 'o' or 'O' => 8, 'b' or 'B' => 2, _ => 0 };
            if (radix != 0) return ParseNonDecimal(s[2..], radix);
        }
        var start = s[0] is '+' or '-' ? 1 : 0;
        var unsigned = s[start..];
        if (unsigned.SequenceEqual("Infinity")) return s[0] == '-' ? double.NegativeInfinity : double.PositiveInfinity;
        if (!IsStrUnsignedDecimalLiteral(unsigned)) return double.NaN;
        // The syntax is checked above, so .NET only does the (correctly rounded) decimal conversion.
        return double.Parse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture);
    }

    private static double ParseNonDecimal(ReadOnlySpan<char> digits, int radix)
    {
        var value = BigInteger.Zero;
        foreach (var c in digits)
        {
            var digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'z' => c - 'a' + 10,
                >= 'A' and <= 'Z' => c - 'A' + 10,
                _ => int.MaxValue,
            };
            if (digit >= radix) return double.NaN;
            value = value * radix + digit;
        }
        return (double)value;
    }

    // StrUnsignedDecimalLiteral without Infinity: digits [. digits] [exponent] | . digits [exponent].
    private static bool IsStrUnsignedDecimalLiteral(ReadOnlySpan<char> s)
    {
        var i = 0;
        var integer = CountDigits(s, ref i);
        var fraction = 0;
        if (i < s.Length && s[i] == '.') { i++; fraction = CountDigits(s, ref i); }
        if (integer == 0 && fraction == 0) return false;
        if (i < s.Length && s[i] is 'e' or 'E')
        {
            i++;
            if (i < s.Length && s[i] is '+' or '-') i++;
            if (CountDigits(s, ref i) == 0) return false;
        }
        return i == s.Length;
    }

    private static int CountDigits(ReadOnlySpan<char> s, ref int i)
    {
        var start = i;
        while (i < s.Length && s[i] is >= '0' and <= '9') i++;
        return i - start;
    }

    // WhiteSpace (TAB, VT, FF, ZWNBSP, any Zs) and LineTerminator (LF, CR, LS, PS).
    private static readonly char[] WhiteSpaceAndLineTerminators = Enumerable.Range(0, char.MaxValue + 1)
        .Select(c => (char)c)
        .Where(c => c is '\t' or '\v' or '\f' or '\n' or '\r' or (char)0xFEFF or (char)0x2028 or (char)0x2029
            || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator)
        .ToArray();
}
