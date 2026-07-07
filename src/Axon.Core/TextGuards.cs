using System.Globalization;

namespace Axon.Core;

/// <summary>
/// Shared character predicate for the prompt-injection sanitizers (workflow argument values, screen-context
/// window titles). Single-sourced so the two sanitizers cannot drift: <see cref="char.IsControl(char)"/> alone
/// misses the Unicode line/paragraph separators (U+2028/U+2029) and format characters (bidi overrides,
/// zero-width marks) that also render as line breaks or reorder text — exactly the "forge a new directive
/// line" class the sanitizers exist to close.
/// </summary>
public static class TextGuards
{
    /// <summary>
    /// True when <paramref name="c"/> could forge a line break or visually reorder text if embedded raw:
    /// ASCII/C1 controls, Unicode line/paragraph separators, and format characters (Cf).
    /// </summary>
    public static bool CanForgeLine(char c)
    {
        if (char.IsControl(c)) return true;
        UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
        return cat is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format;
    }
}
