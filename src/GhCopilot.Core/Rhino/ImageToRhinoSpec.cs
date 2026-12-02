using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GhCopilot.Core.Rhino
{
    public sealed class ImageBlockoutComponent
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = "box";

        [JsonPropertyName("parent")]
        public string? Parent { get; set; }

        [JsonPropertyName("layer")]
        public string? Layer { get; set; }

        [JsonPropertyName("color")]
        public int[]? Color { get; set; }

        [JsonPropertyName("origin")]
        public double[]? Origin { get; set; }

        [JsonPropertyName("center")]
        public double[]? Center { get; set; }

        [JsonPropertyName("size")]
        public double[]? Size { get; set; }

        [JsonPropertyName("radius")]
        public double? Radius { get; set; }

        [JsonPropertyName("radius2")]
        public double? Radius2 { get; set; }

        [JsonPropertyName("height")]
        public double? Height { get; set; }

        [JsonPropertyName("normal")]
        public double[]? Normal { get; set; }

        [JsonPropertyName("rotationDeg")]
        public double? RotationDeg { get; set; }

        [JsonPropertyName("rotationAxis")]
        public double[]? RotationAxis { get; set; }

        [JsonPropertyName("points")]
        public List<double[]>? Points { get; set; }

        [JsonPropertyName("capped")]
        public bool? Capped { get; set; }
    }

    public sealed class ImageBlockoutSpec
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = "ObjectBlockout";

        [JsonPropertyName("units")]
        public string Units { get; set; } = "Meters";

        [JsonPropertyName("dimensionMode")]
        public string DimensionMode { get; set; } = "proportional_proxy";

        [JsonPropertyName("targetMaxDimension")]
        public double TargetMaxDimension { get; set; } = 10.0;

        [JsonPropertyName("notes")]
        public string? Notes { get; set; }

        [JsonPropertyName("components")]
        public List<ImageBlockoutComponent> Components { get; set; } = new List<ImageBlockoutComponent>();
    }

    public sealed class ImageBlockoutValidationResult
    {
        public bool IsValid { get; set; }
        public ImageBlockoutSpec? Spec { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();
    }

    /// <summary>
    /// Validates structured primitive-blockout JSON specs derived from reference images.
    /// Supports editable box, cylinder, sphere, cone, and pipe primitives with absolute transforms.
    /// </summary>
    public static class ImageToRhinoSpecValidator
    {
        public const int MaxComponents = 200;

        private static readonly HashSet<string> SupportedKinds = new HashSet<string>(
            new[] { "box", "cylinder", "sphere", "cone", "pipe" },
            StringComparer.OrdinalIgnoreCase);

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        public static ImageBlockoutValidationResult Validate(string? specJson)
        {
            var result = new ImageBlockoutValidationResult();
            if (string.IsNullOrWhiteSpace(specJson))
            {
                result.Errors.Add("Spec JSON must not be empty.");
                return result;
            }

            ImageBlockoutSpec? spec;
            try
            {
                spec = JsonSerializer.Deserialize<ImageBlockoutSpec>(specJson!.Trim(), JsonOptions);
            }
            catch (Exception ex)
            {
                result.Errors.Add("Invalid image blockout spec JSON: " + ex.Message);
                return result;
            }

            if (spec == null)
            {
                result.Errors.Add("Spec deserialized to null.");
                return result;
            }

            if (string.IsNullOrWhiteSpace(spec.Name))
            {
                spec.Name = "ImageBlockout";
                result.Warnings.Add("Missing spec.name defaulted to 'ImageBlockout'.");
            }

            if (spec.Components == null || spec.Components.Count == 0)
            {
                result.Errors.Add("Spec must include at least one component.");
                return result;
            }

            if (spec.Components.Count > MaxComponents)
            {
                result.Errors.Add($"Component count ({spec.Components.Count}) exceeds safety cap of {MaxComponents}.");
                return result;
            }

            if (double.IsNaN(spec.TargetMaxDimension) || double.IsInfinity(spec.TargetMaxDimension) || spec.TargetMaxDimension <= 0)
            {
                spec.TargetMaxDimension = 10.0;
            }

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < spec.Components.Count; i++)
            {
                ImageBlockoutComponent comp = spec.Components[i];
                if (comp == null)
                {
                    result.Errors.Add($"Component at index {i} is null.");
                    continue;
                }

                string id = (comp.Id ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(id))
                {
                    result.Errors.Add($"Component[{i}] must define a non-empty 'id'.");
                    continue;
                }

                if (!seenIds.Add(id))
                {
                    result.Errors.Add($"Duplicate component id '{id}'.");
                    continue;
                }

                string kind = (comp.Kind ?? string.Empty).Trim().ToLowerInvariant();
                if (!SupportedKinds.Contains(kind))
                {
                    result.Errors.Add($"Component '{id}' has unsupported kind '{comp.Kind}'. Allowed: box, cylinder, sphere, cone, pipe.");
                    continue;
                }

                double[]? pos = comp.Origin ?? comp.Center;
                if (pos != null && !IsValidVec3(pos))
                {
                    result.Errors.Add($"Component '{id}' has invalid 3D origin/center coordinates.");
                    continue;
                }

                if (comp.Normal != null && !IsValidNonZeroVec3(comp.Normal))
                {
                    result.Errors.Add($"Component '{id}' has zero or non-finite normal vector.");
                    continue;
                }

                if (comp.RotationAxis != null && !IsValidNonZeroVec3(comp.RotationAxis))
                {
                    result.Errors.Add($"Component '{id}' has invalid rotationAxis.");
                    continue;
                }

                if (comp.RotationDeg.HasValue && (double.IsNaN(comp.RotationDeg.Value) || double.IsInfinity(comp.RotationDeg.Value)))
                {
                    result.Errors.Add($"Component '{id}' has non-finite rotationDeg.");
                    continue;
                }

                switch (kind)
                {
                    case "box":
                        if (comp.Size == null || comp.Size.Length < 3 ||
                            !IsPositiveFinite(comp.Size[0]) || !IsPositiveFinite(comp.Size[1]) || !IsPositiveFinite(comp.Size[2]))
                        {
                            result.Errors.Add($"Box component '{id}' requires size [width, depth, height] > 0.");
                        }
                        break;

                    case "cylinder":
                    case "cone":
                        if (!comp.Radius.HasValue || !IsPositiveFinite(comp.Radius.Value) ||
                            !comp.Height.HasValue || !IsPositiveFinite(comp.Height.Value))
                        {
                            result.Errors.Add($"Component '{id}' ({kind}) requires positive radius and height.");
                        }
                        break;

                    case "sphere":
                        if (!comp.Radius.HasValue || !IsPositiveFinite(comp.Radius.Value))
                        {
                            result.Errors.Add($"Sphere component '{id}' requires positive radius.");
                        }
                        break;

                    case "pipe":
                        if (!comp.Radius.HasValue || !IsPositiveFinite(comp.Radius.Value))
                        {
                            result.Errors.Add($"Pipe component '{id}' requires positive radius.");
                        }
                        else if (comp.Points == null || comp.Points.Count < 2 || comp.Points.Any(p => !IsValidVec3(p)))
                        {
                            result.Errors.Add($"Pipe component '{id}' requires at least 2 valid 3D points.");
                        }
                        break;
                }
            }

            result.Spec = spec;
            result.IsValid = result.Errors.Count == 0;
            return result;
        }

        private static bool IsPositiveFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v) && v > 0.0;

        private static bool IsValidVec3(double[]? v) =>
            v != null && v.Length >= 3 &&
            !double.IsNaN(v[0]) && !double.IsInfinity(v[0]) &&
            !double.IsNaN(v[1]) && !double.IsInfinity(v[1]) &&
            !double.IsNaN(v[2]) && !double.IsInfinity(v[2]);

        private static bool IsValidNonZeroVec3(double[]? v)
        {
            if (!IsValidVec3(v)) return false;
            double magSq = v![0] * v[0] + v[1] * v[1] + v[2] * v[2];
            return magSq > 1e-12;
        }
    }

    /// <summary>
    /// Compiles a validated ImageBlockoutSpec into a deterministic RhinoActionPlan.
    /// </summary>
    public static class ImageToRhinoSpecCompiler
    {
        public static RhinoActionPlan ToRhinoActionPlan(ImageBlockoutSpec spec)
        {
            if (spec == null) throw new ArgumentNullException(nameof(spec));

            string safeSpecName = SanitizeSegment(spec.Name, "ImageBlockout");
            string rootLayer = "ImageBlockout::" + safeSpecName;
            var ops = new List<RhinoActionOp>
            {
                new RhinoActionOp
                {
                    Op = "create_layer",
                    Layer = rootLayer,
                    Visible = true
                }
            };

            var createdLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootLayer };
            for (int i = 0; i < spec.Components.Count; i++)
            {
                ImageBlockoutComponent c = spec.Components[i];
                string compName = string.IsNullOrWhiteSpace(c.Name) ? c.Id.Trim() : c.Name!.Trim();
                string layerName = string.IsNullOrWhiteSpace(c.Layer)
                    ? rootLayer
                    : (c.Layer!.IndexOf("::", StringComparison.Ordinal) >= 0 ? c.Layer.Trim() : rootLayer + "::" + c.Layer.Trim());

                if (createdLayers.Add(layerName))
                {
                    ops.Add(new RhinoActionOp
                    {
                        Op = "create_layer",
                        Layer = layerName,
                        Color = SanitizeRgb(c.Color),
                        Visible = true
                    });
                }

                string kind = (c.Kind ?? "box").Trim().ToLowerInvariant();
                double[] pos = c.Origin ?? c.Center ?? new[] { 0.0, 0.0, 0.0 };
                double[] anchor = new[] { pos[0], pos[1], pos[2] };
                int[]? rgb = SanitizeRgb(c.Color);

                if (kind == "box")
                {
                    ops.Add(new RhinoActionOp
                    {
                        Op = "add_box",
                        Name = compName,
                        Layer = layerName,
                        Color = rgb,
                        Origin = anchor,
                        Width = c.Size![0],
                        Depth = c.Size[1],
                        Height = c.Size[2],
                        Centered = true,
                        AutoLayer = false
                    });
                }
                else if (kind == "cylinder")
                {
                    ops.Add(new RhinoActionOp
                    {
                        Op = "add_cylinder",
                        Name = compName,
                        Layer = layerName,
                        Color = rgb,
                        Origin = anchor,
                        Radius = c.Radius,
                        Height = c.Height,
                        Normal = c.Normal,
                        Capped = c.Capped ?? true,
                        AutoLayer = false
                    });
                }
                else if (kind == "cone")
                {
                    ops.Add(new RhinoActionOp
                    {
                        Op = "add_cone",
                        Name = compName,
                        Layer = layerName,
                        Color = rgb,
                        Origin = anchor,
                        Radius = c.Radius,
                        Height = c.Height,
                        Normal = c.Normal,
                        Capped = c.Capped ?? true,
                        AutoLayer = false
                    });
                }
                else if (kind == "sphere")
                {
                    ops.Add(new RhinoActionOp
                    {
                        Op = "add_sphere",
                        Name = compName,
                        Layer = layerName,
                        Color = rgb,
                        Center = anchor,
                        Radius = c.Radius,
                        AutoLayer = false
                    });
                }
                else if (kind == "pipe")
                {
                    string railTempName = compName + "_rail";
                    ops.Add(new RhinoActionOp
                    {
                        Op = "add_polyline",
                        Name = railTempName,
                        Layer = layerName,
                        Points = c.Points,
                        Closed = false,
                        Smooth = false,
                        AutoLayer = false
                    });
                    ops.Add(new RhinoActionOp
                    {
                        Op = "pipe",
                        Target = "last_created",
                        Name = compName,
                        Layer = layerName,
                        Color = rgb,
                        Radius = c.Radius,
                        Radius2 = c.Radius2,
                        CapMode = (c.Capped ?? true) ? "flat" : "none",
                        AutoLayer = false
                    });
                    ops.Add(new RhinoActionOp
                    {
                        Op = "delete",
                        Target = "name:" + railTempName
                    });
                }

                if (c.RotationDeg.HasValue && Math.Abs(c.RotationDeg.Value) > 1e-6)
                {
                    ops.Add(new RhinoActionOp
                    {
                        Op = "rotate",
                        Target = "last_created",
                        Center = anchor,
                        Axis = c.RotationAxis ?? new[] { 0.0, 0.0, 1.0 },
                        AngleDegrees = c.RotationDeg.Value
                    });
                }

                ops.Add(new RhinoActionOp
                {
                    Op = "set_user_text",
                    Target = "last_created",
                    UserTextKey = "ImageSpec_Id",
                    UserTextValue = c.Id.Trim()
                });

                if (!string.IsNullOrWhiteSpace(c.Parent))
                {
                    ops.Add(new RhinoActionOp
                    {
                        Op = "set_user_text",
                        Target = "last_created",
                        UserTextKey = "ImageSpec_Parent",
                        UserTextValue = c.Parent!.Trim()
                    });
                }
            }

            ops.Add(new RhinoActionOp
            {
                Op = "zoom",
                Scope = "extents"
            });

            return new RhinoActionPlan
            {
                Explanation = string.Format(
                    CultureInfo.InvariantCulture,
                    "Built editable '{0}' blockout ({1} component(s), mode={2}) from image spec.",
                    safeSpecName,
                    spec.Components.Count,
                    string.IsNullOrWhiteSpace(spec.DimensionMode) ? "proportional_proxy" : spec.DimensionMode),
                Ops = ops
            };
        }

        private static int[]? SanitizeRgb(int[]? rgb)
        {
            if (rgb == null || rgb.Length < 3) return null;
            return new[]
            {
                Math.Max(0, Math.Min(255, rgb[0])),
                Math.Max(0, Math.Min(255, rgb[1])),
                Math.Max(0, Math.Min(255, rgb[2]))
            };
        }

        private static string SanitizeSegment(string? raw, string fallback)
        {
            string s = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(s)) return fallback;
            var chars = s.Where(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == ' ').ToArray();
            string cleaned = new string(chars).Trim();
            return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
        }
    }
}
