using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GhCopilot.Core.Rhino
{
    public sealed class BimLayerAssignment
    {
        [JsonPropertyName("layerPath")]
        public string LayerPath { get; set; } = "BIM::A-GENM";

        [JsonPropertyName("bimCategory")]
        public string BimCategory { get; set; } = "Generic Models";

        [JsonPropertyName("colorRgb")]
        public int[] ColorRgb { get; set; } = new[] { 107, 114, 128 };

        [JsonPropertyName("matchedRule")]
        public bool MatchedRule { get; set; }
    }

    public sealed class FirmLayerRule
    {
        [JsonPropertyName("keywords")]
        public List<string> Keywords { get; set; } = new List<string>();

        [JsonPropertyName("layerPath")]
        public string LayerPath { get; set; } = string.Empty;

        [JsonPropertyName("bimCategory")]
        public string BimCategory { get; set; } = string.Empty;

        [JsonPropertyName("colorRgb")]
        public int[] ColorRgb { get; set; } = new[] { 107, 114, 128 };
    }

    /// <summary>
    /// Resolves discipline-standard hierarchical Rhino layers (e.g. BIM::S-BEAM) and
    /// Revit BIM_Category metadata for Rhino.Inside.Revit handoff.
    /// </summary>
    public static class BimAutoLayerRouter
    {
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly List<FirmLayerRule> DefaultRules = new List<FirmLayerRule>
        {
            new FirmLayerRule { Keywords = new List<string> { "structural framing", "beam", "girder", "truss", "joist", "purlin", "framing", "steel frame" }, LayerPath = "BIM::S-BEAM", BimCategory = "Structural Framing", ColorRgb = new[] { 220, 38, 38 } },
            new FirmLayerRule { Keywords = new List<string> { "structural column", "column", "pillar", "pier", "post", "stanchion" }, LayerPath = "BIM::S-COLS", BimCategory = "Structural Columns", ColorRgb = new[] { 185, 28, 28 } },
            new FirmLayerRule { Keywords = new List<string> { "curtain", "facade", "mullion", "glazing", "louver", "fin", "cladding", "panel" }, LayerPath = "BIM::A-GLAZ", BimCategory = "Curtain Panels", ColorRgb = new[] { 2, 132, 199 } },
            new FirmLayerRule { Keywords = new List<string> { "wall", "partition", "shear", "core wall", "parapet" }, LayerPath = "BIM::A-WALL", BimCategory = "Walls", ColorRgb = new[] { 100, 116, 139 } },
            new FirmLayerRule { Keywords = new List<string> { "floor", "slab", "deck", "plate", "plinth" }, LayerPath = "BIM::A-FLOR", BimCategory = "Floors", ColorRgb = new[] { 148, 163, 184 } },
            new FirmLayerRule { Keywords = new List<string> { "roof", "canopy", "pergola", "skylight", "pavilion" }, LayerPath = "BIM::A-ROOF", BimCategory = "Roofs", ColorRgb = new[] { 13, 148, 136 } },
            new FirmLayerRule { Keywords = new List<string> { "stair", "tread", "riser", "railing", "balustrade", "ramp", "handrail" }, LayerPath = "BIM::A-STRS", BimCategory = "Stairs", ColorRgb = new[] { 217, 119, 6 } },
            new FirmLayerRule { Keywords = new List<string> { "door", "gate", "portal" }, LayerPath = "BIM::A-DOOR", BimCategory = "Doors", ColorRgb = new[] { 161, 98, 7 } },
            new FirmLayerRule { Keywords = new List<string> { "window", "fenestration", "aperture" }, LayerPath = "BIM::A-WIND", BimCategory = "Windows", ColorRgb = new[] { 56, 189, 248 } },
            new FirmLayerRule { Keywords = new List<string> { "site", "terrain", "topo", "mass", "envelope", "setback", "context" }, LayerPath = "BIM::A-MASS", BimCategory = "Mass", ColorRgb = new[] { 16, 185, 129 } },
            new FirmLayerRule { Keywords = new List<string> { "duct", "pipe", "conduit", "mep", "hvac", "mechanical", "plumbing" }, LayerPath = "BIM::M-MEP", BimCategory = "MEP", ColorRgb = new[] { 124, 58, 237 } }
        };

        public static string DefaultOverridePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BIMCommandCenter",
            "layer_standards.json");

        public static BimLayerAssignment Resolve(
            string? explicitCategory,
            string? objectName,
            string? layerHint,
            string? promptHint,
            string? overrideConfigPath = null)
        {
            var customRules = LoadCustomRules(overrideConfigPath);
            string combined = string.Join(" ",
                explicitCategory ?? string.Empty,
                objectName ?? string.Empty,
                layerHint ?? string.Empty,
                promptHint ?? string.Empty).Trim();

            foreach (var rule in customRules.Concat(DefaultRules))
            {
                if (rule.Keywords == null || rule.Keywords.Count == 0) continue;
                foreach (string kw in rule.Keywords)
                {
                    if (string.IsNullOrWhiteSpace(kw)) continue;
                    if (combined.IndexOf(kw.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return new BimLayerAssignment
                        {
                            LayerPath = string.IsNullOrWhiteSpace(rule.LayerPath) ? "BIM::A-GENM" : rule.LayerPath.Trim(),
                            BimCategory = string.IsNullOrWhiteSpace(rule.BimCategory) ? "Generic Models" : rule.BimCategory.Trim(),
                            ColorRgb = NormalizeRgb(rule.ColorRgb),
                            MatchedRule = true
                        };
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(explicitCategory))
            {
                string cleanCat = explicitCategory!.Trim();
                string code = new string(cleanCat.Where(char.IsLetterOrDigit).Take(4).ToArray()).ToUpperInvariant();
                if (string.IsNullOrEmpty(code)) code = "GENM";
                return new BimLayerAssignment
                {
                    LayerPath = "BIM::A-" + code,
                    BimCategory = cleanCat,
                    ColorRgb = new[] { 107, 114, 128 },
                    MatchedRule = true
                };
            }

            return new BimLayerAssignment
            {
                LayerPath = !string.IsNullOrWhiteSpace(layerHint) ? layerHint!.Trim() : "BIM::A-GENM",
                BimCategory = "Generic Models",
                ColorRgb = new[] { 107, 114, 128 },
                MatchedRule = false
            };
        }

        private static List<FirmLayerRule> LoadCustomRules(string? overrideConfigPath)
        {
            string path = string.IsNullOrWhiteSpace(overrideConfigPath) ? DefaultOverridePath : overrideConfigPath!;
            try
            {
                if (!File.Exists(path)) return new List<FirmLayerRule>();
                string raw = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(raw)) return new List<FirmLayerRule>();
                var parsed = JsonSerializer.Deserialize<List<FirmLayerRule>>(raw, JsonOpts);
                return parsed ?? new List<FirmLayerRule>();
            }
            catch
            {
                return new List<FirmLayerRule>();
            }
        }

        private static int[] NormalizeRgb(int[]? rgb)
        {
            if (rgb == null || rgb.Length < 3) return new[] { 107, 114, 128 };
            return new[]
            {
                Math.Max(0, Math.Min(255, rgb[0])),
                Math.Max(0, Math.Min(255, rgb[1])),
                Math.Max(0, Math.Min(255, rgb[2]))
            };
        }
    }
}
