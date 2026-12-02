using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace GhCopilot.Core.Settings
{
    /// <summary>
    /// Persistent user-wide communication and workflow preferences stored as editable SKILL.md
    /// under %LOCALAPPDATA%\BIMCommandCenter\user-skills\user-preferences\SKILL.md.
    /// </summary>
    public static class UserPreferencesSkillStore
    {
        public const int MaxRules = 25;
        private static readonly object SyncLock = new object();

        private static readonly Regex SecretPattern = new Regex(
            @"(?:AIza[0-9A-Za-z\-_]{20,}|sk-[A-Za-z0-9\-_]{16,}|ghp_[A-Za-z0-9]{20,}|Bearer\s+[A-Za-z0-9\._\-]{16,})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string DefaultSkillPath
        {
            get
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(localAppData, "BIMCommandCenter", "user-skills", "user-preferences", "SKILL.md");
            }
        }

        public static string BuildDefaultTemplate(IEnumerable<string>? rules = null)
        {
            var sb = new StringBuilder();
            sb.AppendLine("---");
            sb.AppendLine("name: user-preferences");
            sb.AppendLine("description: Durable user communication and workflow preferences shared across Archie and Mantis sessions.");
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine("# User Preferences");
            sb.AppendLine();
            sb.AppendLine("Apply these preferences unless the user explicitly overrides them for the current request.");
            sb.AppendLine();
            sb.AppendLine("## Recorded preferences");
            sb.AppendLine();
            if (rules != null)
            {
                foreach (string r in rules)
                {
                    if (!string.IsNullOrWhiteSpace(r))
                        sb.AppendLine("- " + r.Trim());
                }
            }
            return sb.ToString();
        }

        public static string LoadMarkdown(string? filePath = null)
        {
            string target = ResolvePath(filePath);
            lock (SyncLock)
            {
                if (!File.Exists(target)) return string.Empty;
                try { return File.ReadAllText(target, Encoding.UTF8); }
                catch { return string.Empty; }
            }
        }

        public static string SaveMarkdown(string markdown, string? filePath = null)
        {
            string target = ResolvePath(filePath);
            string sanitized = SecretPattern.Replace(markdown ?? string.Empty, "[REDACTED]");
            if (sanitized.IndexOf("name:", StringComparison.OrdinalIgnoreCase) < 0 ||
                !sanitized.TrimStart().StartsWith("---", StringComparison.Ordinal))
            {
                List<string> extracted = ExtractRules(sanitized);
                sanitized = BuildDefaultTemplate(extracted);
            }

            lock (SyncLock)
            {
                string? dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(target, sanitized, Encoding.UTF8);
            }
            return sanitized;
        }

        public static List<string> ListPreferences(string? filePath = null)
        {
            string md = LoadMarkdown(filePath);
            return ExtractRules(md);
        }

        public static List<string> AddPreference(string preferenceLine, string? filePath = null)
        {
            string clean = (preferenceLine ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            clean = clean.TrimStart('-', '*', '•', ' ');
            clean = SecretPattern.Replace(clean, "[REDACTED]").Trim();

            string target = ResolvePath(filePath);
            lock (SyncLock)
            {
                string existingMd = File.Exists(target) ? File.ReadAllText(target, Encoding.UTF8) : string.Empty;
                List<string> rules = ExtractRules(existingMd);
                if (!string.IsNullOrWhiteSpace(clean) &&
                    !rules.Any(r => string.Equals(r, clean, StringComparison.OrdinalIgnoreCase)))
                {
                    rules.Add(clean);
                    if (rules.Count > MaxRules)
                    {
                        rules = rules.Skip(rules.Count - MaxRules).ToList();
                    }
                    string updated = BuildDefaultTemplate(rules);
                    string? dir = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(target, updated, Encoding.UTF8);
                }
                return rules;
            }
        }

        public static string FormatForPrompt(string? filePath = null)
        {
            List<string> rules = ListPreferences(filePath);
            if (rules.Count == 0) return string.Empty;

            var sb = new StringBuilder();
            sb.AppendLine("[USER PREFERENCES — APPLY UNLESS OVERRIDDEN]:");
            foreach (string r in rules.Take(10))
            {
                sb.AppendLine("- " + r);
            }
            return sb.ToString().TrimEnd();
        }

        public static List<string> ExtractRules(string markdown)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(markdown)) return result;

            bool inFrontmatter = false;
            string[] lines = markdown.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = (lines[i] ?? string.Empty).Trim();
                if (i == 0 && line == "---")
                {
                    inFrontmatter = true;
                    continue;
                }
                if (inFrontmatter)
                {
                    if (line == "---") inFrontmatter = false;
                    continue;
                }
                if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
                {
                    string item = line.Substring(2).Trim();
                    item = SecretPattern.Replace(item, "[REDACTED]");
                    if (!string.IsNullOrWhiteSpace(item) &&
                        !result.Any(r => string.Equals(r, item, StringComparison.OrdinalIgnoreCase)))
                    {
                        result.Add(item);
                    }
                }
            }
            return result;
        }

        private static string ResolvePath(string? filePath)
        {
            return string.IsNullOrWhiteSpace(filePath) ? DefaultSkillPath : filePath!.Trim();
        }
    }
}
