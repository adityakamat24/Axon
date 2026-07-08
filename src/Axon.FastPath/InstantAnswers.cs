using System.Globalization;
using System.Text.RegularExpressions;

namespace Axon.FastPath;

/// <summary>
/// Pure, $0, offline "instant answer" evaluators for Tier-0 FastPath: arithmetic, unit conversion,
/// and "time in &lt;city&gt;". Every method here is a deterministic function of its inputs — no I/O, no
/// randomness — except <see cref="TryTimeInCity(string?, out string)"/>'s convenience overload, which
/// reads the real wall clock for the "now" instant (see its remarks).
///
/// <para><b>Why this class parses BOTH symbols ("23 * 7 + 12") and words ("23 times 7 plus 12"):</b>
/// <see cref="UtteranceNormalizer"/> (upstream of every Tier-0 catalog match) strips all non-word,
/// non-space characters — so by the time a FastPath regex ever sees a transcript, symbols like
/// <c>+ - * / % ^ .</c> are already gone (turned into spaces). A TYPED query like "23 * 7 + 12" therefore
/// arrives at <see cref="IntentCatalog"/> as "23 7 12" with the operators lost — unrecoverable at that
/// layer. Word-phrased arithmetic ("23 times 7 plus 12"), which is how this is actually spoken, survives
/// normalization intact and IS reachable via Tier-0. The symbol grammar is preserved here so this
/// evaluator is exhaustively correct on its own terms (and reachable by any FUTURE caller that hands it
/// raw, non-normalized text — e.g. a typed chat box) — see the class remarks on <see cref="IntentCatalog"/>
/// for exactly which phrasing shapes are wired into Tier-0 today.</para>
/// </summary>
public static class InstantAnswers
{
    // ── Arithmetic ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Evaluates an arithmetic expression: <c>+ - * / % ^</c> (symbol or word form: plus/minus/times or
    /// multiplied by/divided by or over/mod or modulo/to the power of or raised to), parentheses, decimals
    /// (<c>.</c> or the spoken "point"), and "X percent of Y" / "X% of Y" (anywhere in the expression, or as
    /// the whole input). Returns false when <paramref name="input"/> does not parse as arithmetic at all
    /// (the caller should fall through to the LLM). Division/modulo by zero is treated as a legitimately
    /// ANSWERED case (not a parse failure) — it gets a friendly spoken reply rather than a crash or a wasted
    /// LLM turn.
    /// </summary>
    public static bool TryEvaluateArithmetic(string? input, out string reply)
    {
        reply = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        string text = input.Trim().ToLowerInvariant();

        // Whole-expression "X percent of Y" gets a nicer, explicit reply ("15% of 240 is 36.").
        Match whole = PercentOfWhole.Match(text);
        if (whole.Success)
        {
            if (!TryParseDecimal(whole.Groups["pct"].Value, out decimal pct)) return false;
            if (!TryParseDecimal(whole.Groups["base"].Value, out decimal bse)) return false;
            decimal wholeResult = pct / 100m * bse;
            reply = $"{FormatNumber(pct)}% of {FormatNumber(bse)} is {FormatNumber(wholeResult)}.";
            return true;
        }

        // Embedded "X percent of Y" (inside a larger expression) rewrites to plain arithmetic first.
        string rewritten = PercentOfEmbedded.Replace(text, "(($1/100)*$2)");
        rewritten = RewriteWordOperators(rewritten);

        var parser = new ArithmeticParser(rewritten);
        if (!parser.TryParse(out decimal value))
        {
            if (parser.DivideByZero)
            {
                reply = "You can't divide by zero.";
                return true;
            }
            return false;
        }

        reply = $"That's {FormatNumber(value)}.";
        return true;
    }

    private static readonly Regex PercentOfWhole = new(
        @"^(?<pct>-?\d+(?:\.\d+)?)\s*(?:%|percent)\s*of\s*(?<base>-?\d+(?:\.\d+)?)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PercentOfEmbedded = new(
        @"(-?\d+(?:\.\d+)?)\s*(?:%|percent)\s*of\s*(-?\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Rewrites word-form operators (and the spoken decimal "point") to their symbol equivalents so the
    /// generic parser only ever has to understand symbols. Order matters: longer phrases before their
    /// single-word substrings ("to the power of" before a bare "to"; "multiplied by" before "times").
    /// </summary>
    private static string RewriteWordOperators(string s)
    {
        s = Regex.Replace(s, @"\braised\s+to\s+the\s+power\s+of\b", " ^ ");
        s = Regex.Replace(s, @"\bto\s+the\s+power\s+of\b", " ^ ");
        s = Regex.Replace(s, @"\braised\s+to\b", " ^ ");
        s = Regex.Replace(s, @"\bmultiplied\s+by\b", " * ");
        s = Regex.Replace(s, @"\bdivided\s+by\b", " / ");
        s = Regex.Replace(s, @"\bmodulo\b", " % ");
        s = Regex.Replace(s, @"\bmod\b", " % ");
        // A lone "X percent" (no "of" — already handled above) is a postfix "divide by 100".
        s = Regex.Replace(s, @"(\d+(?:\.\d+)?)\s*percent\b", "($1/100)");
        s = Regex.Replace(s, @"\badded\s+to\b", " + ");
        s = Regex.Replace(s, @"\bplus\b", " + ");
        s = Regex.Replace(s, @"\bminus\b", " - ");
        s = Regex.Replace(s, @"\btimes\b", " * ");
        s = Regex.Replace(s, @"\bover\b", " / ");
        s = Regex.Replace(s, @"\bnegative\s+(?=\d)", "-");
        // Spoken decimal: "3 point 5" → "3.5" (only between two digit groups).
        s = Regex.Replace(s, @"(\d+)\s+point\s+(\d+)", "$1.$2");
        return s;
    }

    /// <summary>
    /// Recursive-descent parser over <c>+ - * / % ^ ( )</c> and decimal literals, using <see cref="decimal"/>
    /// throughout for exact base-10 arithmetic (no float noise). PURE — no I/O, holds only its cursor.
    /// </summary>
    private sealed class ArithmeticParser
    {
        private readonly string _s;
        private int _pos;

        public bool DivideByZero { get; private set; }

        public ArithmeticParser(string s) => _s = s;

        /// <summary>True iff the ENTIRE (trimmed) input was consumed as one valid expression.</summary>
        public bool TryParse(out decimal result)
        {
            result = 0m;
            SkipWs();
            if (_pos >= _s.Length) return false;
            if (!TryExpr(out result)) return false;
            SkipWs();
            return _pos == _s.Length;
        }

        private bool TryExpr(out decimal val)
        {
            if (!TryTerm(out val)) return false;
            while (true)
            {
                SkipWs();
                char c = Peek();
                if (c == '+') { _pos++; if (!TryTerm(out decimal r)) return false; val += r; }
                else if (c == '-') { _pos++; if (!TryTerm(out decimal r)) return false; val -= r; }
                else break;
            }
            return true;
        }

        private bool TryTerm(out decimal val)
        {
            if (!TryPower(out val)) return false;
            while (true)
            {
                SkipWs();
                char c = Peek();
                if (c == '*') { _pos++; if (!TryPower(out decimal r)) return false; val *= r; }
                else if (c == '/')
                {
                    _pos++;
                    if (!TryPower(out decimal r)) return false;
                    if (r == 0m) { DivideByZero = true; return false; }
                    val /= r;
                }
                else if (c == '%')
                {
                    _pos++;
                    if (!TryPower(out decimal r)) return false;
                    if (r == 0m) { DivideByZero = true; return false; }
                    val %= r;
                }
                else break;
            }
            return true;
        }

        private bool TryPower(out decimal val)
        {
            if (!TryUnary(out val)) return false;
            SkipWs();
            if (Peek() == '^')
            {
                _pos++;
                if (!TryPower(out decimal exp)) return false; // right-associative
                val = Pow(val, exp);
            }
            return true;
        }

        private bool TryUnary(out decimal val)
        {
            val = 0m;
            SkipWs();
            if (Peek() == '-') { _pos++; if (!TryUnary(out decimal r)) return false; val = -r; return true; }
            if (Peek() == '+') { _pos++; return TryUnary(out val); }
            return TryPrimary(out val);
        }

        private bool TryPrimary(out decimal val)
        {
            val = 0m;
            SkipWs();
            if (Peek() == '(')
            {
                _pos++;
                if (!TryExpr(out val)) return false;
                SkipWs();
                if (Peek() != ')') return false;
                _pos++;
                return true;
            }

            int start = _pos;
            while (_pos < _s.Length && (char.IsDigit(_s[_pos]) || _s[_pos] == '.')) _pos++;
            if (_pos == start) return false;
            return decimal.TryParse(_s.AsSpan(start, _pos - start), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out val);
        }

        private char Peek() => _pos < _s.Length ? _s[_pos] : '\0';
        private void SkipWs() { while (_pos < _s.Length && char.IsWhiteSpace(_s[_pos])) _pos++; }

        /// <summary>Integer exponents (the overwhelming common case) use exact repeated multiplication;
        /// fractional/negative/huge exponents fall back to <see cref="Math.Pow(double,double)"/> (minor,
        /// documented precision loss — acceptable for a spoken instant answer).</summary>
        private static decimal Pow(decimal b, decimal e)
        {
            if (e == Math.Floor(e) && e >= 0 && e <= 128)
            {
                decimal r = 1m;
                int n = (int)e;
                for (int i = 0; i < n; i++) r *= b;
                return r;
            }
            return (decimal)Math.Pow((double)b, (double)e);
        }
    }

    private static bool TryParseDecimal(string s, out decimal d) =>
        decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out d);

    /// <summary>Trims float/decimal noise and trailing zeros: 36.000 → "36"; 5.60 → "5.6".</summary>
    private static string FormatNumber(decimal d)
    {
        decimal rounded = Math.Round(d, 10, MidpointRounding.AwayFromZero);
        string s = rounded.ToString("0.##########", CultureInfo.InvariantCulture);
        return s == "-0" ? "0" : s;
    }

    // ── Unit conversion ───────────────────────────────────────────────────────────

    private enum UnitCategory { Length, Mass, Temperature, Data, Speed, Volume, Time }

    /// <summary>alias (as typed/spoken) → canonical unit key.</summary>
    private static readonly Dictionary<string, string> UnitAlias = new(StringComparer.Ordinal)
    {
        // length (base: meter)
        ["m"] = "m", ["meter"] = "m", ["meters"] = "m", ["metre"] = "m", ["metres"] = "m",
        ["km"] = "km", ["kilometer"] = "km", ["kilometers"] = "km", ["kilometre"] = "km", ["kilometres"] = "km",
        ["mi"] = "mi", ["mile"] = "mi", ["miles"] = "mi",
        ["ft"] = "ft", ["foot"] = "ft", ["feet"] = "ft",
        ["in"] = "in", ["inch"] = "in", ["inches"] = "in",
        ["cm"] = "cm", ["centimeter"] = "cm", ["centimeters"] = "cm", ["centimetre"] = "cm", ["centimetres"] = "cm",
        // mass (base: kilogram)
        ["kg"] = "kg", ["kilogram"] = "kg", ["kilograms"] = "kg",
        ["lb"] = "lb", ["lbs"] = "lb", ["pound"] = "lb", ["pounds"] = "lb",
        ["g"] = "g", ["gram"] = "g", ["grams"] = "g",
        ["oz"] = "oz", ["ounce"] = "oz", ["ounces"] = "oz",
        // temperature
        ["c"] = "c", ["celsius"] = "c", ["centigrade"] = "c",
        ["f"] = "f", ["fahrenheit"] = "f",
        ["k"] = "k", ["kelvin"] = "k",
        // data (base: byte, 1024-based)
        ["kb"] = "kb", ["kilobyte"] = "kb", ["kilobytes"] = "kb",
        ["mb"] = "mb", ["megabyte"] = "mb", ["megabytes"] = "mb",
        ["gb"] = "gb", ["gigabyte"] = "gb", ["gigabytes"] = "gb",
        ["tb"] = "tb", ["terabyte"] = "tb", ["terabytes"] = "tb",
        // speed (base: km/h)
        ["kmh"] = "kmh", ["kph"] = "kmh", ["kmph"] = "kmh",
        ["mph"] = "mph",
        // volume (base: liter)
        ["l"] = "l", ["liter"] = "l", ["liters"] = "l", ["litre"] = "l", ["litres"] = "l",
        ["gal"] = "gal", ["gallon"] = "gal", ["gallons"] = "gal",
        ["ml"] = "ml", ["milliliter"] = "ml", ["milliliters"] = "ml", ["millilitre"] = "ml", ["millilitres"] = "ml",
        // time (base: second)
        ["min"] = "min", ["minute"] = "min", ["minutes"] = "min",
        ["h"] = "h", ["hr"] = "h", ["hrs"] = "h", ["hour"] = "h", ["hours"] = "h",
        ["s"] = "s", ["sec"] = "s", ["secs"] = "s", ["second"] = "s", ["seconds"] = "s",
        ["day"] = "day", ["days"] = "day",
    };

    /// <summary>canonical unit key → (category, factor to that category's base unit).</summary>
    private static readonly Dictionary<string, (UnitCategory Cat, decimal ToBase)> UnitTable = new(StringComparer.Ordinal)
    {
        ["m"] = (UnitCategory.Length, 1m),
        ["km"] = (UnitCategory.Length, 1000m),
        ["mi"] = (UnitCategory.Length, 1609.344m),
        ["ft"] = (UnitCategory.Length, 0.3048m),
        ["in"] = (UnitCategory.Length, 0.0254m),
        ["cm"] = (UnitCategory.Length, 0.01m),

        ["kg"] = (UnitCategory.Mass, 1m),
        ["lb"] = (UnitCategory.Mass, 0.45359237m),
        ["g"] = (UnitCategory.Mass, 0.001m),
        ["oz"] = (UnitCategory.Mass, 0.028349523125m),

        ["c"] = (UnitCategory.Temperature, 0m), // temperature uses dedicated formulas, not a linear factor
        ["f"] = (UnitCategory.Temperature, 0m),
        ["k"] = (UnitCategory.Temperature, 0m),

        ["kb"] = (UnitCategory.Data, 1024m),
        ["mb"] = (UnitCategory.Data, 1024m * 1024m),
        ["gb"] = (UnitCategory.Data, 1024m * 1024m * 1024m),
        ["tb"] = (UnitCategory.Data, 1024m * 1024m * 1024m * 1024m),

        ["kmh"] = (UnitCategory.Speed, 1m),
        ["mph"] = (UnitCategory.Speed, 1.609344m),

        ["l"] = (UnitCategory.Volume, 1m),
        ["gal"] = (UnitCategory.Volume, 3.785411784m),
        ["ml"] = (UnitCategory.Volume, 0.001m),

        ["min"] = (UnitCategory.Time, 60m),
        ["h"] = (UnitCategory.Time, 3600m),
        ["s"] = (UnitCategory.Time, 1m),
        ["day"] = (UnitCategory.Time, 86400m),
    };

    private static readonly Dictionary<string, string> UnitDisplay = new(StringComparer.Ordinal)
    {
        ["m"] = "meters", ["km"] = "km", ["mi"] = "miles", ["ft"] = "feet", ["in"] = "inches", ["cm"] = "cm",
        ["kg"] = "kg", ["lb"] = "lb", ["g"] = "g", ["oz"] = "oz",
        ["c"] = "°C", ["f"] = "°F", ["k"] = "K",
        ["kb"] = "KB", ["mb"] = "MB", ["gb"] = "GB", ["tb"] = "TB",
        ["kmh"] = "km/h", ["mph"] = "mph",
        ["l"] = "liters", ["gal"] = "gallons", ["ml"] = "mL",
        ["min"] = "minutes", ["h"] = "hours", ["s"] = "seconds", ["day"] = "days",
    };

    private static readonly Regex ConvertPattern = new(
        @"^(?:convert\s+)?(?<num>-?\d+(?:\.\d+)?)\s*(?<unit1>[a-z]+)\s+(?:to|into|in)\s+(?<unit2>[a-z]+)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Parses "convert 5 km to miles" / "5km in miles" / "5 km into miles" and converts across a curated
    /// unit table (length, mass, temperature, data — 1024-based, speed, volume, time). Returns false for
    /// an unrecognized unit, a category mismatch (e.g. km → kg), or a non-matching shape — the caller
    /// should fall through to the LLM.
    /// </summary>
    public static bool TryConvertUnits(string? input, out string reply)
    {
        reply = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
            return false;

        Match m = ConvertPattern.Match(input.Trim().ToLowerInvariant());
        if (!m.Success) return false;

        if (!TryParseDecimal(m.Groups["num"].Value, out decimal amount)) return false;

        if (!UnitAlias.TryGetValue(m.Groups["unit1"].Value, out string? u1)) return false;
        if (!UnitAlias.TryGetValue(m.Groups["unit2"].Value, out string? u2)) return false;
        if (!UnitTable.TryGetValue(u1, out var d1)) return false;
        if (!UnitTable.TryGetValue(u2, out var d2)) return false;
        if (d1.Cat != d2.Cat) return false; // e.g. km → kg: not the same dimension

        decimal result = d1.Cat == UnitCategory.Temperature
            ? FromCelsius(ToCelsius(amount, u1), u2)
            : amount * d1.ToBase / d2.ToBase;

        // Round the CONVERTED result to 2 decimal places for a clean spoken reply (5 km → "3.11 miles",
        // not "3.1068559612 miles"); the original amount is echoed back exactly as given.
        reply = $"{FormatNumber(amount)} {UnitDisplay[u1]} is {FormatNumber(Math.Round(result, 2, MidpointRounding.AwayFromZero))} {UnitDisplay[u2]}.";
        return true;
    }

    private static decimal ToCelsius(decimal v, string unit) => unit switch
    {
        "f" => (v - 32m) * 5m / 9m,
        "k" => v - 273.15m,
        _ => v, // "c"
    };

    private static decimal FromCelsius(decimal c, string unit) => unit switch
    {
        "f" => c * 9m / 5m + 32m,
        "k" => c + 273.15m,
        _ => c, // "c"
    };

    // ── Time in city ──────────────────────────────────────────────────────────────

    /// <summary>~40 major-city → IANA timezone id. .NET 8 on Windows accepts IANA ids directly in
    /// <see cref="TimeZoneInfo.FindSystemTimeZoneById"/> (ICU-backed since .NET 6); <see cref="ResolveTimeZone"/>
    /// falls back to the Windows-id mapping if that ever fails on an older/invariant-globalization host.</summary>
    private static readonly Dictionary<string, string> CityTimeZones = new(StringComparer.Ordinal)
    {
        ["new york"] = "America/New_York",
        ["nyc"] = "America/New_York",
        ["boston"] = "America/New_York",
        ["miami"] = "America/New_York",
        ["los angeles"] = "America/Los_Angeles",
        ["san francisco"] = "America/Los_Angeles",
        ["seattle"] = "America/Los_Angeles",
        ["chicago"] = "America/Chicago",
        ["denver"] = "America/Denver",
        ["phoenix"] = "America/Phoenix",
        ["honolulu"] = "Pacific/Honolulu",
        ["anchorage"] = "America/Anchorage",
        ["toronto"] = "America/Toronto",
        ["vancouver"] = "America/Vancouver",
        ["mexico city"] = "America/Mexico_City",
        ["sao paulo"] = "America/Sao_Paulo",
        ["buenos aires"] = "America/Argentina/Buenos_Aires",
        ["london"] = "Europe/London",
        ["dublin"] = "Europe/Dublin",
        ["paris"] = "Europe/Paris",
        ["berlin"] = "Europe/Berlin",
        ["madrid"] = "Europe/Madrid",
        ["rome"] = "Europe/Rome",
        ["amsterdam"] = "Europe/Amsterdam",
        ["zurich"] = "Europe/Zurich",
        ["stockholm"] = "Europe/Stockholm",
        ["athens"] = "Europe/Athens",
        ["istanbul"] = "Europe/Istanbul",
        ["moscow"] = "Europe/Moscow",
        ["cairo"] = "Africa/Cairo",
        ["johannesburg"] = "Africa/Johannesburg",
        ["lagos"] = "Africa/Lagos",
        ["dubai"] = "Asia/Dubai",
        ["mumbai"] = "Asia/Kolkata",
        ["delhi"] = "Asia/Kolkata",
        ["new delhi"] = "Asia/Kolkata",
        ["bangalore"] = "Asia/Kolkata",
        ["tokyo"] = "Asia/Tokyo",
        ["beijing"] = "Asia/Shanghai",
        ["shanghai"] = "Asia/Shanghai",
        ["hong kong"] = "Asia/Hong_Kong",
        ["singapore"] = "Asia/Singapore",
        ["seoul"] = "Asia/Seoul",
        ["bangkok"] = "Asia/Bangkok",
        ["jakarta"] = "Asia/Jakarta",
        ["manila"] = "Asia/Manila",
        ["kuala lumpur"] = "Asia/Kuala_Lumpur",
        ["sydney"] = "Australia/Sydney",
        ["melbourne"] = "Australia/Melbourne",
        ["auckland"] = "Pacific/Auckland",
    };

    /// <summary>
    /// Convenience overload for production callers: uses the REAL wall clock (<see cref="DateTime.UtcNow"/>).
    /// Not used by the exact-value unit tests (which pin <c>utcNow</c>) because — unlike
    /// <c>query_time</c>'s injected <see cref="IClock"/>, which is display-only and carries no explicit
    /// UTC/local distinction — a city TIME CONVERSION needs a real UTC instant to be meaningful at all.
    /// </summary>
    public static bool TryTimeInCity(string? city, out string reply) =>
        TryTimeInCity(city, DateTime.UtcNow, out reply);

    /// <summary>Deterministic overload used by tests: converts <paramref name="utcNow"/> into the named
    /// city's local time. Returns false for an unknown city or an unresolvable timezone id.</summary>
    public static bool TryTimeInCity(string? city, DateTime utcNow, out string reply)
    {
        reply = string.Empty;
        if (string.IsNullOrWhiteSpace(city))
            return false;

        string key = Regex.Replace(city.Trim().ToLowerInvariant(), @"\s+", " ");
        if (!CityTimeZones.TryGetValue(key, out string? ianaId))
            return false;

        TimeZoneInfo? tz = ResolveTimeZone(ianaId);
        if (tz is null)
            return false;

        DateTime local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), tz);
        reply = $"It's {local:h:mm tt} in {ToTitleCase(key)}.";
        return true;
    }

    private static TimeZoneInfo? ResolveTimeZone(string ianaId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(ianaId);
        }
        catch (TimeZoneNotFoundException)
        {
            // Fallback for a host without ICU/IANA support: map IANA → Windows id and retry.
            try
            {
                if (TimeZoneInfo.TryConvertIanaIdToWindowsId(ianaId, out string? windowsId) && windowsId is not null)
                    return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
            }
            catch { /* fall through to null */ }
            return null;
        }
        catch (InvalidTimeZoneException)
        {
            return null;
        }
    }

    private static string ToTitleCase(string s)
    {
        string[] words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
            words[i] = words[i].Length > 0
                ? char.ToUpperInvariant(words[i][0]) + words[i][1..]
                : words[i];
        return string.Join(' ', words);
    }
}
