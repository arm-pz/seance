using System.Text.RegularExpressions;
using Seance.Core.Domain;

namespace Seance.Core.Catalog;

/// <summary>Parses the machine-readable llms.txt that skillsmith.tech publishes. Tolerant: unknown lines are skipped.</summary>
public static partial class LlmsTxtParser
{
    public sealed record Parsed(IReadOnlyList<(string Slug, string Description, string Category)> Skills, IReadOnlyList<WorkflowRow> Workflows);
    public sealed record WorkflowRow(int Number, string Slug, string Title, IReadOnlyList<IReadOnlyList<string>> Chain);

    [GeneratedRegex(@"^- \[(?<text>[^\]]+)\]\((?<url>https?://[^)\s]+)\)(?::\s*(?<desc>.*))?$")]
    private static partial Regex SkillLine();

    [GeneratedRegex(@"^- \[(?<title>[^\]]+)\]\((?<url>https?://[^)\s]+)\)\s*\(Workflow\s+(?<n>\d+)\s*[·\-:]\s*(?<slug>[a-z0-9-]+)\):\s*(?<chain>.+)$")]
    private static partial Regex WorkflowLine();

    public static Parsed Parse(string text, string expectedHost)
    {
        var skills = new List<(string, string, string)>();
        var workflows = new List<WorkflowRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var section = "";

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("## ")) { section = line[3..].Trim(); continue; }

            if (section.Equals("Workflows", StringComparison.OrdinalIgnoreCase))
            {
                var w = WorkflowLine().Match(line);
                if (!w.Success) continue;
                var slug = w.Groups["slug"].Value;
                if (!Slugs.IsValid(slug)) continue;
                workflows.Add(new WorkflowRow(int.Parse(w.Groups["n"].Value), slug, w.Groups["title"].Value.Trim(), ParseChain(w.Groups["chain"].Value)));
                continue;
            }

            if (section.Equals("Install", StringComparison.OrdinalIgnoreCase) || section.Length == 0) continue;

            var m = SkillLine().Match(line);
            if (!m.Success) continue;
            var slugText = m.Groups["text"].Value.Trim();
            if (!Slugs.IsValid(slugText)) continue;
            if (!Uri.TryCreate(m.Groups["url"].Value, UriKind.Absolute, out var u) ||
                !u.Host.Equals(expectedHost, StringComparison.OrdinalIgnoreCase)) continue;
            if (!seen.Add(slugText)) continue;
            skills.Add((slugText, m.Groups["desc"].Value.Trim(), section));
        }
        return new Parsed(skills, workflows);
    }

    public static IReadOnlyList<IReadOnlyList<string>> ParseChain(string chain)
    {
        var steps = new List<IReadOnlyList<string>>();
        foreach (var step in chain.Split("->", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var alts = step.Split([" or ", " / "], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(a => a.Trim().Trim('`', '.', ',')).Where(Slugs.IsValid).ToList();
            if (alts.Count > 0) steps.Add(alts);
        }
        return steps;
    }
}

public static partial class ModsPageParser
{
    [GeneratedRegex(@"/plugin install\s+(?<slug>[a-z0-9][a-z0-9-]{0,63})\s+--marketplace\s+(?<repo>[A-Za-z0-9][A-Za-z0-9._-]{0,38}/[A-Za-z0-9._-]{1,100})")]
    private static partial Regex InstallLine();

    /// <summary>Mods are the entries that show a plugin-install line on the /mods/ page. Returns slug to marketplace repo.</summary>
    public static IReadOnlyDictionary<string, string> ParseMods(string html)
    {
        var mainStart = html.IndexOf("<main", StringComparison.OrdinalIgnoreCase);
        var scope = mainStart >= 0 ? html[mainStart..] : html;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in InstallLine().Matches(scope))
            result.TryAdd(m.Groups["slug"].Value, m.Groups["repo"].Value);
        return result;
    }
}
