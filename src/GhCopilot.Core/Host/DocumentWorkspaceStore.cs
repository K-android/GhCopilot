using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GhCopilot.Core.Host
{
    public sealed class DocumentWorkspaceInfo
    {
        [JsonPropertyName("workspaceId")]
        public string WorkspaceId { get; set; } = string.Empty;

        [JsonPropertyName("hostApp")]
        public string HostApp { get; set; } = "rhino";

        [JsonPropertyName("documentName")]
        public string DocumentName { get; set; } = string.Empty;

        [JsonPropertyName("documentPath")]
        public string DocumentPath { get; set; } = string.Empty;

        [JsonPropertyName("rootDirectory")]
        public string RootDirectory { get; set; } = string.Empty;

        [JsonPropertyName("capturesDir")]
        public string CapturesDir { get; set; } = string.Empty;

        [JsonPropertyName("scriptsDir")]
        public string ScriptsDir { get; set; } = string.Empty;

        [JsonPropertyName("imageSpecsDir")]
        public string ImageSpecsDir { get; set; } = string.Empty;

        [JsonPropertyName("mirrorsDir")]
        public string MirrorsDir { get; set; } = string.Empty;

        [JsonPropertyName("lastOpenedUtc")]
        public string LastOpenedUtc { get; set; } = string.Empty;
    }

    /// <summary>
    /// Isolates per-document captures, scripts, image blockout specs, and read-only mirrors
    /// under %LOCALAPPDATA%\BIMCommandCenter\workspaces\&lt;host&gt;-&lt;slug&gt;-&lt;hash&gt;\.
    /// </summary>
    public static class DocumentWorkspaceStore
    {
        private static readonly HashSet<string> AllowedSubfolders = new HashSet<string>(
            new[] { "captures", "scripts", "image-specs", "mirrors" },
            StringComparer.OrdinalIgnoreCase);

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public static string DefaultRoot
        {
            get
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(localAppData, "BIMCommandCenter", "workspaces");
            }
        }

        public static DocumentWorkspaceInfo ResolveWorkspace(
            string hostApp,
            string? documentName,
            string? documentPath = null,
            string? rootOverride = null)
        {
            string host = string.IsNullOrWhiteSpace(hostApp) ? "rhino" : hostApp.Trim().ToLowerInvariant();
            string cleanPath = (documentPath ?? string.Empty).Trim();
            string rawName = !string.IsNullOrWhiteSpace(documentName)
                ? documentName!.Trim()
                : (!string.IsNullOrWhiteSpace(cleanPath) ? Path.GetFileNameWithoutExtension(cleanPath) : "untitled");

            string safeSlug = SanitizeSlug(Path.GetFileNameWithoutExtension(rawName));
            if (string.IsNullOrEmpty(safeSlug)) safeSlug = "untitled";

            string identitySource = !string.IsNullOrWhiteSpace(cleanPath)
                ? cleanPath.ToLowerInvariant()
                : (host + ":" + safeSlug);
            string shortHash = ComputeShortHash(identitySource);
            string workspaceId = $"{host}-{safeSlug}-{shortHash}";

            string baseRoot = string.IsNullOrWhiteSpace(rootOverride) ? DefaultRoot : rootOverride!.Trim();
            string wsRoot = Path.Combine(baseRoot, workspaceId);
            string capturesDir = Path.Combine(wsRoot, "captures");
            string scriptsDir = Path.Combine(wsRoot, "scripts");
            string imageSpecsDir = Path.Combine(wsRoot, "image-specs");
            string mirrorsDir = Path.Combine(wsRoot, "mirrors");

            Directory.CreateDirectory(wsRoot);
            Directory.CreateDirectory(capturesDir);
            Directory.CreateDirectory(scriptsDir);
            Directory.CreateDirectory(imageSpecsDir);
            Directory.CreateDirectory(mirrorsDir);

            var info = new DocumentWorkspaceInfo
            {
                WorkspaceId = workspaceId,
                HostApp = host,
                DocumentName = rawName,
                DocumentPath = cleanPath,
                RootDirectory = wsRoot,
                CapturesDir = capturesDir,
                ScriptsDir = scriptsDir,
                ImageSpecsDir = imageSpecsDir,
                MirrorsDir = mirrorsDir,
                LastOpenedUtc = DateTime.UtcNow.ToString("o")
            };

            try
            {
                string manifestPath = Path.Combine(wsRoot, "workspace.json");
                File.WriteAllText(manifestPath, JsonSerializer.Serialize(info, JsonOptions), Encoding.UTF8);
            }
            catch
            {
                // Best-effort workspace metadata persistence
            }

            return info;
        }

        public static string SaveTextArtifact(DocumentWorkspaceInfo workspace, string subfolder, string fileName, string content)
        {
            string fullPath = ResolveSafeArtifactPath(workspace, subfolder, fileName);
            File.WriteAllText(fullPath, content ?? string.Empty, Encoding.UTF8);
            return fullPath;
        }

        public static string SaveBinaryArtifact(DocumentWorkspaceInfo workspace, string subfolder, string fileName, byte[] bytes)
        {
            string fullPath = ResolveSafeArtifactPath(workspace, subfolder, fileName);
            File.WriteAllBytes(fullPath, bytes ?? Array.Empty<byte>());
            return fullPath;
        }

        private static string ResolveSafeArtifactPath(DocumentWorkspaceInfo workspace, string subfolder, string fileName)
        {
            if (workspace == null || string.IsNullOrWhiteSpace(workspace.RootDirectory))
                throw new ArgumentNullException(nameof(workspace));

            string folderNorm = (subfolder ?? string.Empty).Trim().ToLowerInvariant();
            if (!AllowedSubfolders.Contains(folderNorm))
                throw new ArgumentException($"Unsupported workspace subfolder '{subfolder}'.", nameof(subfolder));

            string rawFile = (fileName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(rawFile) ||
                rawFile.IndexOf("..", StringComparison.Ordinal) >= 0 ||
                rawFile.IndexOf('/') >= 0 ||
                rawFile.IndexOf('\\') >= 0 ||
                Path.IsPathRooted(rawFile))
            {
                throw new ArgumentException($"Unsafe artifact filename '{fileName}'.", nameof(fileName));
            }

            string invalidChars = new string(Path.GetInvalidFileNameChars());
            string safeFile = new string(rawFile.Select(ch => invalidChars.IndexOf(ch) >= 0 ? '_' : ch).ToArray());
            if (string.IsNullOrWhiteSpace(safeFile))
                throw new ArgumentException($"Invalid artifact filename '{fileName}'.", nameof(fileName));

            string targetDir = Path.Combine(workspace.RootDirectory, folderNorm);
            Directory.CreateDirectory(targetDir);

            string fullDir = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(Path.Combine(targetDir, safeFile));
            if (!fullPath.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Resolved path escaped workspace directory.");

            return fullPath;
        }

        private static string SanitizeSlug(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "untitled";
            var sb = new StringBuilder(raw.Length);
            bool lastDash = false;
            foreach (char ch in raw.Trim().ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(ch);
                    lastDash = false;
                }
                else if (!lastDash && sb.Length > 0)
                {
                    sb.Append('-');
                    lastDash = true;
                }
                if (sb.Length >= 40) break;
            }
            return sb.ToString().Trim('-');
        }

        private static string ComputeShortHash(string input)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? string.Empty));
                var sb = new StringBuilder(8);
                for (int i = 0; i < 4; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
