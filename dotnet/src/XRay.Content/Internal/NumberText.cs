using System.Globalization;

namespace XRay.Content.Internal;

/// <summary>Numbers as text the way upstream writes them.</summary>
internal static class NumberText
{
    /// <summary>
    /// The shortest digits that read back as <paramref name="value"/>, never with an exponent
    /// (Rust's <c>f64</c> <c>Display</c>).
    /// </summary>
    public static string Shortest(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsInfinity(value)) return value > 0 ? "inf" : "-inf";
        string text = value.ToString("R", CultureInfo.InvariantCulture);
        int e = text.IndexOf('E');
        if (e < 0) return text;

        int exponent = int.Parse(text.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        string sign = text[0] == '-' ? "-" : "";
        string mantissa = text[sign.Length..e];
        int dot = mantissa.IndexOf('.');
        string digits = mantissa.Replace(".", "");
        int point = (dot < 0 ? mantissa.Length : dot) + exponent;
        if (point <= 0) return sign + "0." + new string('0', -point) + digits;
        return point >= digits.Length
            ? sign + digits + new string('0', point - digits.Length)
            : sign + digits[..point] + "." + digits[point..];
    }

    /// <summary><paramref name="value"/> rounded to 15 significant digits, which drops the noise a
    /// binary fraction leaves in a stored value.</summary>
    public static double RoundTo15Digits(double value) =>
        double.Parse(value.ToString("E14", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
