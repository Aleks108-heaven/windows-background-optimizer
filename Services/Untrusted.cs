using System.Globalization;
using System.IO;
using System.Text;

namespace BgOptimizer.Services;

/// <summary>
/// Service names, file names and startup entries are whatever the program that made them wanted them to be. Before such
/// text is put in front of a person, or of a language model, it is made harmless to read.
/// </summary>
internal static class Untrusted
{
    /// <summary>
    /// One line: control characters and line breaks become spaces, and invisible format characters are removed
    /// (a right-to-left override makes "gpj.exe" read as "exe.jpg"). Cut at <paramref name="max"/> characters.
    /// </summary>
    public static string Line(string? text, int max = 260)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(Math.Min(text.Length, max + 1));
        foreach (var c in text)
        {
            var category = char.GetUnicodeCategory(c);
            if (category == UnicodeCategory.Format) continue;
            sb.Append(char.IsControl(c) || category is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c);
            if (sb.Length > max) break;
        }
        if (sb.Length <= max) return sb.ToString();
        sb.Length = char.IsHighSurrogate(sb[max - 1]) ? max - 1 : max;
        return sb.Append('…').ToString();
    }

    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The user's folder, and with it the account name, written as %USERPROFILE%.</summary>
    public static string WithoutUserName(string? text) =>
        string.IsNullOrEmpty(text) || Profile.Length == 0 ? text ?? "" : text.Replace(Profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
}
