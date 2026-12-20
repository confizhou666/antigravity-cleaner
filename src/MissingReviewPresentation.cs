using System.Text;

using static AntigravityCleaner.Ui.UiText;

namespace AntigravityCleaner;

internal static class MissingReviewPresentation
{
    internal static string? Label(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var result = new StringBuilder();
        bool space = false;
        foreach (var rune in value.EnumerateRunes())
        {
            // A one-line display hint, not markup. Strip invisible formatting and direction controls.
            var category = Rune.GetUnicodeCategory(rune);
            if (category is System.Globalization.UnicodeCategory.Format) continue;
            if (Rune.IsControl(rune) || Rune.IsWhiteSpace(rune)) { space = result.Length > 0; continue; }
            if (result.Length >= 72) { result.Append('…'); break; }
            if (space) result.Append(' ');
            space = false;
            result.Append(rune.ToString());
        }
        string label = result.ToString();
        return label.Length == 0 || Guid.TryParse(label, out _) ? null : label;
    }

    internal static string Title(MissingRoot group, int number)
    {
        // A missing original has no trustworthy title. Use a child's name as a clue, not as its title.
        string? clue = Label(group.Example);
        return clue != null ? Format("GroupWithTitle", number, clue) : Format("Group", number);
    }

    internal static string MemberName(MissingReviewMember m, int number)
        => Label(m.Title) ?? Label(m.AgentName) ?? (m.Step is int step ? Format("Step", step) : Format("Unnamed", number));

    internal static bool CanReview(ScanResult s) => !(s.Interrupted || s.DbLoadFailed || s.HasUnverifiedIndexedRefs);
}
