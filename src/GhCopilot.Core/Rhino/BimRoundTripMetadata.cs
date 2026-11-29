using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace GhCopilot.Core.Rhino
{
    public sealed class BimSyncRecord
    {
        public string SyncId { get; set; } = string.Empty;
        public string RhinoObjectId { get; set; } = string.Empty;
        public string RevitElementId { get; set; } = string.Empty;
        public string RevitUniqueId { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public string Level { get; set; } = string.Empty;
        public string Family { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public string ConstraintNotes { get; set; } = string.Empty;
        public string StoredGeometryHash { get; set; } = string.Empty;
        public string CurrentGeometryHash { get; set; } = string.Empty;
        public bool IsSolid { get; set; }
        public bool IsValid { get; set; } = true;
        public int FaceCount { get; set; }
    }

    public sealed class BimSyncDiff
    {
        public List<BimSyncRecord> Added { get; set; } = new List<BimSyncRecord>();
        public List<BimSyncRecord> Modified { get; set; } = new List<BimSyncRecord>();
        public List<BimSyncRecord> Deleted { get; set; } = new List<BimSyncRecord>();
        public List<BimSyncRecord> Unchanged { get; set; } = new List<BimSyncRecord>();
        public List<string> ConstraintWarnings { get; set; } = new List<string>();
    }

    /// <summary>
    /// Constraint-aware round-trip BIM identity & drift contract shared between Mantis (Rhino) and Archie (Revit).
    /// Enables selective round-trip syncing so unchanged Revit families, levels, and schedules stay intact.
    /// </summary>
    public static class BimRoundTripMetadata
    {
        public const string KeySyncId = "BIM_SyncId";
        public const string KeyRevitElementId = "BIM_RevitElementId";
        public const string KeyRevitUniqueId = "BIM_RevitUniqueId";
        public const string KeyCategory = "BIM_Category";
        public const string KeyLevel = "BIM_Level";
        public const string KeyFamily = "BIM_Family";
        public const string KeyType = "BIM_Type";
        public const string KeyConstraintNotes = "BIM_ConstraintNotes";
        public const string KeyGeometryHash = "BIM_GeometryHash";

        public static string ComputeGeometryFingerprint(
            double minX, double minY, double minZ,
            double maxX, double maxY, double maxZ,
            int faceCount,
            bool isSolid)
        {
            string canonical = string.Format(
                CultureInfo.InvariantCulture,
                "{0:F3}|{1:F3}|{2:F3}|{3:F3}|{4:F3}|{5:F3}|{6}|{7}",
                Math.Round(minX, 3),
                Math.Round(minY, 3),
                Math.Round(minZ, 3),
                Math.Round(maxX, 3),
                Math.Round(maxY, 3),
                Math.Round(maxZ, 3),
                faceCount,
                isSolid ? "S" : "O");

            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8 && i < bytes.Length; i++)
                {
                    sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
                }
                return sb.ToString();
            }
        }

        public static BimSyncDiff DiffSyncManifests(
            IReadOnlyList<BimSyncRecord>? baseline,
            IReadOnlyList<BimSyncRecord>? current)
        {
            var diff = new BimSyncDiff();
            var baseMap = new Dictionary<string, BimSyncRecord>(StringComparer.OrdinalIgnoreCase);
            if (baseline != null)
            {
                foreach (BimSyncRecord rec in baseline)
                {
                    if (rec != null && !string.IsNullOrWhiteSpace(rec.SyncId))
                    {
                        baseMap[rec.SyncId.Trim()] = rec;
                    }
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (current != null)
            {
                foreach (BimSyncRecord rec in current)
                {
                    if (rec == null) continue;
                    string key = (rec.SyncId ?? string.Empty).Trim();

                    ValidateRecordConstraints(rec, diff.ConstraintWarnings);

                    if (string.IsNullOrEmpty(key) || !baseMap.TryGetValue(key, out BimSyncRecord? prev))
                    {
                        diff.Added.Add(rec);
                        if (!string.IsNullOrEmpty(key)) seen.Add(key);
                        continue;
                    }

                    seen.Add(key);
                    string curHash = !string.IsNullOrWhiteSpace(rec.CurrentGeometryHash) ? rec.CurrentGeometryHash : rec.StoredGeometryHash;
                    string prevHash = !string.IsNullOrWhiteSpace(prev.CurrentGeometryHash) ? prev.CurrentGeometryHash : prev.StoredGeometryHash;

                    bool changed =
                        !string.Equals(curHash, prevHash, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(rec.Category ?? string.Empty, prev.Category ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(rec.Level ?? string.Empty, prev.Level ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(rec.Family ?? string.Empty, prev.Family ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(rec.TypeName ?? string.Empty, prev.TypeName ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                    if (changed)
                    {
                        diff.Modified.Add(rec);
                    }
                    else
                    {
                        diff.Unchanged.Add(rec);
                    }
                }
            }

            foreach (var kv in baseMap)
            {
                if (!seen.Contains(kv.Key))
                {
                    diff.Deleted.Add(kv.Value);
                }
            }

            return diff;
        }

        private static void ValidateRecordConstraints(BimSyncRecord rec, List<string> warnings)
        {
            string label = !string.IsNullOrWhiteSpace(rec.SyncId)
                ? rec.SyncId
                : (!string.IsNullOrWhiteSpace(rec.RhinoObjectId) ? rec.RhinoObjectId : "(unnamed)");

            if (!rec.IsValid)
            {
                warnings.Add($"[{label}] Invalid Rhino geometry detected — heal before Revit sync.");
            }
            if (!rec.IsSolid)
            {
                warnings.Add($"[{label}] Open Brep/Mesh detected — cap planar holes so Revit receives a clean solid.");
            }
            if (string.IsNullOrWhiteSpace(rec.Category))
            {
                warnings.Add($"[{label}] Missing BIM_Category UserText (defaults to Generic Models in Revit).");
            }
            if (string.IsNullOrWhiteSpace(rec.Level))
            {
                warnings.Add($"[{label}] Missing BIM_Level UserText (schedule/level binding may drift).");
            }
        }
    }
}
