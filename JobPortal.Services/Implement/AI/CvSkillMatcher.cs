using System.Text.RegularExpressions;

namespace JobPortal.Services.AI;

/// <summary>
/// Keeps CV-parsed skills honest: a skill is accepted only if it is actually
/// written in the candidate's own CV text.
///
/// Why: Affinda maps CV text onto a skills taxonomy and can return skills the
/// candidate never wrote ("Content Repository API For Java",
/// "Capability Maturity Model Integration", "Python (Programming Language)"
/// for a mechanical supervisor ...). Those are AI-inferred, not CV skills.
/// </summary>
public static class CvSkillMatcher
{
    // "Python (Programming Language)" -> "Python"
    private static readonly Regex TrailingCategory =
        new(@"\s*\([^)]*\)\s*$", RegexOptions.Compiled);

    /// <summary>Lower-cases and flattens line breaks / dashes / spacing so
    /// "Arc-\nWelding" and "arc welding" compare equal.</summary>
    public static string NormalizeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var t = text.ToLowerInvariant();
        t = Regex.Replace(t, @"[\r\n\t\u00a0\-\u2010-\u2015_]+", " ");
        t = Regex.Replace(t, @"\s+", " ");
        return " " + t.Trim() + " ";
    }

    /// <summary>True when the skill's name is written in the (normalised) CV text.</summary>
    public static bool AppearsInCv(string? skillName, string normalizedCvText)
    {
        if (string.IsNullOrWhiteSpace(skillName))
            return false;

        // nothing to verify against -> do not drop everything
        if (string.IsNullOrWhiteSpace(normalizedCvText))
            return true;

        var name = TrailingCategory.Replace(skillName.Trim(), "");
        name = NormalizeText(name).Trim();

        if (name.Length == 0)
            return false;

        // whole-word match; spaces in the skill may be any whitespace in the CV
        var pattern =
            @"(?<![\p{L}\p{N}])" +
            Regex.Escape(name).Replace(@"\ ", @"\s+") +
            @"(?![\p{L}\p{N}])";

        try
        {
            return Regex.IsMatch(
                normalizedCvText, pattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1));
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }
}