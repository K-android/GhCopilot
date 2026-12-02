using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GhCopilot.Core.Rhino
{
    public sealed class LiveScriptParam
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = "number"; // "number" | "int" | "bool" | "string"

        [JsonPropertyName("min")]
        public double Min { get; set; }

        [JsonPropertyName("max")]
        public double Max { get; set; } = 100.0;

        [JsonPropertyName("step")]
        public double Step { get; set; } = 1.0;

        [JsonPropertyName("numericValue")]
        public double? NumericValue { get; set; }

        [JsonPropertyName("boolValue")]
        public bool? BoolValue { get; set; }

        [JsonPropertyName("stringValue")]
        public string? StringValue { get; set; }

        [JsonPropertyName("unit")]
        public string Unit { get; set; } = string.Empty;
    }

    public sealed class LiveScriptModifier
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = "offset"; // "offset" | "twist" | "taper" | "move" | "rotate" | "scale" | "array_linear"

        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("value")]
        public double Value { get; set; }

        [JsonPropertyName("secondaryValue")]
        public double? SecondaryValue { get; set; }

        [JsonPropertyName("axis")]
        public string Axis { get; set; } = "Z";
    }

    public sealed class LiveScriptDefinition
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("category")]
        public string Category { get; set; } = string.Empty;

        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;

        [JsonPropertyName("params")]
        public List<LiveScriptParam> Params { get; set; } = new List<LiveScriptParam>();

        [JsonPropertyName("modifiers")]
        public List<LiveScriptModifier> Modifiers { get; set; } = new List<LiveScriptModifier>();

        [JsonPropertyName("paused")]
        public bool Paused { get; set; }

        [JsonPropertyName("createdAtUtc")]
        public string CreatedAtUtc { get; set; } = string.Empty;

        [JsonPropertyName("updatedAtUtc")]
        public string UpdatedAtUtc { get; set; } = string.Empty;

        [JsonPropertyName("objectCount")]
        public int ObjectCount { get; set; }
    }

    /// <summary>
    /// Encodes, clamps, and generates executable RhinoCommon Python / company-library exports
    /// for parametric .3dm Live Scripts stored in Rhino DocumentStrings &amp; Object UserText.
    /// </summary>
    public static class LiveScriptCodec
    {
        public const string DocKeyPrefix = "BIMCC_LiveScript_";
        public const string ObjIdKey = "BIMCC_LiveScriptId";
        public const string ObjTitleKey = "BIMCC_LiveScriptTitle";

        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };

        public static string MakeSafeId(string? titleOrId)
        {
            string raw = string.IsNullOrWhiteSpace(titleOrId) ? "live_script" : titleOrId!.Trim().ToLowerInvariant();
            string cleaned = Regex.Replace(raw, @"[^a-z0-9_]+", "_").Trim('_');
            if (string.IsNullOrEmpty(cleaned)) cleaned = "live_script";
            if (char.IsDigit(cleaned[0])) cleaned = "ls_" + cleaned;
            return cleaned.Length > 48 ? cleaned.Substring(0, 48).TrimEnd('_') : cleaned;
        }

        public static string Serialize(LiveScriptDefinition def)
        {
            if (def is null) throw new ArgumentNullException(nameof(def));
            if (string.IsNullOrWhiteSpace(def.Id)) def.Id = MakeSafeId(def.Title);
            if (string.IsNullOrWhiteSpace(def.CreatedAtUtc)) def.CreatedAtUtc = DateTime.UtcNow.ToString("o");
            def.UpdatedAtUtc = DateTime.UtcNow.ToString("o");
            return JsonSerializer.Serialize(def, JsonOpts);
        }

        public static bool TryDeserialize(string? json, out LiveScriptDefinition? def)
        {
            def = null;
            if (string.IsNullOrWhiteSpace(json)) return false;
            try
            {
                def = JsonSerializer.Deserialize<LiveScriptDefinition>(json!, JsonOpts);
                if (def is null) return false;
                if (string.IsNullOrWhiteSpace(def.Id)) def.Id = MakeSafeId(def.Title);
                if (def.Params is null) def.Params = new List<LiveScriptParam>();
                if (def.Modifiers is null) def.Modifiers = new List<LiveScriptModifier>();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void ApplyModifierUpdates(
            LiveScriptDefinition def,
            List<LiveScriptModifier>? modifiers,
            bool? paused = null)
        {
            if (def is null) return;
            if (paused.HasValue)
            {
                def.Paused = paused.Value;
            }
            if (modifiers is null) return;

            var normalized = new List<LiveScriptModifier>();
            int idx = 1;
            foreach (LiveScriptModifier m in modifiers)
            {
                if (m is null) continue;
                string kind = (m.Type ?? "offset").Trim().ToLowerInvariant();
                if (kind != "offset" && kind != "twist" && kind != "taper" &&
                    kind != "move" && kind != "rotate" && kind != "scale" && kind != "array_linear")
                {
                    kind = "offset";
                }
                string ax = (m.Axis ?? "Z").Trim().ToUpperInvariant();
                if (ax != "X" && ax != "Y" && ax != "Z") ax = "Z";

                normalized.Add(new LiveScriptModifier
                {
                    Id = string.IsNullOrWhiteSpace(m.Id) ? $"mod_{idx}" : m.Id.Trim(),
                    Type = kind,
                    Label = string.IsNullOrWhiteSpace(m.Label) ? kind : m.Label.Trim(),
                    Enabled = m.Enabled,
                    Value = m.Value,
                    SecondaryValue = m.SecondaryValue,
                    Axis = ax
                });
                idx++;
            }
            def.Modifiers = normalized;
        }

        public static void ApplyParamUpdates(LiveScriptDefinition def, IDictionary<string, JsonElement>? updates)
        {
            if (def?.Params == null || updates == null || updates.Count == 0) return;

            foreach (var p in def.Params)
            {
                if (string.IsNullOrWhiteSpace(p.Name)) continue;
                JsonElement valEl = default;
                bool found = false;
                foreach (var kv in updates)
                {
                    if (string.Equals(kv.Key, p.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        valEl = kv.Value;
                        found = true;
                        break;
                    }
                }
                if (!found) continue;

                string kind = (p.Type ?? "number").Trim().ToLowerInvariant();
                if (kind == "bool" || kind == "boolean")
                {
                    if (valEl.ValueKind == JsonValueKind.True) p.BoolValue = true;
                    else if (valEl.ValueKind == JsonValueKind.False) p.BoolValue = false;
                    else if (valEl.ValueKind == JsonValueKind.String && bool.TryParse(valEl.GetString(), out bool parsedB))
                        p.BoolValue = parsedB;
                    else if (valEl.ValueKind == JsonValueKind.Number && valEl.TryGetDouble(out double numB))
                        p.BoolValue = Math.Abs(numB) > 1e-9;
                }
                else if (kind == "string" || kind == "text")
                {
                    p.StringValue = valEl.ValueKind == JsonValueKind.String
                        ? (valEl.GetString() ?? string.Empty)
                        : valEl.ToString();
                }
                else
                {
                    double num = 0.0;
                    bool parsed = false;
                    if (valEl.ValueKind == JsonValueKind.Number && valEl.TryGetDouble(out num))
                        parsed = true;
                    else if (valEl.ValueKind == JsonValueKind.String &&
                             double.TryParse(valEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out num))
                        parsed = true;

                    if (parsed)
                    {
                        if (p.Max > p.Min)
                        {
                            num = Math.Max(p.Min, Math.Min(p.Max, num));
                        }
                        if (kind == "int" || kind == "integer")
                        {
                            num = Math.Round(num);
                        }
                        p.NumericValue = num;
                    }
                }
            }
        }

        public static string BuildExecutablePython(LiveScriptDefinition def)
        {
            if (def is null) throw new ArgumentNullException(nameof(def));
            var sb = new StringBuilder();
            string safeId = MakeSafeId(string.IsNullOrWhiteSpace(def.Id) ? def.Title : def.Id);
            sb.AppendLine($"LIVE_SCRIPT_ID = \"{EscapePyString(safeId)}\"");
            sb.AppendLine($"LIVE_SCRIPT_TITLE = \"{EscapePyString(def.Title)}\"");
            sb.AppendLine("PARAMS = {");

            var varLines = new List<string>();
            if (def.Params != null)
            {
                foreach (var p in def.Params)
                {
                    string pName = (p.Name ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(pName)) continue;

                    string pyVal = FormatPythonLiteral(p);
                    sb.AppendLine($"    \"{EscapePyString(pName)}\": {pyVal},");

                    string varName = Regex.Replace(pName, @"[^a-zA-Z0-9_]+", "_");
                    if (!string.IsNullOrEmpty(varName) && !char.IsDigit(varName[0]) && !IsPythonReserved(varName))
                    {
                        varLines.Add($"{varName} = {pyVal}");
                    }
                }
            }

            sb.AppendLine("}");
            foreach (string line in varLines)
            {
                sb.AppendLine(line);
            }
            sb.AppendLine();
            sb.AppendLine(def.Code ?? string.Empty);
            return sb.ToString();
        }

        public static string BuildLibraryExportPython(LiveScriptDefinition def)
        {
            if (def is null) throw new ArgumentNullException(nameof(def));
            var sb = new StringBuilder();
            sb.AppendLine($"# BIM Command Center — Mantis Live Script: {def.Title}");
            if (!string.IsNullOrWhiteSpace(def.Description))
            {
                sb.AppendLine($"# Description: {def.Description.Replace('\r', ' ').Replace('\n', ' ')}");
            }
            if (!string.IsNullOrWhiteSpace(def.Category))
            {
                sb.AppendLine($"# BIM Category: {def.Category}");
            }
            sb.AppendLine($"# @bimcc-live-script: {Serialize(def)}");
            sb.AppendLine();
            sb.Append(BuildExecutablePython(def));
            return sb.ToString();
        }

        private static string FormatPythonLiteral(LiveScriptParam p)
        {
            string kind = (p.Type ?? "number").Trim().ToLowerInvariant();
            if (kind == "bool" || kind == "boolean")
            {
                return (p.BoolValue ?? false) ? "True" : "False";
            }
            if (kind == "string" || kind == "text")
            {
                return $"\"{EscapePyString(p.StringValue ?? string.Empty)}\"";
            }
            double val = p.NumericValue ?? p.Min;
            if (p.Max > p.Min)
            {
                val = Math.Max(p.Min, Math.Min(p.Max, val));
            }
            if (kind == "int" || kind == "integer")
            {
                return ((long)Math.Round(val)).ToString(CultureInfo.InvariantCulture);
            }
            return val.ToString("G15", CultureInfo.InvariantCulture);
        }

        private static string EscapePyString(string? s)
            => (s ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n");

        private static bool IsPythonReserved(string ident)
        {
            switch (ident)
            {
                case "False":
                case "None":
                case "True":
                case "and":
                case "as":
                case "assert":
                case "async":
                case "await":
                case "break":
                case "class":
                case "continue":
                case "def":
                case "del":
                case "elif":
                case "else":
                case "except":
                case "finally":
                case "for":
                case "from":
                case "global":
                case "if":
                case "import":
                case "in":
                case "is":
                case "lambda":
                case "nonlocal":
                case "not":
                case "or":
                case "pass":
                case "raise":
                case "return":
                case "try":
                case "while":
                case "with":
                case "yield":
                case "PARAMS":
                case "LIVE_SCRIPT_ID":
                case "LIVE_SCRIPT_TITLE":
                    return true;
                default:
                    return false;
            }
        }
    }
}
