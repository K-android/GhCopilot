#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace GhCopilot.Core.Host
{
    /// <summary>
    /// Live in-process .NET assembly reflector (lightweight on-demand alternative to static dll2llm dumps).
    /// Queries loaded RevitAPI / RhinoCommon / Grasshopper / plugin assemblies so agents never hallucinate
    /// version-specific signatures, properties, or enums across Revit 2023-2026 or Rhino 7/8/9.
    /// </summary>
    public static class DotNetApiReflector
    {
        private static readonly Regex AttrMissingRegex = new Regex(
            @"'([A-Za-z_][A-Za-z0-9_]*)'\s+object\s+has\s+no\s+attribute\s+'([A-Za-z_][A-Za-z0-9_]*)'",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex NoMethodMatchRegex = new Regex(
            @"No\s+method\s+matches\s+given\s+arguments\s+for\s+([A-Za-z_][A-Za-z0-9_\.]*)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex TypeErrorMethodRegex = new Regex(
            @"(?:TypeError|AttributeError)\s*:\s*(?:type\s+object\s+'([A-Za-z_][A-Za-z0-9_]*)'|([A-Za-z_][A-Za-z0-9_\.]*)\(\))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Reflects loaded assemblies for exact or matching type names / Type.Member queries.
        /// </summary>
        public static string LookupSymbols(
            string query,
            IEnumerable<string>? assemblyPrefixes = null,
            int maxTypes = 5,
            int maxMembersPerType = 16)
        {
            string raw = (query ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(raw))
                return "Provide a type or member query (e.g. 'Wall.Create', 'ElementId', or 'Brep.CreateBooleanDifference').";

            string typeQuery = raw;
            string? memberFilter = null;
            int dot = raw.LastIndexOf('.');
            if (dot > 0 && dot < raw.Length - 1)
            {
                typeQuery = raw.Substring(0, dot).Trim();
                memberFilter = raw.Substring(dot + 1).Trim();
            }

            // Support namespace-qualified inputs like Autodesk.Revit.DB.Wall -> Wall
            int nsDot = typeQuery.LastIndexOf('.');
            string shortTypeQuery = nsDot > 0 && nsDot < typeQuery.Length - 1
                ? typeQuery.Substring(nsDot + 1)
                : typeQuery;

            List<Assembly> targetAssemblies = SelectTargetAssemblies(assemblyPrefixes);
            var matchedTypes = new List<Type>();

            foreach (Assembly asm in targetAssemblies)
            {
                foreach (Type t in SafeGetTypes(asm))
                {
                    if (!t.IsPublic && !t.IsNestedPublic) continue;
                    string fullName = t.FullName ?? t.Name;
                    if (string.Equals(t.Name, typeQuery, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(t.Name, shortTypeQuery, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(fullName, typeQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedTypes.Insert(0, t);
                    }
                    else if (t.Name.IndexOf(shortTypeQuery, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        matchedTypes.Add(t);
                    }
                }
            }

            if (matchedTypes.Count == 0 && !string.IsNullOrEmpty(memberFilter))
            {
                // Fallback: treat raw query as a full namespace-qualified type without member filter
                foreach (Assembly asm in targetAssemblies)
                {
                    foreach (Type t in SafeGetTypes(asm))
                    {
                        if (!t.IsPublic && !t.IsNestedPublic) continue;
                        if (string.Equals(t.FullName, raw, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedTypes.Add(t);
                            memberFilter = null;
                        }
                    }
                }
            }

            if (matchedTypes.Count == 0)
                return $"No loaded public .NET types matched '{raw}'.";

            var sb = new StringBuilder();
            int emitted = 0;
            foreach (Type t in matchedTypes.Distinct())
            {
                if (emitted >= Math.Max(1, maxTypes)) break;
                emitted++;
                AppendTypeSummary(sb, t, memberFilter, Math.Max(4, maxMembersPerType));
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// Extracts failing type/method symbols from Python exceptions and reflects real loaded signatures.
        /// </summary>
        public static string TryBuildErrorReflectionHint(
            string? errorMessage,
            IEnumerable<string>? assemblyPrefixes = null)
        {
            if (string.IsNullOrWhiteSpace(errorMessage))
                return string.Empty;

            var queries = new List<string>();

            foreach (Match m in AttrMissingRegex.Matches(errorMessage))
            {
                string typeName = m.Groups[1].Value;
                string memberName = m.Groups[2].Value;
                if (!string.IsNullOrWhiteSpace(typeName))
                {
                    queries.Add(typeName);
                    if (!string.IsNullOrWhiteSpace(memberName))
                        queries.Add($"{typeName}.{memberName}");
                }
            }

            foreach (Match m in NoMethodMatchRegex.Matches(errorMessage))
            {
                string sym = m.Groups[1].Value;
                if (!string.IsNullOrWhiteSpace(sym))
                    queries.Add(sym);
            }

            foreach (Match m in TypeErrorMethodRegex.Matches(errorMessage))
            {
                string sym = !string.IsNullOrWhiteSpace(m.Groups[1].Value) ? m.Groups[1].Value : m.Groups[2].Value;
                if (!string.IsNullOrWhiteSpace(sym))
                    queries.Add(sym);
            }

            if (queries.Count == 0)
                return string.Empty;

            var chunks = new List<string>();
            foreach (string q in queries.Distinct(StringComparer.OrdinalIgnoreCase).Take(2))
            {
                string found = LookupSymbols(q, assemblyPrefixes, maxTypes: 2, maxMembersPerType: 10);
                if (!found.StartsWith("No loaded public", StringComparison.OrdinalIgnoreCase))
                    chunks.Add(found);
            }

            if (chunks.Count == 0)
                return string.Empty;

            return "LIVE .NET API REFLECTION HINT:\n" + string.Join("\n", chunks);
        }

        private static List<Assembly> SelectTargetAssemblies(IEnumerable<string>? assemblyPrefixes)
        {
            var all = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic)
                .ToList();

            if (assemblyPrefixes == null)
                return all;

            var prefixes = assemblyPrefixes
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim())
                .ToList();
            if (prefixes.Count == 0)
                return all;

            var filtered = all.Where(a =>
            {
                string? name = a.GetName().Name;
                if (string.IsNullOrWhiteSpace(name)) return false;
                return prefixes.Any(p => name!.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0);
            }).ToList();

            return filtered.Count > 0 ? filtered : all;
        }

        private static IEnumerable<Type> SafeGetTypes(Assembly asm)
        {
            try
            {
                return asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.Where(t => t != null)!;
            }
            catch
            {
                return Array.Empty<Type>();
            }
        }

        private static void AppendTypeSummary(StringBuilder sb, Type t, string? memberFilter, int maxMembers)
        {
            string kind = t.IsEnum ? "enum" : (t.IsInterface ? "interface" : (t.IsValueType ? "struct" : "class"));
            sb.AppendLine($"[{kind}] {t.FullName ?? t.Name} ({t.Assembly.GetName().Name})");

            if (t.IsEnum)
            {
                string[] names = Enum.GetNames(t);
                var shown = string.IsNullOrWhiteSpace(memberFilter)
                    ? names.Take(maxMembers)
                    : names.Where(n => n.IndexOf(memberFilter!, StringComparison.OrdinalIgnoreCase) >= 0).Take(maxMembers);
                sb.AppendLine("  values: " + string.Join(", ", shown));
                return;
            }

            int count = 0;
            if (string.IsNullOrWhiteSpace(memberFilter))
            {
                foreach (ConstructorInfo ctor in t.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Take(4))
                {
                    if (count >= maxMembers) break;
                    sb.AppendLine($"  ctor {t.Name}({FormatParams(ctor.GetParameters())})");
                    count++;
                }
            }

            PropertyInfo[] props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            if (props.Length == 0)
                props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);

            foreach (PropertyInfo p in props.Where(p => MatchMember(p.Name, memberFilter)).Take(Math.Max(2, maxMembers - count)))
            {
                if (count >= maxMembers) break;
                string acc = (p.CanRead && p.CanWrite) ? "get/set" : (p.CanRead ? "get" : "set");
                sb.AppendLine($"  prop {FormatTypeName(p.PropertyType)} {p.Name} [{acc}]");
                count++;
            }

            MethodInfo[] methods = t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            if (methods.Length == 0)
                methods = t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);

            foreach (MethodInfo m in methods
                .Where(m => !m.IsSpecialName && MatchMember(m.Name, memberFilter)))
            {
                if (count >= maxMembers) break;
                string prefix = m.IsStatic ? "static " : string.Empty;
                sb.AppendLine($"  {prefix}{FormatTypeName(m.ReturnType)} {m.Name}({FormatParams(m.GetParameters())})");
                count++;
            }
        }

        private static bool MatchMember(string name, string? filter)
        {
            if (string.IsNullOrWhiteSpace(filter)) return true;
            return name.IndexOf(filter!.Trim(), StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string FormatParams(ParameterInfo[] ps)
        {
            return string.Join(", ", ps.Select(p => $"{FormatTypeName(p.ParameterType)} {p.Name}"));
        }

        private static string FormatTypeName(Type t)
        {
            if (t == typeof(void)) return "void";
            if (t == typeof(int)) return "int";
            if (t == typeof(long)) return "long";
            if (t == typeof(double)) return "double";
            if (t == typeof(float)) return "float";
            if (t == typeof(bool)) return "bool";
            if (t == typeof(string)) return "string";
            if (t.IsByRef) return FormatTypeName(t.GetElementType()!) + "&";
            if (t.IsArray) return FormatTypeName(t.GetElementType()!) + "[]";
            if (t.IsGenericType)
            {
                string rawName = t.Name;
                int tick = rawName.IndexOf('`');
                if (tick > 0) rawName = rawName.Substring(0, tick);
                string args = string.Join(", ", t.GetGenericArguments().Select(FormatTypeName));
                return $"{rawName}<{args}>";
            }
            return t.Name;
        }
    }
}
