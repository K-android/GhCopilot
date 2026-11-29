using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace GhCopilot.Core.Rhino
{
    public sealed class RhinoPythonValidationResult
    {
        public bool IsAllowed { get; set; }
        public List<string> BlockedReasons { get; set; } = new List<string>();
    }

    /// <summary>
    /// Static safety guard for Mantis's RhinoCommon Python tool ('run_rhino_python').
    /// Permits full RhinoCommon geometry APIs (Rhino, Rhino.Geometry, scriptcontext, rhinoscriptsyntax, math, System.Guid)
    /// while blocking shell execution, filesystem deletion/writing, process spawning, and network I/O.
    /// </summary>
    public static class RhinoPythonSafetyValidator
    {
        private const int MaxScriptLength = 32000;

        private static readonly (Regex Pattern, string Reason)[] BlockedRules =
        {
            (new Regex(@"\bimport\s+subprocess\b|\bfrom\s+subprocess\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                "Importing 'subprocess' is blocked for safety."),
            (new Regex(@"\bimport\s+shutil\b|\bfrom\s+shutil\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                "Importing 'shutil' is blocked for safety."),
            (new Regex(@"\bimport\s+(?:socket|urllib|urllib2|urllib3|requests|http|ftplib|smtplib|ctypes)\b|\bfrom\s+(?:socket|urllib|urllib2|urllib3|requests|http|ftplib|smtplib|ctypes)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                "Network and native-memory modules are blocked inside geometry scripts."),
            (new Regex(@"\bos\s*\.\s*(?:system|popen|spawn|exec|remove|unlink|rmdir|removedirs|rename|replace|chmod|chown|kill)\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                "OS shell/filesystem mutation calls (os.system/remove/etc.) are blocked."),
            (new Regex(@"\bSystem\s*\.\s*Diagnostics\s*\.\s*Process\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                "System.Diagnostics.Process is blocked inside geometry scripts."),
            (new Regex(@"\bSystem\s*\.\s*IO\s*\.\s*(?:File|Directory)\s*\.\s*(?:Delete|Move|WriteAll|Create|Append)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                "Filesystem write/delete APIs are blocked inside geometry scripts."),
            (new Regex(@"\bSystem\s*\.\s*Net\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                "System.Net network APIs are blocked inside geometry scripts."),
            (new Regex(@"(?<![A-Za-z0-9_\.])(?:eval|exec|__import__|compile)\s*\(", RegexOptions.Compiled),
                "Dynamic code execution (eval/exec/__import__/compile) is blocked."),
            (new Regex(@"\bopen\s*\([^)]*,\s*['""][^'""]*[wa\+x]", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                "Writing files via open() is blocked inside geometry scripts.")
        };

        public static RhinoPythonValidationResult Validate(string? code)
        {
            var result = new RhinoPythonValidationResult { IsAllowed = true };

            if (string.IsNullOrWhiteSpace(code))
            {
                result.IsAllowed = false;
                result.BlockedReasons.Add("Python script code must not be empty.");
                return result;
            }

            string text = code!;
            if (text.Length > MaxScriptLength)
            {
                result.IsAllowed = false;
                result.BlockedReasons.Add($"Python script exceeds maximum allowed length ({MaxScriptLength} chars).");
                return result;
            }

            foreach (var (pattern, reason) in BlockedRules)
            {
                if (pattern.IsMatch(text))
                {
                    result.IsAllowed = false;
                    result.BlockedReasons.Add(reason);
                }
            }

            return result;
        }
    }
}
