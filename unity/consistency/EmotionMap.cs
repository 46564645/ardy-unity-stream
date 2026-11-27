using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Data model and loader for emotion_map.json: the lookup table from
    /// emotion dimension → manifest expression preset.
    /// Each dimension may declare per-actor fallbacks: { "b": "expr_hmmm" } —
    /// used when that actor is not licensed for the primary expression
    /// (a null fallback means: this actor shows no expression for the emotion).
    /// Pure data class, no MonoBehaviour dependency.
    /// </summary>
    public class EmotionMap
    {
        public class Entry
        {
            /// <summary>Target manifest param id; null/empty = this emotion maps to no expression.</summary>
            public string Expr;
            /// <summary>Intensity conversion factor, multiplied onto the emotion strength.</summary>
            public float Scale = 1f;
            /// <summary>Same emotion, several compatible subtle expressions (manifest ids) — rotated by variation counter.</summary>
            public readonly List<string> Variants = new List<string>();
            /// <summary>Actor → substitute param id (a null value means the actor maps to nothing).</summary>
            public readonly Dictionary<string, string> Fallback = new Dictionary<string, string>();
        }

        public int Version;
        public readonly Dictionary<string, Entry> Map = new Dictionary<string, Entry>();

        public static EmotionMap Load(string path)
        {
            if (!File.Exists(path))
            {
                Debug.LogError("[EmotionMap] File not found: " + path);
                return null;
            }

            JObject root;
            try
            {
                root = JObject.Parse(File.ReadAllText(path));
            }
            catch (System.Exception e)
            {
                Debug.LogError("[EmotionMap] Parse failed: " + e.Message);
                return null;
            }

            EmotionMap map = new EmotionMap();
            map.Version = (int)(root["version"] ?? 1);

            JObject entries = root["map"] as JObject;
            if (entries != null)
            {
                foreach (JProperty property in entries.Properties())
                {
                    JObject obj = property.Value as JObject;
                    if (obj == null)
                        continue;

                    Entry entry = new Entry
                    {
                        Expr = obj["expr"] != null && obj["expr"].Type != JTokenType.Null
                            ? (string)obj["expr"] : null,
                        Scale = obj["scale"] != null ? (float)obj["scale"] : 1f
                    };

                    JObject fallback = obj["fallback"] as JObject;
                    JArray variants = obj["variants"] as JArray;
                    if (variants != null)
                        foreach (JToken variant in variants)
                            if (!string.IsNullOrEmpty((string)variant)) entry.Variants.Add((string)variant);
                    if (fallback != null)
                    {
                        foreach (JProperty fb in fallback.Properties())
                        {
                            entry.Fallback[fb.Name.Trim().ToLowerInvariant()] =
                                fb.Value.Type == JTokenType.Null ? null : (string)fb.Value;
                        }
                    }

                    map.Map[property.Name] = entry;
                }
            }

            return map;
        }

        /// <summary>Look up an emotion's mapping; actor hits in fallback return the substitute (explicit null = drop).</summary>
        public Entry Find(string emotionKey, string actor, int variation = 0)
        {
            Entry entry;
            if (!Map.TryGetValue(emotionKey ?? string.Empty, out entry))
                return null;

            string actorKey = (actor ?? string.Empty).Trim().ToLowerInvariant();
            string fallbackExpr;
            if (actorKey.Length > 0 && entry.Fallback.TryGetValue(actorKey, out fallbackExpr))
            {
                Entry resolved = new Entry { Expr = fallbackExpr, Scale = entry.Scale };
                return resolved;
            }

            if (entry.Variants.Count == 0) return entry;
            return new Entry
            {
                Expr = entry.Variants[(variation & int.MaxValue) % entry.Variants.Count],
                Scale = entry.Scale
            };
        }
    }
}
