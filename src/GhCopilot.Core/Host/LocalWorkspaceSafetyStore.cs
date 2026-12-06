#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace GhCopilot.Core.Host
{
    /// <summary>
    /// Shared path confinement, rolling backup management, and local file authoring helpers
    /// used across Revit (Archie), Rhino, and Grasshopper (Mantis) in both net48 and net8.0.
    /// </summary>
    public static class LocalWorkspaceSafetyStore
    {
        private static readonly object GrantLock = new object();
        private static readonly HashSet<string> SessionApprovedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static void GrantTemporaryPathAccess(string? pathOrDirectory)
        {
            if (string.IsNullOrWhiteSpace(pathOrDirectory)) return;
            string full = Path.GetFullPath(pathOrDirectory!.Trim().Trim('"'));
            string dir = Path.HasExtension(full) ? (Path.GetDirectoryName(full) ?? full) : full;
            if (IsProtectedSystemDirectory(full) || IsProtectedSystemDirectory(dir))
            {
                throw new InvalidOperationException($"Refusing to grant access inside protected system directory '{dir}'.");
            }
            lock (GrantLock)
            {
                SessionApprovedRoots.Add(dir);
            }
        }

        private static bool IsProtectedSystemDirectory(string fullPath)
        {
            string[] blockedRoots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
            };
            foreach (string blocked in blockedRoots)
            {
                if (!string.IsNullOrWhiteSpace(blocked) && IsUnderRoot(fullPath, blocked))
                    return true;
            }
            return false;
        }

        public static string BackupsRootDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BIMCommandCenter",
            "backups");

        public static string ExportsRootDir => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BIMCommandCenter",
            "exports");

        public static string GetBackupsDir(string? hostSubfolder = null)
        {
            string dir = string.IsNullOrWhiteSpace(hostSubfolder)
                ? BackupsRootDir
                : Path.Combine(BackupsRootDir, SanitizeSegment(hostSubfolder!, "general"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static string GetExportsDir(string? categorySubfolder = null)
        {
            string dir = string.IsNullOrWhiteSpace(categorySubfolder)
                ? ExportsRootDir
                : Path.Combine(ExportsRootDir, SanitizeSegment(categorySubfolder!, "files"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>
        /// Resolves a user-provided or default output path safely under ExportsRootDir, UserProfile,
        /// LocalAppData, AppData, Temp, or extraAllowedRoot. Never overwrites existing files unless overwrite=true.
        /// </summary>
        public static string ResolveSafeOutputPath(
            string? requestedPath,
            string defaultSubfolder,
            string requiredExtension,
            string defaultBaseName,
            bool overwrite = false,
            string? extraAllowedRoot = null)
        {
            string reqExt = NormalizeExtension(requiredExtension);
            string baseFallback = SanitizeFileNameStem(defaultBaseName, "Output");
            string defaultDir = GetExportsDir(defaultSubfolder);

            string candidate;
            if (string.IsNullOrWhiteSpace(requestedPath))
            {
                candidate = Path.Combine(defaultDir, baseFallback + reqExt);
            }
            else
            {
                string raw = requestedPath!.Trim().Trim('"');
                if (!Path.IsPathRooted(raw))
                {
                    // Confine relative filenames inside the designated exports subfolder
                    string cleanRel = SanitizeFileNameStem(Path.GetFileNameWithoutExtension(raw), baseFallback);
                    string ext = ResolveAllowedExtension(Path.GetExtension(raw), reqExt);
                    candidate = Path.Combine(defaultDir, cleanRel + ext);
                }
                else
                {
                    candidate = Path.GetFullPath(raw);
                    string ext = ResolveAllowedExtension(Path.GetExtension(candidate), reqExt);
                    string dir = Path.GetDirectoryName(candidate) ?? defaultDir;
                    string stem = SanitizeFileNameStem(Path.GetFileNameWithoutExtension(candidate), baseFallback);
                    candidate = Path.Combine(dir, stem + ext);
                    ValidateAllowedAbsolutePath(candidate, extraAllowedRoot);
                }
            }

            string parent = Path.GetDirectoryName(candidate) ?? defaultDir;
            Directory.CreateDirectory(parent);

            if (!overwrite && File.Exists(candidate))
            {
                string stem = Path.GetFileNameWithoutExtension(candidate);
                string ext = Path.GetExtension(candidate);
                for (int v = 2; v <= 999; v++)
                {
                    string next = Path.Combine(parent, $"{stem}_v{v}{ext}");
                    if (!File.Exists(next))
                    {
                        candidate = next;
                        break;
                    }
                }
            }

            return candidate;
        }

        public static string BuildBackupPath(string hostSubfolder, string? documentTitle, string extension)
        {
            string dir = GetBackupsDir(hostSubfolder);
            string stem = SanitizeFileNameStem(Path.GetFileNameWithoutExtension(documentTitle ?? string.Empty), hostSubfolder);
            string ext = NormalizeExtension(extension);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            return Path.Combine(dir, $"{stem}_{stamp}{ext}");
        }

        public static string? CreateFileCopyBackup(
            string? sourceFilePath,
            string hostSubfolder,
            string? fallbackTitle,
            int maxRetained = 15,
            long maxFileBytes = 150L * 1024L * 1024L)
        {
            if (string.IsNullOrWhiteSpace(sourceFilePath))
                return null;

            try
            {
                string fullSrc = Path.GetFullPath(sourceFilePath!.Trim());
                if (!File.Exists(fullSrc))
                    return null;

                // Skip copying huge multi-hundred-MB models (native Undo / TransactionGroup still guards every edit).
                if (maxFileBytes > 0 && new FileInfo(fullSrc).Length > maxFileBytes)
                    return null;

                string ext = Path.GetExtension(fullSrc);
                if (string.IsNullOrWhiteSpace(ext)) ext = ".bak";
                string dst = BuildBackupPath(hostSubfolder, Path.GetFileNameWithoutExtension(fullSrc) ?? fallbackTitle, ext);
                File.Copy(fullSrc, dst, overwrite: true);
                PruneOldBackups(Path.GetDirectoryName(dst) ?? GetBackupsDir(hostSubfolder), maxRetained);
                return dst;
            }
            catch
            {
                return null;
            }
        }

        public static void PruneOldBackups(string folder, int maxRetained = 15)
        {
            if (maxRetained < 1 || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return;

            try
            {
                var files = new DirectoryInfo(folder)
                    .GetFiles()
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToList();

                for (int i = maxRetained; i < files.Count; i++)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
            catch { }
        }

        public static string SavePythonScript(
            string code,
            string? requestedPath,
            string hostTag,
            string? description = null,
            bool overwrite = false,
            string? extraAllowedRoot = null)
        {
            if (string.IsNullOrWhiteSpace(code))
                throw new ArgumentException("Python script code must not be empty.", nameof(code));

            string resolved = ResolveSafeOutputPath(
                requestedPath,
                "scripts",
                ".py",
                $"{SanitizeSegment(hostTag, "script")}_{DateTime.Now:yyyyMMdd_HHmmss}",
                overwrite,
                extraAllowedRoot);

            string trimmed = code.TrimStart('\uFEFF');
            var sb = new StringBuilder();
            if (!trimmed.StartsWith("#!", StringComparison.Ordinal) &&
                !trimmed.StartsWith("# -*-", StringComparison.Ordinal) &&
                !trimmed.StartsWith("# Generated by ", StringComparison.Ordinal))
            {
                sb.AppendLine("# -*- coding: utf-8 -*-");
                sb.AppendLine($"# Generated by BIM Command Center ({hostTag}) at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                if (!string.IsNullOrWhiteSpace(description))
                    sb.AppendLine($"# Purpose: {description!.Replace("\r", " ").Replace("\n", " ").Trim()}");
                sb.AppendLine();
            }
            sb.Append(trimmed);

            File.WriteAllText(resolved, sb.ToString(), new UTF8Encoding(false));
            return resolved;
        }

        private static string ResolveAllowedExtension(string? givenExt, string requiredExt)
        {
            if (string.IsNullOrWhiteSpace(givenExt)) return requiredExt;
            string normGiven = NormalizeExtension(givenExt!);
            if (string.Equals(normGiven, requiredExt, StringComparison.OrdinalIgnoreCase))
                return normGiven;

            // Allow .ghx alongside .gh
            if (string.Equals(requiredExt, ".gh", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(normGiven, ".ghx", StringComparison.OrdinalIgnoreCase))
                return ".ghx";

            return requiredExt;
        }

        private static string NormalizeExtension(string ext)
        {
            string e = (ext ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(e)) return ".dat";
            return e.StartsWith(".", StringComparison.Ordinal) ? e : "." + e;
        }

        private static string SanitizeSegment(string raw, string fallback)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char ch in raw.Trim())
            {
                if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-') sb.Append(ch);
                else if (ch == ' ') sb.Append('_');
            }
            string clean = sb.ToString().Trim('_', '-');
            return string.IsNullOrWhiteSpace(clean) ? fallback : clean;
        }

        private static string SanitizeFileNameStem(string? raw, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw!.Length);
            foreach (char ch in raw.Trim())
            {
                sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
            }
            string clean = sb.ToString().Trim(' ', '.');
            return string.IsNullOrWhiteSpace(clean) ? fallback : clean;
        }

        private static void ValidateAllowedAbsolutePath(string fullPath, string? extraAllowedRoot)
        {
            if (IsProtectedSystemDirectory(fullPath))
            {
                throw new InvalidOperationException($"Refusing to write inside protected system directory for '{fullPath}'.");
            }

            var allowedRoots = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Path.GetTempPath(),
                ExportsRootDir,
                BackupsRootDir
            };

            if (!string.IsNullOrWhiteSpace(extraAllowedRoot))
                allowedRoots.Add(extraAllowedRoot!);

            lock (GrantLock)
            {
                allowedRoots.AddRange(SessionApprovedRoots);
            }

            foreach (string root in allowedRoots)
            {
                if (!string.IsNullOrWhiteSpace(root) && IsUnderRoot(fullPath, root))
                    return;
            }

            throw new UnauthorizedAccessException(
                $"PERMISSION_REQUIRED|{fullPath}|Output path '{fullPath}' is outside user/workspace directories. Grant temporary permission or save under '{ExportsRootDir}'.");
        }

        private static bool IsUnderRoot(string candidatePath, string rootPath)
        {
            string normRoot = Path.GetFullPath(rootPath.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normCandidate = Path.GetFullPath(candidatePath.Trim());
            if (string.Equals(normCandidate, normRoot, StringComparison.OrdinalIgnoreCase))
                return true;
            return normCandidate.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
    }
}
