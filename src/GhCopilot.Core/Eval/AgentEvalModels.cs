using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace GhCopilot.Core.Eval
{
    public sealed class EvalCase
    {
        public string Id { get; set; } = string.Empty;
        public string Host { get; set; } = "rhino"; // "rhino" | "revit"
        public string Category { get; set; } = string.Empty;
        public string Prompt { get; set; } = string.Empty;
        public List<string> ExpectedTools { get; set; } = new List<string>();
        public string? RequiredKnowledgeId { get; set; }
        public int MaxInvalidGeometry { get; set; }
        public bool RequireSolid { get; set; }
        public Dictionary<string, string> CustomAssertions { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class EvalCaseResult
    {
        public string CaseId { get; set; } = string.Empty;
        public string Host { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public bool Passed { get; set; }
        public double Score { get; set; }
        public long DurationMs { get; set; }
        public List<string> ChecksPassed { get; set; } = new List<string>();
        public List<string> ChecksFailed { get; set; } = new List<string>();
        public string Notes { get; set; } = string.Empty;
    }

    public sealed class EvalSuiteReport
    {
        public DateTime RunTimestampUtc { get; set; } = DateTime.UtcNow;
        public string Mode { get; set; } = "offline_deterministic";
        public int TotalCases => Results.Count;
        public int PassedCases => Results.Count(r => r.Passed);
        public double PassRatePercent => TotalCases == 0 ? 0.0 : Math.Round(100.0 * PassedCases / TotalCases, 1);
        public List<EvalCaseResult> Results { get; set; } = new List<EvalCaseResult>();

        public Dictionary<string, string> GetCategoryBreakdown()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var grp in Results.GroupBy(r => r.Category ?? "general", StringComparer.OrdinalIgnoreCase))
            {
                int passed = grp.Count(x => x.Passed);
                int total = grp.Count();
                map[grp.Key] = $"{passed}/{total}";
            }
            return map;
        }

        public string FormatMarkdownSummary()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"### Eval Scorecard ({Mode}) — {PassedCases}/{TotalCases} passed ({PassRatePercent.ToString("F1", CultureInfo.InvariantCulture)}%)");
            sb.AppendLine();
            sb.AppendLine("| Case ID | Host | Category | Status | Score | Notes |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");
            foreach (EvalCaseResult r in Results)
            {
                string status = r.Passed ? "PASS" : "FAIL";
                string note = r.ChecksFailed.Count > 0 ? string.Join("; ", r.ChecksFailed) : r.Notes;
                sb.AppendLine($"| `{r.CaseId}` | {r.Host} | {r.Category} | {status} | {r.Score.ToString("F2", CultureInfo.InvariantCulture)} | {note} |");
            }
            return sb.ToString().TrimEnd();
        }
    }
}
