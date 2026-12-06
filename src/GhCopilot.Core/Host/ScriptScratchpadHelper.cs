using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GhCopilot.Core.Host
{
    public sealed class ScriptPatchOp
    {
        public string OldText { get; set; } = string.Empty;
        public string NewText { get; set; } = string.Empty;
    }

    /// <summary>
    /// Stores ephemeral agent scripts under %LOCALAPPDATA%\BIMCommandCenter\scripts so retries can send
    /// tiny search/replace patches instead of re-emitting an entire multi-hundred-line script.
    /// </summary>
    public static class ScriptScratchpadHelper
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public static string DefaultScriptsDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BIMCommandCenter",
            "scripts");

        public static string SaveScript(
            string code,
            string prefix = "rhino_py",
            string extension = ".py",
            string? directory = null)
        {
            string dir = string.IsNullOrWhiteSpace(directory) ? DefaultScriptsDir : directory!;
            if (!Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string safePrefix = string.IsNullOrWhiteSpace(prefix) ? "script" : prefix.Trim();
            string safeExt = string.IsNullOrWhiteSpace(extension) ? ".py" : (extension.StartsWith(".") ? extension : "." + extension);
            string fileName = $"{safePrefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N").Substring(0, 6)}{safeExt}";
            string fullPath = Path.Combine(dir, fileName);
            File.WriteAllText(fullPath, code ?? string.Empty, Utf8NoBom);
            return fullPath;
        }

        public static bool TryApplyPatches(
            string scriptPath,
            IReadOnlyList<ScriptPatchOp>? patches,
            out string updatedCode,
            out string error,
            string? allowedRootOverride = null)
        {
            updatedCode = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(scriptPath))
            {
                error = "scriptPath is empty.";
                return false;
            }

            try
            {
                string fullPath = Path.GetFullPath(scriptPath.Trim());
                string rootDir = Path.GetFullPath(string.IsNullOrWhiteSpace(allowedRootOverride) ? DefaultScriptsDir : allowedRootOverride!);
                if (!rootDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                    rootDir += Path.DirectorySeparatorChar;

                if (!fullPath.StartsWith(rootDir, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Refused scriptPath outside scratchpad folder ({rootDir}).";
                    return false;
                }

                if (!File.Exists(fullPath))
                {
                    error = $"Scratchpad script not found: {fullPath}";
                    return false;
                }

                string content = File.ReadAllText(fullPath, Encoding.UTF8);
                if (patches != null && patches.Count > 0)
                {
                    for (int i = 0; i < patches.Count; i++)
                    {
                        ScriptPatchOp p = patches[i];
                        if (p == null || string.IsNullOrEmpty(p.OldText))
                        {
                            error = $"Patch #{i + 1} has empty oldText.";
                            return false;
                        }

                        int idx = content.IndexOf(p.OldText, StringComparison.Ordinal);
                        if (idx < 0)
                        {
                            // Retry with LF-normalized line endings in case the model emitted \n against \r\n
                            string normContent = content.Replace("\r\n", "\n");
                            string normOld = p.OldText.Replace("\r\n", "\n");
                            int normIdx = normContent.IndexOf(normOld, StringComparison.Ordinal);
                            if (normIdx < 0)
                            {
                                string snippet = p.OldText.Length > 100 ? p.OldText.Substring(0, 100) + "..." : p.OldText;
                                error = $"Patch #{i + 1} oldText not found in {Path.GetFileName(fullPath)}: '{snippet}'. Provide exact oldText or supply full code.";
                                return false;
                            }
                            string normNew = (p.NewText ?? string.Empty).Replace("\r\n", "\n");
                            content = normContent.Substring(0, normIdx) + normNew + normContent.Substring(normIdx + normOld.Length);
                        }
                        else
                        {
                            content = content.Substring(0, idx) + (p.NewText ?? string.Empty) + content.Substring(idx + p.OldText.Length);
                        }
                    }

                    File.WriteAllText(fullPath, content, Utf8NoBom);
                }

                updatedCode = content;
                return true;
            }
            catch (Exception ex)
            {
                error = "Failed to read/patch scratchpad script: " + ex.Message;
                return false;
            }
        }
    }
}
