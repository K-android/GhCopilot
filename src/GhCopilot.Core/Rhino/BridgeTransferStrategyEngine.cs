#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace GhCopilot.Core.Rhino
{
    public sealed class BridgeExchangeManifest
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        [JsonPropertyName("sessionId")]
        public string SessionId { get; set; } = string.Empty;

        [JsonPropertyName("direction")]
        public string Direction { get; set; } = "rhino_to_revit";

        [JsonPropertyName("sourceUnits")]
        public string SourceUnits { get; set; } = "m";

        [JsonPropertyName("mode")]
        public string Mode { get; set; } = "Hybrid";

        [JsonPropertyName("createdAtUtc")]
        public string CreatedAtUtc { get; set; } = DateTime.UtcNow.ToString("o");

        [JsonPropertyName("items")]
        public List<BridgeManifestItem> Items { get; set; } = new List<BridgeManifestItem>();

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public void SaveToFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Manifest path must not be empty.", nameof(path));
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, ToJson());
        }

        public static BridgeExchangeManifest? LoadFromFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            try
            {
                string raw = File.ReadAllText(path);
                return JsonSerializer.Deserialize<BridgeExchangeManifest>(raw, JsonOptions);
            }
            catch
            {
                return null;
            }
        }
    }

    public sealed class BridgeManifestItem
    {
        // Identity & Sync
        [JsonPropertyName("rhinoGuid")]
        public string RhinoGuid { get; set; } = string.Empty;

        [JsonPropertyName("bimSyncId")]
        public string BimSyncId { get; set; } = string.Empty;

        [JsonPropertyName("geoHash")]
        public string GeoHash { get; set; } = string.Empty;

        [JsonPropertyName("layerFullPath")]
        public string LayerFullPath { get; set; } = string.Empty;

        [JsonPropertyName("layerName")]
        public string LayerName { get; set; } = string.Empty;

        [JsonPropertyName("objectName")]
        public string ObjectName { get; set; } = string.Empty;

        [JsonPropertyName("blockName")]
        public string BlockName { get; set; } = string.Empty;

        [JsonPropertyName("repetitionSignature")]
        public string RepetitionSignature { get; set; } = string.Empty;

        [JsonPropertyName("repetitionCount")]
        public int RepetitionCount { get; set; } = 1;

        // Geometry Fingerprint
        [JsonPropertyName("objectType")]
        public string ObjectType { get; set; } = "Unknown";

        [JsonPropertyName("geometryPrimitiveType")]
        public string GeometryPrimitiveType { get; set; } = "Unknown";

        [JsonPropertyName("isClosed")]
        public bool? IsClosed { get; set; }

        [JsonPropertyName("isPlanar")]
        public bool IsPlanar { get; set; }

        [JsonPropertyName("isHorizontal")]
        public bool IsHorizontal { get; set; }

        [JsonPropertyName("isPlanarSloped")]
        public bool IsPlanarSloped { get; set; }

        [JsonPropertyName("isVertical")]
        public bool IsVertical { get; set; }

        [JsonPropertyName("isCurvedExtrusion")]
        public bool IsCurvedExtrusion { get; set; }

        [JsonPropertyName("hasOpenLoops")]
        public bool HasOpenLoops { get; set; }

        [JsonPropertyName("loopCount")]
        public int LoopCount { get; set; }

        [JsonPropertyName("adaptivePointCount")]
        public int AdaptivePointCount { get; set; }

        [JsonPropertyName("dx")]
        public double Dx { get; set; }

        [JsonPropertyName("dy")]
        public double Dy { get; set; }

        [JsonPropertyName("dz")]
        public double Dz { get; set; }

        [JsonPropertyName("thickness")]
        public double Thickness { get; set; }

        [JsonPropertyName("area")]
        public double Area { get; set; }

        [JsonPropertyName("volume")]
        public double Volume { get; set; }

        [JsonPropertyName("originDistanceMeters")]
        public double OriginDistanceMeters { get; set; }

        [JsonPropertyName("isFarFromOrigin")]
        public bool IsFarFromOrigin { get; set; }

        [JsonPropertyName("isDuplicate")]
        public bool IsDuplicate { get; set; }

        // Coordinates & Exchange Paths
        [JsonPropertyName("centroid")]
        public double[] Centroid { get; set; } = new double[3];

        [JsonPropertyName("boundingBoxMin")]
        public double[] BoundingBoxMin { get; set; } = new double[3];

        [JsonPropertyName("boundingBoxMax")]
        public double[] BoundingBoxMax { get; set; } = new double[3];

        [JsonPropertyName("rotationAngleRad")]
        public double RotationAngleRad { get; set; }

        // Full 3D Orientation Frame & Path/Surface Array Seating Metadata
        [JsonPropertyName("xAxis")]
        public double[]? XAxis { get; set; }

        [JsonPropertyName("yAxis")]
        public double[]? YAxis { get; set; }

        [JsonPropertyName("zAxis")]
        public double[]? ZAxis { get; set; }

        [JsonPropertyName("anchorOffsetMm")]
        public double[]? AnchorOffsetMm { get; set; }

        [JsonPropertyName("seatDepthMm")]
        public double SeatDepthMm { get; set; }

        [JsonPropertyName("hostSurfaceNormal")]
        public double[]? HostSurfaceNormal { get; set; }

        [JsonPropertyName("pathTangent")]
        public double[]? PathTangent { get; set; }

        [JsonPropertyName("stationT")]
        public double? StationT { get; set; }

        [JsonPropertyName("stationArcLengthMm")]
        public double? StationArcLengthMm { get; set; }

        [JsonPropertyName("satFilePath")]
        public string SatFilePath { get; set; } = string.Empty;

        [JsonPropertyName("objFilePath")]
        public string ObjFilePath { get; set; } = string.Empty;

        [JsonPropertyName("boundaryLoops")]
        public List<List<double[]>> BoundaryLoops { get; set; } = new List<List<double[]>>();

        [JsonPropertyName("centerlineStart")]
        public double[]? CenterlineStart { get; set; }

        [JsonPropertyName("centerlineEnd")]
        public double[]? CenterlineEnd { get; set; }

        [JsonPropertyName("height")]
        public double Height { get; set; }

        [JsonPropertyName("baseElevation")]
        public double BaseElevation { get; set; }

        // Spatial & BIM Metadata
        [JsonPropertyName("nearestLevelName")]
        public string NearestLevelName { get; set; } = string.Empty;

        [JsonPropertyName("nearestLevelElevation")]
        public double NearestLevelElevation { get; set; }

        [JsonPropertyName("dzToLevel")]
        public double DzToLevel { get; set; }

        [JsonPropertyName("buildingZone")]
        public string BuildingZone { get; set; } = string.Empty;

        [JsonPropertyName("materialName")]
        public string MaterialName { get; set; } = string.Empty;

        [JsonPropertyName("userText")]
        public Dictionary<string, string> UserText { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public bool IsPrismatic
        {
            get
            {
                return string.Equals(GeometryPrimitiveType, "Box", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(GeometryPrimitiveType, "Cylinder", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(GeometryPrimitiveType, "ProfileExtrusion", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    public sealed class BridgeClassificationResult
    {
        public string RhinoGuid { get; set; } = string.Empty;
        public string InferredCategory { get; set; } = "DirectShape";
        public string RevitCategoryName { get; set; } = "OST_GenericModel";
        public string ProposedStrategy { get; set; } = "DirectShape";
        public double ConfidenceScore { get; set; }
        public string ConfidenceTier { get; set; } = "MANUAL_OR_EXCLUDED";
        public bool IsPrechecked { get; set; }
        public string Rationale { get; set; } = string.Empty;
    }

    /// <summary>
    /// Weighted 5-factor AEC classifier ported from Rhino-to-Revit Transfer (R2R).
    /// </summary>
    public static class BridgeAecClassifier
    {
        private static readonly Dictionary<string, Regex> CategoryPatterns = new Dictionary<string, Regex>(StringComparer.OrdinalIgnoreCase)
        {
            ["Floors"] = new Regex(@"\b(slab|floor|forjado|losa|deck|pavement|bua|nivel|paviment|solera|sostre|forjat)\b", RegexOptions.IgnoreCase),
            ["Walls"] = new Regex(@"\b(wall|muro|tabique|core|nucleo|shear|partition|fachada|paret|tancament|façana|formigo)\b", RegexOptions.IgnoreCase),
            ["Roofs"] = new Regex(@"\b(roof|cubierta|canopy|crown|top|coberta|teulada)\b", RegexOptions.IgnoreCase),
            ["Ceilings"] = new Regex(@"\b(ceiling|falso_techo|soffit|plafond|cel_ras|fals_sostre)\b", RegexOptions.IgnoreCase),
            ["StructuralFraming"] = new Regex(@"\b(rib|ribs|beam|beams|girder|truss|framing|purlin|rafter|joist|viga|cercha|costilla)\b", RegexOptions.IgnoreCase),
            ["Columns"] = new Regex(@"\b(col|column|columns|pilar|post|stanchion|pier)\b", RegexOptions.IgnoreCase),
            ["CurtainPanels"] = new Regex(@"\b(panel|panels|curtain|mullion|glazing|louver|fin)\b", RegexOptions.IgnoreCase),
            ["Toposolid"] = new Regex(@"\b(topo|toposolid|topography|terrain|site|grade|grading)\b", RegexOptions.IgnoreCase),
            ["Family"] = new Regex(@"\b(block|door|puerta|window|ventana|furniture|module|porta|finestra|equipment|fixture)\b", RegexOptions.IgnoreCase),
            ["DirectShape"] = new Regex(@"\b(veil|velo|mesh|malla|screen|celosia|freeform|subd|gelosia|inox|sculpture)\b", RegexOptions.IgnoreCase)
        };

        public static BridgeClassificationResult Classify(BridgeManifestItem item, string mode = "Hybrid")
        {
            if (item == null) throw new ArgumentNullException(nameof(item));

            var res = new BridgeClassificationResult { RhinoGuid = item.RhinoGuid ?? string.Empty };
            string[] categories =
            {
                "Floors", "Walls", "Roofs", "Ceilings", "StructuralFraming",
                "Columns", "CurtainPanels", "Toposolid", "Family", "DirectShape"
            };
            var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            string userCat = string.Empty;
            if (item.UserText != null && item.UserText.TryGetValue("BIM_Category", out string? bc) && !string.IsNullOrWhiteSpace(bc))
                userCat = bc!;
            string cleanSearch = Regex.Replace($"{item.LayerFullPath} {item.LayerName} {item.ObjectName} {userCat}", @"[^a-zA-Z0-9]+", " ");

            foreach (string cat in categories)
            {
                double lPts = CategoryPatterns[cat].IsMatch(cleanSearch) ? 35.0 : 2.0;

                double gPts = 2.0;
                if (cat == "Floors" && item.IsHorizontal) gPts = 30.0;
                else if (cat == "Walls" && item.IsVertical) gPts = 30.0;
                else if (cat == "StructuralFraming" && item.IsClosed == true && !item.IsHorizontal) gPts = 22.0;
                else if (cat == "DirectShape" && (item.ObjectType == "Mesh" || item.ObjectType == "SubD" || item.IsClosed == false)) gPts = 30.0;

                double sPts = 2.0;
                if ((cat == "Floors" || cat == "Walls") && Math.Abs(item.DzToLevel) <= 0.3) sPts = 15.0;
                else if (cat == "Ceilings" && item.DzToLevel >= 2.2 && item.DzToLevel <= 3.8) sPts = 15.0;

                double rPts = ((cat == "Family" || cat == "StructuralFraming" || cat == "Columns") &&
                               (item.ObjectType == "InstanceReference" || item.RepetitionCount >= 2))
                    ? 10.0
                    : 2.0;

                double cPts = (cat == "Floors" && item.IsHorizontal)
                    ? 8.0
                    : ((cat == "Walls" && item.IsVertical) ? 8.0 : 2.0);

                scores[cat] = Math.Min(100.0, lPts + gPts + sPts + rPts + cPts);
            }

            string bestCat = "DirectShape";
            double bestScore = -1.0;
            foreach (KeyValuePair<string, double> kvp in scores)
            {
                if (kvp.Value > bestScore)
                {
                    bestScore = kvp.Value;
                    bestCat = kvp.Key;
                }
            }

            res.InferredCategory = bestCat;
            res.ConfidenceScore = Math.Round(bestScore, 1);
            res.RevitCategoryName = MapToRevitCategoryName(bestCat);

            string m = (mode ?? "Hybrid").Trim();
            if (string.Equals(m, "Geometry-First", StringComparison.OrdinalIgnoreCase))
            {
                res.ProposedStrategy = (bestCat == "Floors" && item.IsHorizontal) ? "FloorNative" : "DirectShape";
            }
            else if (string.Equals(m, "Native BIM", StringComparison.OrdinalIgnoreCase))
            {
                res.ProposedStrategy = ResolveNativeBimStrategy(bestCat, item);
            }
            else
            {
                res.ProposedStrategy = ResolveHybridStrategy(bestCat, item);
            }

            if (bestScore >= 85.0)
            {
                res.ConfidenceTier = "AUTO_READY";
                res.IsPrechecked = true;
            }
            else if (bestScore >= 60.0)
            {
                res.ConfidenceTier = "SUGGESTED_NEEDS_APPROVAL";
                res.IsPrechecked = false;
            }
            else
            {
                res.ConfidenceTier = "MANUAL_OR_EXCLUDED";
                res.IsPrechecked = false;
            }

            res.Rationale = $"Category={res.InferredCategory} ({res.RevitCategoryName}), Score={res.ConfidenceScore}, Strategy={res.ProposedStrategy}";
            return res;
        }

        public static string MapToRevitCategoryName(string bestCat)
        {
            if (string.Equals(bestCat, "Floors", StringComparison.OrdinalIgnoreCase)) return "OST_Floors";
            if (string.Equals(bestCat, "Walls", StringComparison.OrdinalIgnoreCase)) return "OST_Walls";
            if (string.Equals(bestCat, "Roofs", StringComparison.OrdinalIgnoreCase)) return "OST_Roofs";
            if (string.Equals(bestCat, "Ceilings", StringComparison.OrdinalIgnoreCase)) return "OST_Ceilings";
            if (string.Equals(bestCat, "StructuralFraming", StringComparison.OrdinalIgnoreCase)) return "OST_StructuralFraming";
            if (string.Equals(bestCat, "Columns", StringComparison.OrdinalIgnoreCase)) return "OST_Columns";
            if (string.Equals(bestCat, "CurtainPanels", StringComparison.OrdinalIgnoreCase)) return "OST_CurtainWallPanels";
            if (string.Equals(bestCat, "Toposolid", StringComparison.OrdinalIgnoreCase)) return "OST_Toposolid";
            if (string.Equals(bestCat, "Family", StringComparison.OrdinalIgnoreCase)) return "OST_GenericModel";
            return "OST_GenericModel";
        }

        private static string ResolveNativeBimStrategy(string bestCat, BridgeManifestItem item)
        {
            if (bestCat == "Floors") return "FloorNative";
            if (bestCat == "Walls") return "WallByCurve";
            if (bestCat == "Roofs") return "RoofNative";
            if (bestCat == "Ceilings") return "CeilingNative";
            if (bestCat == "Toposolid") return "Toposolid";
            if (bestCat == "StructuralFraming" || bestCat == "Columns" || bestCat == "CurtainPanels" || bestCat == "Family")
            {
                if (item.AdaptivePointCount >= 2 && item.AdaptivePointCount <= 4 && item.IsClosed != true)
                    return "AdaptiveComponent";
                if (item.IsPrismatic)
                    return "ParametricFamily";
                if (item.RepetitionCount >= 2 || string.Equals(item.ObjectType, "InstanceReference", StringComparison.OrdinalIgnoreCase))
                    return "RepetitiveFamily";
                if (item.IsClosed == true)
                    return "FreeFormFamily";
            }
            return "DirectShape";
        }

        private static string ResolveHybridStrategy(string bestCat, BridgeManifestItem item)
        {
            if (bestCat == "Floors" && item.IsHorizontal) return "FloorNative";
            if (bestCat == "Walls" && item.IsVertical && (item.Thickness <= 0.6 || (item.CenterlineStart != null && item.CenterlineEnd != null)))
                return "WallByCurve";
            if (bestCat == "Ceilings" && item.IsHorizontal) return "CeilingNative";
            if (bestCat == "Toposolid") return "Toposolid";
            if (bestCat == "StructuralFraming" || bestCat == "Columns" || bestCat == "CurtainPanels" || bestCat == "Family")
            {
                if (item.IsPrismatic) return "ParametricFamily";
                if (item.RepetitionCount >= 2 || string.Equals(item.ObjectType, "InstanceReference", StringComparison.OrdinalIgnoreCase))
                    return "RepetitiveFamily";
                if (item.IsClosed == true) return "FreeFormFamily";
            }
            return "DirectShape";
        }
    }

    public sealed class BridgeStrategyMeta
    {
        public string DisplayName { get; set; } = string.Empty;
        public string Editability { get; set; } = string.Empty;
        public bool SupportsConstraints { get; set; }
        public bool SupportsTypeParams { get; set; }
    }

    public sealed class BridgeObjectRuleCheck
    {
        public string RhinoGuid { get; set; } = string.Empty;
        public string ObjectName { get; set; } = string.Empty;
        public bool Passed { get; set; }
        public List<string> HardFailures { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();
        public string FallbackStrategy { get; set; } = "DirectShape";
    }

    public sealed class BridgeStrategyEvaluation
    {
        public string Strategy { get; set; } = "DirectShape";
        public string Status { get; set; } = "COMPATIBLE"; // COMPATIBLE | PARTIAL_MIXED | INCOMPATIBLE
        public int PassCount { get; set; }
        public int FailCount { get; set; }
        public int TotalCount { get; set; }
        public double CompatibilityScore { get; set; } = 100.0;
        public List<string> FailureReasons { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();
        public string RecommendedStrategy { get; set; } = "DirectShape";
        public string RecommendedFallback { get; set; } = "DirectShape";
        public bool IsMixedGeometry { get; set; }
        public Dictionary<string, int> BucketCounts { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public string EditabilityLabel { get; set; } = string.Empty;
        public List<string> FailingGuids { get; set; } = new List<string>();
        public List<BridgeObjectRuleCheck> ObjectChecks { get; set; } = new List<BridgeObjectRuleCheck>();

        public string SummaryText()
        {
            if (TotalCount == 0) return "No objects in manifest to evaluate.";
            if (Status == "COMPATIBLE")
            {
                string warnNote = Warnings.Count > 0 ? $" ({string.Join("; ", Warnings.Take(2))})" : string.Empty;
                return $"{PassCount}/{TotalCount} objects meet all '{Strategy}' requirements{warnNote}.";
            }
            string reasonStr = FailureReasons.Count > 0 ? string.Join("; ", FailureReasons.Take(2)) : "Incompatible geometry";
            if (Status == "PARTIAL_MIXED")
            {
                return $"{PassCount}/{TotalCount} compatible with '{Strategy}'. {reasonStr} Failing objects auto-fallback to '{RecommendedFallback}'.";
            }
            return $"0/{TotalCount} compatible with '{Strategy}': {reasonStr}. Recommended: '{RecommendedStrategy}'.";
        }
    }

    public sealed class BridgeSyncEvaluation
    {
        public Dictionary<string, string> StatesByGuid { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public List<string> MissingInRhinoGuids { get; set; } = new List<string>();
        public int CreateCount { get; set; }
        public int UpdateCount { get; set; }
        public int SkipUnchangedCount { get; set; }
    }

    public sealed class BridgeGeometryBucket
    {
        public string VirtualLayerName { get; set; } = string.Empty;
        public string BucketKey { get; set; } = string.Empty;
        public string BucketLabel { get; set; } = string.Empty;
        public List<BridgeManifestItem> Items { get; set; } = new List<BridgeManifestItem>();
    }

    /// <summary>
    /// Deterministic conversion compatibility & mixed-geometry rule engine ported from Rhino-to-Revit Transfer (R2R).
    /// </summary>
    public static class BridgeStrategyRuleEngine
    {
        private static readonly Dictionary<string, int> BucketSortOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["PARAMETRIC_SOLID"] = 1,
            ["FREEFORM_SOLID"] = 2,
            ["BLOCK"] = 3,
            ["ADAPTIVE"] = 4,
            ["HORIZ_SLAB"] = 5,
            ["VERT_WALL"] = 6,
            ["OPEN_MESH"] = 7,
            ["GENERIC_3D"] = 8,
            ["CURVE"] = 9
        };

        private static readonly Dictionary<string, BridgeStrategyMeta> StrategyMetadata = new Dictionary<string, BridgeStrategyMeta>(StringComparer.OrdinalIgnoreCase)
        {
            ["DirectShape"] = new BridgeStrategyMeta { DisplayName = "DirectShape (Any 3D Geometry)", Editability = "Non-Editable (DirectShape)", SupportsConstraints = false, SupportsTypeParams = false },
            ["FreeFormFamily"] = new BridgeStrategyMeta { DisplayName = "FreeFormFamily (Static Solid .rfa)", Editability = "Non-Editable 3D / Editable Metadata & Type", SupportsConstraints = false, SupportsTypeParams = true },
            ["FamilyInstance"] = new BridgeStrategyMeta { DisplayName = "FamilyInstance (Static Solid .rfa)", Editability = "Non-Editable 3D / Editable Metadata & Type", SupportsConstraints = false, SupportsTypeParams = true },
            ["ParametricFamily"] = new BridgeStrategyMeta { DisplayName = "ParametricFamily (Editable Flexing .rfa)", Editability = "Editable 3D Parametric Family", SupportsConstraints = true, SupportsTypeParams = true },
            ["RepetitiveFamily"] = new BridgeStrategyMeta { DisplayName = "RepetitiveFamily (Instanced Blocks/Copies)", Editability = "Non-Editable 3D / Instanced .rfa", SupportsConstraints = false, SupportsTypeParams = true },
            ["AdaptiveComponent"] = new BridgeStrategyMeta { DisplayName = "AdaptiveComponent (2/3/4-Pt Panel)", Editability = "Editable Adaptive Points Family", SupportsConstraints = true, SupportsTypeParams = true },
            ["FloorNative"] = new BridgeStrategyMeta { DisplayName = "FloorNative (System Slab)", Editability = "Revit Native System Family (Sketch/Level)", SupportsConstraints = false, SupportsTypeParams = false },
            ["FloorByHost"] = new BridgeStrategyMeta { DisplayName = "FloorByHost (System Slab)", Editability = "Revit Native System Family (Sketch/Level)", SupportsConstraints = false, SupportsTypeParams = false },
            ["WallByCurve"] = new BridgeStrategyMeta { DisplayName = "WallByCurve (System Wall)", Editability = "Revit Native System Family (Path/Height)", SupportsConstraints = false, SupportsTypeParams = false },
            ["WallByProfile"] = new BridgeStrategyMeta { DisplayName = "WallByProfile (System Wall)", Editability = "Revit Native System Family (Profile)", SupportsConstraints = false, SupportsTypeParams = false },
            ["RoofNative"] = new BridgeStrategyMeta { DisplayName = "RoofNative (System Roof)", Editability = "Revit Native System Family (Sketch)", SupportsConstraints = false, SupportsTypeParams = false },
            ["RoofByHost"] = new BridgeStrategyMeta { DisplayName = "RoofByHost (System Roof)", Editability = "Revit Native System Family (Sketch)", SupportsConstraints = false, SupportsTypeParams = false },
            ["CeilingNative"] = new BridgeStrategyMeta { DisplayName = "CeilingNative (System Ceiling)", Editability = "Revit Native System Family (Sketch)", SupportsConstraints = false, SupportsTypeParams = false },
            ["Toposolid"] = new BridgeStrategyMeta { DisplayName = "Toposolid (Terrain Surface/Solid)", Editability = "Revit Native Site Toposolid", SupportsConstraints = false, SupportsTypeParams = false }
        };

        public static bool IsSystemOnlyCategory(string? categoryName)
        {
            string low = (categoryName ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(low) || low.Contains("curtain")) return false;
            if (low == "ost_roofs" || low == "ost_floors" || low == "ost_walls" || low == "ost_ceilings" || low == "ost_toposolid")
                return true;
            return low.Contains("roof") || low.Contains("floor") || low.Contains("wall") || low.Contains("ceiling") || low.Contains("toposolid");
        }

        public static BridgeStrategyMeta GetMetadata(string? strategy)
        {
            string key = (strategy ?? "DirectShape").Trim();
            if (StrategyMetadata.TryGetValue(key, out BridgeStrategyMeta? meta) && meta != null)
                return meta;
            return new BridgeStrategyMeta { DisplayName = key, Editability = "Custom / DirectShape" };
        }

        public static (string Key, string Label) ClassifyGeometryBucket(BridgeManifestItem item)
        {
            string prim = item.GeometryPrimitiveType ?? "Unknown";
            string otype = item.ObjectType ?? "Unknown";
            bool isClosed = item.IsClosed == true;
            int pts = item.AdaptivePointCount;

            if (string.Equals(prim, "Curve", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(otype, "Curve", StringComparison.OrdinalIgnoreCase))
                return ("CURVE", "Curve / Non-3D");

            if (string.Equals(prim, "BlockInstance", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(otype, "InstanceReference", StringComparison.OrdinalIgnoreCase))
                return ("BLOCK", "Block Instance");

            if ((pts >= 2 && pts <= 4 && !isClosed) ||
                string.Equals(prim, "AdaptivePanel", StringComparison.OrdinalIgnoreCase))
                return ("ADAPTIVE", "Adaptive Panel (2-4 Pt)");

            if (item.IsPrismatic)
                return ("PARAMETRIC_SOLID", "Parametric Primitive (Box/Cyl/Extrusion)");

            if ((item.IsHorizontal || item.IsPlanarSloped) && !item.IsVertical &&
                !string.Equals(prim, "OpenMesh", StringComparison.OrdinalIgnoreCase) &&
                (item.IsPlanar || isClosed || !string.Equals(otype, "Mesh", StringComparison.OrdinalIgnoreCase)))
                return ("HORIZ_SLAB", "Horizontal Slab / Planar");

            if (item.IsVertical && !item.IsHorizontal)
                return ("VERT_WALL", "Vertical Wall / Surface");

            if (string.Equals(prim, "FreeFormSolid", StringComparison.OrdinalIgnoreCase) ||
                (isClosed && (string.Equals(otype, "Brep", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(otype, "Extrusion", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(otype, "Mesh", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(otype, "SubD", StringComparison.OrdinalIgnoreCase))))
                return ("FREEFORM_SOLID", "Closed FreeForm Solid");

            if (string.Equals(prim, "OpenMesh", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prim, "OpenSurface", StringComparison.OrdinalIgnoreCase) ||
                (!isClosed && (string.Equals(otype, "Mesh", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(otype, "Surface", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(otype, "Brep", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(otype, "SubD", StringComparison.OrdinalIgnoreCase))))
                return ("OPEN_MESH", "Open Surface / Mesh");

            return ("GENERIC_3D", "3D Geometry");
        }

        public static BridgeObjectRuleCheck EvaluateObject(BridgeManifestItem item, string strategy, string? currentCategory = null)
        {
            string strat = string.IsNullOrWhiteSpace(strategy) ? "DirectShape" : strategy.Trim();
            string prim = item.GeometryPrimitiveType ?? "Unknown";
            string otype = item.ObjectType ?? "Unknown";
            bool isClosedFalse = item.IsClosed == false;
            bool isSolidShapeType = string.Equals(otype, "Mesh", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(otype, "Brep", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(otype, "Surface", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(otype, "SubD", StringComparison.OrdinalIgnoreCase);

            var res = new BridgeObjectRuleCheck
            {
                RhinoGuid = item.RhinoGuid ?? string.Empty,
                ObjectName = item.ObjectName ?? string.Empty,
                FallbackStrategy = "DirectShape"
            };

            if (string.Equals(strat, "FloorNative", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(strat, "FloorByHost", StringComparison.OrdinalIgnoreCase))
            {
                if ((string.Equals(otype, "Curve", StringComparison.OrdinalIgnoreCase) || string.Equals(prim, "Curve", StringComparison.OrdinalIgnoreCase)) &&
                    item.IsClosed != true)
                    res.HardFailures.Add("Open curves cannot form a closed Floor boundary");
                if (string.Equals(prim, "OpenMesh", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(otype, "Mesh", StringComparison.OrdinalIgnoreCase) && item.IsClosed != true))
                    res.HardFailures.Add("Open mesh cannot form a closed native Floor boundary");
                if (!item.IsHorizontal && !item.IsPlanarSloped)
                    res.HardFailures.Add("Geometry is not a horizontal or planar-sloped slab");
                if (item.HasOpenLoops)
                    res.HardFailures.Add("Has non-closed boundary loops");
            }
            else if (string.Equals(strat, "WallByCurve", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(strat, "WallByProfile", StringComparison.OrdinalIgnoreCase))
            {
                if (!item.IsVertical)
                    res.HardFailures.Add("Geometry is not vertical wall/profile");
                if (string.Equals(prim, "OpenMesh", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(otype, "Mesh", StringComparison.OrdinalIgnoreCase) && item.IsClosed != true))
                    res.HardFailures.Add("Open organic mesh cannot form a system Wall");
                if (string.Equals(strat, "WallByCurve", StringComparison.OrdinalIgnoreCase) && item.LoopCount > 6)
                    res.Warnings.Add("Wall has openings/cutouts; conversion will use WallByProfile");
            }
            else if (string.Equals(strat, "RoofNative", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(strat, "RoofByHost", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(otype, "Curve", StringComparison.OrdinalIgnoreCase) || string.Equals(prim, "Curve", StringComparison.OrdinalIgnoreCase))
                    res.HardFailures.Add("1D curve cannot form a Roof surface");
                if (string.Equals(prim, "OpenMesh", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(otype, "Mesh", StringComparison.OrdinalIgnoreCase) && item.IsClosed != true))
                    res.HardFailures.Add("Open or triangulated mesh shell cannot form a sketch-based native Roof; use DirectShape");
                if (!item.IsHorizontal && !item.IsPlanarSloped && !item.IsCurvedExtrusion)
                    res.HardFailures.Add("Double-curved or vertical freeform geometry cannot form a native Footprint/Extrusion Roof");
                if (item.HasOpenLoops && (item.IsHorizontal || item.IsPlanarSloped || item.IsCurvedExtrusion))
                    res.Warnings.Add("Open Brep edge flags present; footprint will extract top boundary loops");
            }
            else if (string.Equals(strat, "CeilingNative", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(otype, "Curve", StringComparison.OrdinalIgnoreCase) || string.Equals(prim, "Curve", StringComparison.OrdinalIgnoreCase))
                    res.HardFailures.Add("1D curve cannot form a Ceiling surface");
                if (string.Equals(prim, "OpenMesh", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(otype, "Mesh", StringComparison.OrdinalIgnoreCase) && item.IsClosed != true))
                    res.HardFailures.Add("Open mesh cannot form a native Ceiling");
                if (!item.IsHorizontal && !item.IsPlanarSloped)
                    res.HardFailures.Add("Geometry is not horizontal or planar-sloped ceiling");
            }
            else if (string.Equals(strat, "Toposolid", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(otype, "Curve", StringComparison.OrdinalIgnoreCase) || string.Equals(prim, "Curve", StringComparison.OrdinalIgnoreCase))
                    res.HardFailures.Add("1D curve cannot generate a Toposolid");
                else if (item.IsVertical && !item.IsHorizontal)
                    res.HardFailures.Add("Vertical geometry cannot form a Toposolid");
                else if (!item.IsHorizontal)
                    res.Warnings.Add("Non-horizontal mesh/Brep will use XY bounding surface");
            }
            else if (string.Equals(strat, "AdaptiveComponent", StringComparison.OrdinalIgnoreCase))
            {
                if (item.AdaptivePointCount < 2 || item.AdaptivePointCount > 4)
                    res.HardFailures.Add("Requires 2, 3, or 4 boundary/placement points");
            }
            else if (string.Equals(strat, "ParametricFamily", StringComparison.OrdinalIgnoreCase))
            {
                if (item.IsPrismatic)
                {
                    if (!(item.Dx > 0.0 || item.Dy > 0.0 || item.Dz > 0.0))
                        res.HardFailures.Add("Prismatic solid missing positive Width/Depth/Height dimensions");
                }
                else if (string.Equals(prim, "FreeFormSolid", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prim, "OpenMesh", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prim, "OpenSurface", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prim, "Curve", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prim, "AdaptivePanel", StringComparison.OrdinalIgnoreCase))
                {
                    res.HardFailures.Add($"Non-prismatic or open geometry ({prim}) cannot bind to Width/Depth/Height reference planes");
                    if (string.Equals(prim, "Curve", StringComparison.OrdinalIgnoreCase))
                        res.FallbackStrategy = "Exclude";
                    else if (string.Equals(prim, "FreeFormSolid", StringComparison.OrdinalIgnoreCase))
                        res.FallbackStrategy = "FreeFormFamily";
                    else
                        res.FallbackStrategy = "DirectShape";
                }
                else
                {
                    if (string.Equals(otype, "Curve", StringComparison.OrdinalIgnoreCase))
                    {
                        res.HardFailures.Add("1D curve cannot build an Editable Parametric Family");
                        res.FallbackStrategy = "Exclude";
                    }
                    else if (isSolidShapeType && isClosedFalse)
                    {
                        res.HardFailures.Add("Open surfaces/meshes cannot form an Editable Parametric Solid");
                    }
                    else if (!(item.Dx > 0.0 || item.Dy > 0.0 || item.Dz > 0.0))
                    {
                        res.HardFailures.Add("Missing positive parametric dimensions (Width/Depth/Height)");
                    }
                }
            }
            else if (string.Equals(strat, "FreeFormFamily", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(strat, "FamilyInstance", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(otype, "Curve", StringComparison.OrdinalIgnoreCase) || string.Equals(prim, "Curve", StringComparison.OrdinalIgnoreCase))
                {
                    res.HardFailures.Add("1D curve cannot form a 3D FreeForm Solid Family");
                    res.FallbackStrategy = "Exclude";
                }
                else if (string.Equals(prim, "OpenMesh", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prim, "OpenSurface", StringComparison.OrdinalIgnoreCase))
                {
                    res.HardFailures.Add("Open meshes/surfaces cannot form a closed FreeForm Solid in .rfa");
                }
                else if (isClosedFalse && isSolidShapeType && (item.AdaptivePointCount < 2 || item.AdaptivePointCount > 4))
                {
                    res.HardFailures.Add("Unclosed shell cannot form a solid in .rfa template");
                }
                else if (!string.Equals(otype, "Unknown", StringComparison.OrdinalIgnoreCase) &&
                         !string.Equals(prim, "Unknown", StringComparison.OrdinalIgnoreCase) &&
                         item.Volume <= 0.0 &&
                         !string.Equals(otype, "InstanceReference", StringComparison.OrdinalIgnoreCase))
                {
                    res.Warnings.Add("Zero solid volume detected; FreeForm creation may fall back to DirectShape");
                }
            }
            else if (string.Equals(strat, "RepetitiveFamily", StringComparison.OrdinalIgnoreCase))
            {
                bool isBlk = string.Equals(otype, "InstanceReference", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(prim, "BlockInstance", StringComparison.OrdinalIgnoreCase);
                if (string.Equals(otype, "Curve", StringComparison.OrdinalIgnoreCase) || string.Equals(prim, "Curve", StringComparison.OrdinalIgnoreCase))
                {
                    res.HardFailures.Add("1D curve cannot form a Repetitive Family");
                    res.FallbackStrategy = "Exclude";
                }
                else if (string.Equals(prim, "OpenMesh", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(prim, "OpenSurface", StringComparison.OrdinalIgnoreCase) ||
                         (!isBlk && isClosedFalse && isSolidShapeType))
                {
                    res.HardFailures.Add("Open meshes/surfaces cannot be loaded as solid RepetitiveFamily");
                }
                else if (!isBlk && item.RepetitionCount < 2)
                {
                    res.Warnings.Add("Unique 1-off object (repetition < 2)");
                }
            }
            else if (string.Equals(strat, "DirectShape", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(otype, "Curve", StringComparison.OrdinalIgnoreCase) || string.Equals(prim, "Curve", StringComparison.OrdinalIgnoreCase))
                {
                    res.HardFailures.Add("1D curve cannot build a 3D DirectShape solid/mesh");
                    res.FallbackStrategy = "Exclude";
                }
            }

            if (string.Equals(strat, "ParametricFamily", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(strat, "FreeFormFamily", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(strat, "FamilyInstance", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(strat, "RepetitiveFamily", StringComparison.OrdinalIgnoreCase))
            {
                if (IsSystemOnlyCategory(currentCategory))
                {
                    res.Warnings.Add(
                        $"System category '{currentCategory}' cannot host loadable .rfa families; Revit maps to Generic Models unless Native or DirectShape is used");
                }
            }

            res.Passed = res.HardFailures.Count == 0;
            return res;
        }

        public static string RecommendBestStrategy(IReadOnlyList<BridgeManifestItem>? items, string? currentCategory = null)
        {
            if (items == null || items.Count == 0) return "DirectShape";

            var bucketCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (BridgeManifestItem item in items)
            {
                (string key, _) = ClassifyGeometryBucket(item);
                bucketCounts[key] = bucketCounts.TryGetValue(key, out int c) ? c + 1 : 1;
            }

            string dominant = bucketCounts.OrderByDescending(kv => kv.Value).First().Key;
            string catLow = (currentCategory ?? string.Empty).ToLowerInvariant();

            if (dominant == "CURVE") return "DirectShape";
            if (dominant == "ADAPTIVE") return "AdaptiveComponent";
            if (dominant == "BLOCK") return "RepetitiveFamily";
            if (dominant == "PARAMETRIC_SOLID") return "ParametricFamily";
            if (dominant == "HORIZ_SLAB")
            {
                if (catLow.Contains("toposolid") || catLow.Contains("topograph") || catLow.Contains("site")) return "Toposolid";
                if (catLow.Contains("roof")) return "RoofNative";
                if (catLow.Contains("ceiling")) return "CeilingNative";
                return "FloorNative";
            }
            if (dominant == "VERT_WALL") return "WallByCurve";
            if (dominant == "FREEFORM_SOLID")
            {
                int repMax = items.Max(o => Math.Max(1, o.RepetitionCount));
                return repMax >= 2 ? "RepetitiveFamily" : "FreeFormFamily";
            }
            return "DirectShape";
        }

        public static BridgeStrategyEvaluation EvaluateBatch(IReadOnlyList<BridgeManifestItem>? items, string strategy, string? currentCategory = null)
        {
            string strat = string.IsNullOrWhiteSpace(strategy) ? "DirectShape" : strategy.Trim();
            BridgeStrategyMeta meta = GetMetadata(strat);
            int total = items?.Count ?? 0;

            if (total == 0)
            {
                return new BridgeStrategyEvaluation
                {
                    Strategy = strat,
                    Status = "INCOMPATIBLE",
                    CompatibilityScore = 0.0,
                    FailureReasons = new List<string> { "Manifest contains no objects" },
                    RecommendedStrategy = "DirectShape",
                    EditabilityLabel = meta.Editability
                };
            }

            var eval = new BridgeStrategyEvaluation
            {
                Strategy = strat,
                TotalCount = total,
                EditabilityLabel = meta.Editability
            };

            var reasonCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var warnCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var fallbackCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (BridgeManifestItem item in items!)
            {
                (_, string bLabel) = ClassifyGeometryBucket(item);
                eval.BucketCounts[bLabel] = eval.BucketCounts.TryGetValue(bLabel, out int bc) ? bc + 1 : 1;

                BridgeObjectRuleCheck check = EvaluateObject(item, strat, currentCategory);
                eval.ObjectChecks.Add(check);

                if (check.Passed)
                {
                    eval.PassCount++;
                }
                else
                {
                    eval.FailCount++;
                    eval.FailingGuids.Add(check.RhinoGuid);
                    foreach (string r in check.HardFailures)
                        reasonCounts[r] = reasonCounts.TryGetValue(r, out int rc) ? rc + 1 : 1;
                    fallbackCounts[check.FallbackStrategy] = fallbackCounts.TryGetValue(check.FallbackStrategy, out int fc) ? fc + 1 : 1;
                }

                foreach (string w in check.Warnings)
                    warnCounts[w] = warnCounts.TryGetValue(w, out int wc) ? wc + 1 : 1;
            }

            if (eval.FailCount == 0)
                eval.Status = "COMPATIBLE";
            else if (eval.PassCount > 0)
                eval.Status = "PARTIAL_MIXED";
            else
                eval.Status = "INCOMPATIBLE";

            double ratio = eval.PassCount / (double)total;
            if (eval.FailCount == 0)
            {
                if (string.Equals(strat, "DirectShape", StringComparison.OrdinalIgnoreCase))
                    eval.CompatibilityScore = 100.0;
                else if (string.Equals(strat, "AdaptiveComponent", StringComparison.OrdinalIgnoreCase))
                    eval.CompatibilityScore = 98.0;
                else if (string.Equals(strat, "RepetitiveFamily", StringComparison.OrdinalIgnoreCase))
                {
                    int repMax = items.Max(o => Math.Max(1, o.RepetitionCount));
                    bool isBlk = items.Any(o => string.Equals(o.ObjectType, "InstanceReference", StringComparison.OrdinalIgnoreCase));
                    eval.CompatibilityScore = (repMax >= 2 || isBlk) ? 98.0 : 75.0;
                }
                else if (string.Equals(strat, "FloorNative", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(strat, "FloorByHost", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(strat, "RoofNative", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(strat, "RoofByHost", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(strat, "CeilingNative", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(strat, "WallByCurve", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(strat, "WallByProfile", StringComparison.OrdinalIgnoreCase))
                {
                    eval.CompatibilityScore = 96.0;
                }
                else if (string.Equals(strat, "Toposolid", StringComparison.OrdinalIgnoreCase))
                {
                    eval.CompatibilityScore = items.Any(o => o.IsHorizontal) ? 96.0 : 85.0;
                }
                else
                {
                    eval.CompatibilityScore = 95.0;
                }
            }
            else if (eval.PassCount > 0)
            {
                double baseScore = string.Equals(strat, "AdaptiveComponent", StringComparison.OrdinalIgnoreCase) ? 85.0 : 80.0;
                eval.CompatibilityScore = Math.Round(ratio * baseScore, 1);
            }
            else
            {
                eval.CompatibilityScore = 0.0;
            }

            eval.FailureReasons = reasonCounts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} ({kv.Value}x)").ToList();
            eval.Warnings = warnCounts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} ({kv.Value}x)").ToList();
            eval.RecommendedFallback = fallbackCounts.Count > 0
                ? fallbackCounts.OrderByDescending(kv => kv.Value).First().Key
                : "DirectShape";
            eval.RecommendedStrategy = RecommendBestStrategy(items, currentCategory);
            eval.IsMixedGeometry = eval.BucketCounts.Count > 1;
            return eval;
        }

        public static List<BridgeGeometryBucket> SplitMixedGeometryBuckets(string layerName, IReadOnlyList<BridgeManifestItem>? items)
        {
            var result = new List<BridgeGeometryBucket>();
            if (items == null || items.Count == 0) return result;

            var groups = new Dictionary<string, BridgeGeometryBucket>(StringComparer.OrdinalIgnoreCase);
            foreach (BridgeManifestItem item in items)
            {
                (string bk, string bl) = ClassifyGeometryBucket(item);
                if (!groups.TryGetValue(bk, out BridgeGeometryBucket? bucket))
                {
                    bucket = new BridgeGeometryBucket
                    {
                        BucketKey = bk,
                        BucketLabel = bl,
                        VirtualLayerName = $"{layerName} [{bl}]"
                    };
                    groups[bk] = bucket;
                }
                bucket.Items.Add(item);
            }

            if (groups.Count <= 1)
            {
                BridgeGeometryBucket only = groups.Values.First();
                only.VirtualLayerName = layerName;
                result.Add(only);
                return result;
            }

            return groups.Values
                .OrderBy(b => BucketSortOrder.TryGetValue(b.BucketKey, out int ord) ? ord : 99)
                .ThenBy(b => b.BucketLabel, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static BridgeSyncEvaluation EvaluateSyncStates(
            IReadOnlyList<BridgeManifestItem>? items,
            IReadOnlyDictionary<string, string>? existingRevitHashesByGuid)
        {
            var res = new BridgeSyncEvaluation();
            var seenGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (items != null)
            {
                foreach (BridgeManifestItem item in items)
                {
                    string guid = (item.RhinoGuid ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(guid))
                        guid = !string.IsNullOrWhiteSpace(item.BimSyncId) ? item.BimSyncId : Guid.NewGuid().ToString("N");
                    seenGuids.Add(guid);

                    if (existingRevitHashesByGuid == null || !existingRevitHashesByGuid.TryGetValue(guid, out string? existingHash))
                    {
                        res.StatesByGuid[guid] = "CREATE";
                        res.CreateCount++;
                    }
                    else if (!string.IsNullOrWhiteSpace(item.GeoHash) &&
                             string.Equals(existingHash, item.GeoHash, StringComparison.Ordinal))
                    {
                        res.StatesByGuid[guid] = "SKIP_UNCHANGED";
                        res.SkipUnchangedCount++;
                    }
                    else
                    {
                        res.StatesByGuid[guid] = "UPDATE_MODIFIED";
                        res.UpdateCount++;
                    }
                }
            }

            if (existingRevitHashesByGuid != null)
            {
                foreach (string revGuid in existingRevitHashesByGuid.Keys)
                {
                    if (!seenGuids.Contains(revGuid))
                        res.MissingInRhinoGuids.Add(revGuid);
                }
            }

            return res;
        }
    }
}
