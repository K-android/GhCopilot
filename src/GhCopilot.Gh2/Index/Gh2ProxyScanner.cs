using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using GhCopilot.Core;
using GhCopilot.Core.Index;
using Grasshopper2.Components;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.Parameters;
using Grasshopper2.UI;

namespace GhCopilot.Gh2.Index
{
    /// <summary>
    /// Scans all loaded Grasshopper 2 plugins and document object types via <see cref="PluginServer"/>,
    /// building hydrated <see cref="ComponentRecord"/> entries and a fast Type lookup map for spawning.
    /// </summary>
    public static class Gh2ProxyScanner
    {
        private static readonly ConcurrentDictionary<Guid, Type> TypeByGuid = new ConcurrentDictionary<Guid, Type>();

        public static string GetDefaultGh2CacheFilePath()
        {
            return Path.Combine(IndexStore.GetDefaultDataDirectory(), "gh2-component-index.json");
        }

        public static string GetDefaultGh2DumpFilePath()
        {
            return Path.Combine(IndexStore.GetDefaultDataDirectory(), "gh2-component-index-dump.json");
        }

        public static string BuildCurrentSessionCacheKey()
        {
            var sb = new StringBuilder();
            sb.Append("gh2|").Append(PluginConstants.Version);
            try
            {
                Plugins plugins = PluginServer.State;
                sb.Append('|').Append(plugins.LoadedCount);
                foreach (Plugin plugin in plugins.LoadedPlugins.OrderBy(p => p.Id))
                {
                    sb.Append('|').Append(plugin.Id).Append(':').Append(plugin.Version);
                }
            }
            catch (Exception)
            {
                // Ignore transient plugin enumeration errors.
            }

            return sb.ToString();
        }

        public static bool TryResolveType(Guid guid, out Type? type)
        {
            return TypeByGuid.TryGetValue(guid, out type);
        }

        public static List<ComponentRecord> ScanCurrentSession()
        {
            var records = new List<ComponentRecord>();
            var usedShortIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Plugins state = PluginServer.State;
            IEnumerable<Plugin> loadedPlugins = state.LoadedPlugins ?? Array.Empty<Plugin>();

            var candidates = new List<(Plugin Plugin, Type ObjType, IDocumentObject Sample, Guid DeterministicGuid)>();

            foreach (Plugin plugin in loadedPlugins)
            {
                if (plugin is null) continue;

                IEnumerable<Type> objTypes;
                try
                {
                    objTypes = plugin.PluginDocumentObjectTypes ?? Array.Empty<Type>();
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (Type t in objTypes)
                {
                    if (t is null || t.IsAbstract || t.IsInterface || t.IsGenericTypeDefinition || !t.IsPublic)
                    {
                        continue;
                    }

                    if (!typeof(IDocumentObject).IsAssignableFrom(t))
                    {
                        continue;
                    }

                    ConstructorInfo? ctor = t.GetConstructor(Type.EmptyTypes);
                    if (ctor is null)
                    {
                        continue;
                    }

                    try
                    {
                        if (Activator.CreateInstance(t) is IDocumentObject sample)
                        {
                            Guid detGuid = t.GUID != Guid.Empty ? t.GUID : CreateDeterministicGuid(t.FullName ?? t.Name);
                            TypeByGuid[detGuid] = t;
                            candidates.Add((plugin, t, sample, detGuid));
                        }
                    }
                    catch (Exception)
                    {
                        // Skip objects whose parameterless ctor requires active UI/canvas state.
                    }
                }
            }

            candidates.Sort((a, b) =>
            {
                int cmp = string.Compare(a.Sample.Nomen.Name, b.Sample.Nomen.Name, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
                return a.DeterministicGuid.CompareTo(b.DeterministicGuid);
            });

            int counter = 1;
            foreach ((Plugin plugin, Type objType, IDocumentObject sample, Guid detGuid) in candidates)
            {
                string shortId;
                do
                {
                    shortId = "g" + counter.ToString("D4");
                    counter++;
                }
                while (!usedShortIds.Add(shortId));

                Nomen nomen = sample.Nomen;
                string name = !string.IsNullOrWhiteSpace(nomen.Name) ? nomen.Name.Trim() : objType.Name;
                string category = !string.IsNullOrWhiteSpace(nomen.Chapter) ? nomen.Chapter.Trim() : plugin.Name;
                string subCategory = !string.IsNullOrWhiteSpace(nomen.Section) ? nomen.Section.Trim() : string.Empty;
                bool isCore = plugin is GrasshopperCorePlugin;

                var inputs = new List<ParamRecord>();
                var outputs = new List<ParamRecord>();
                bool isStandaloneParam = false;

                if (sample is Component comp)
                {
                    ComponentParameters prms = comp.Parameters;
                    for (int i = 0; i < prms.InputCount; i++)
                    {
                        IParameter p = prms.Input(i);
                        inputs.Add(CreateParamRecord(p, "in" + i));
                    }

                    for (int i = 0; i < prms.OutputCount; i++)
                    {
                        IParameter p = prms.Output(i);
                        outputs.Add(CreateParamRecord(p, "out" + i));
                    }
                }
                else if (sample is IParameter standalone)
                {
                    isStandaloneParam = true;
                    ParamRecord selfRec = CreateParamRecord(standalone, name);
                    outputs.Add(selfRec);
                }

                records.Add(new ComponentRecord
                {
                    ShortId = shortId,
                    ComponentGuid = detGuid,
                    Name = name,
                    NickName = name,
                    Category = category,
                    SubCategory = subCategory,
                    Description = nomen.Info ?? string.Empty,
                    Source = isCore ? "native" : "plugin",
                    LibraryName = plugin.Name ?? string.Empty,
                    IsCompany = false,
                    IsStandaloneParam = isStandaloneParam,
                    IsHydrated = true,
                    Inputs = inputs,
                    Outputs = outputs
                });
            }

            return records;
        }

        private static ParamRecord CreateParamRecord(IParameter param, string fallbackName)
        {
            string pname = !string.IsNullOrWhiteSpace(param.Nomen.Name)
                ? param.Nomen.Name
                : (!string.IsNullOrWhiteSpace(param.FallbackName) ? param.FallbackName : fallbackName);
            string typeName = param.TypeFlavour.ToString();
            string access = param.Access.ToString().ToLowerInvariant();
            bool optional = param.Requirement == Requirement.MayBeMissing;

            return new ParamRecord
            {
                Name = pname,
                NickName = pname,
                TypeName = typeName,
                Access = access,
                Optional = optional
            };
        }

        private static Guid CreateDeterministicGuid(string key)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("GH2:" + key));
            byte[] guidBytes = new byte[16];
            Array.Copy(hash, guidBytes, 16);
            return new Guid(guidBytes);
        }
    }
}
