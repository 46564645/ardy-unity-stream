using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Data model and loader for param_manifest.json. Pure C#, no MonoBehaviour
    /// dependency, usable outside Unity.
    ///
    /// The manifest is the rig-independence layer: it declares named parameters
    /// ("expr_smile", "brow_raise", ...) and what each one actually drives on
    /// *this* rig — blendshapes, bones, materials, lights, camera or Animator
    /// parameters. The consistency layer speaks in parameter ids; only the
    /// manifest knows the rig. Porting to a new character means writing a new
    /// manifest, not touching control code.
    /// </summary>
    public class ParamManifest
    {
        public int Version;
        public string Avatar;
        public string RendererName;
        public string RootName;
        public List<ParamDef> Parameters = new List<ParamDef>();

        private readonly Dictionary<string, ParamDef> m_ById = new Dictionary<string, ParamDef>();

        public static ParamManifest Load(string path)
        {
            if (!File.Exists(path))
            {
                Debug.LogError("[ParamManifest] File not found: " + path);
                return null;
            }

            JObject root = JObject.Parse(File.ReadAllText(path));
            ParamManifest manifest = new ParamManifest
            {
                Version = (int)(root["version"] ?? 1),
                Avatar = (string)root["avatar"] ?? string.Empty,
                RendererName = (string)root["renderer"] ?? string.Empty,
                RootName = (string)root["root"] ?? string.Empty
            };

            JArray list = root["parameters"] as JArray;
            if (list != null)
            {
                foreach (JToken token in list)
                    manifest.Add(ParseDef(token as JObject));
            }

            return manifest;
        }

        private static ParamDef ParseDef(JObject obj)
        {
            ParamDef def = new ParamDef
            {
                Id = (string)obj["id"] ?? string.Empty,
                Type = (string)obj["type"] ?? string.Empty,
                Comment = (string)obj["comment"] ?? string.Empty,
                Target = (string)obj["target"] ?? string.Empty,
                AnimatorParam = (string)obj["animatorParam"] ?? string.Empty
            };

            JArray range = obj["range"] as JArray;
            if (range != null && range.Count >= 2)
            {
                def.Min = (float)range[0];
                def.Max = (float)range[1];
            }
            else
            {
                def.Min = 0f;
                def.Max = 1f;
            }

            def.Default = obj["default"] != null ? (float)obj["default"] : 0f;
            def.MaxDelta = obj["maxDelta"] != null ? (float)obj["maxDelta"] : float.MaxValue;
            def.YawDegrees = obj["yawDegrees"] != null ? (float)obj["yawDegrees"] : 0f;
            def.HeightMeters = obj["heightMeters"] != null ? (float)obj["heightMeters"] : 0f;

            JArray requires = obj["requires"] as JArray;
            if (requires != null)
                foreach (JToken r in requires) def.Requires.Add((string)r);

            JArray actors = obj["actors"] as JArray;
            if (actors != null)
                foreach (JToken a in actors) def.Actors.Add((string)a);

            JArray targets = obj["targets"] as JArray;
            if (targets != null)
                foreach (JToken t in targets) def.Targets.Add(ParseTarget(t as JObject));

            def.ColorCool = ToColor(obj["colorCool"], new Color(0.72f, 0.82f, 1f));
            def.ColorWarm = ToColor(obj["colorWarm"], new Color(1f, 0.86f, 0.68f));
            def.ColorPale = ToColor(obj["colorPale"], new Color(1.06f, 1f, 0.96f));
            def.ColorDeep = ToColor(obj["colorDeep"], new Color(0.94f, 0.88f, 0.8f));

            return def;
        }

        private static ParamTarget ParseTarget(JObject obj)
        {
            return new ParamTarget
            {
                Morph = (string)obj["morph"] ?? string.Empty,
                Weight = obj["weight"] != null ? (float)obj["weight"] : 1f,
                Bone = (string)obj["bone"] ?? string.Empty,
                Axis = (string)obj["axis"] ?? string.Empty,
                Rotation = obj["rotation"] != null ? (float)obj["rotation"] : 0f,
                Factor = obj["factor"] != null ? (float)obj["factor"] : 0f,
                Material = (string)obj["material"] ?? string.Empty,
                Property = (string)obj["property"] ?? string.Empty
            };
        }

        private static Color ToColor(JToken token, Color fallback)
        {
            JArray arr = token as JArray;
            if (arr == null || arr.Count < 3) return fallback;
            return new Color((float)arr[0], (float)arr[1], (float)arr[2]);
        }

        public void Add(ParamDef def)
        {
            Parameters.Add(def);
            if (!string.IsNullOrEmpty(def.Id)) m_ById[def.Id] = def;
        }

        public ParamDef Find(string id)
        {
            ParamDef def;
            return m_ById.TryGetValue(id, out def) ? def : null;
        }
    }

    [Serializable]
    public class ParamDef
    {
        public string Id;
        public string Type;
        public string Comment;
        public float Min;
        public float Max;
        public float Default;
        public float MaxDelta;
        public List<string> Requires = new List<string>();
        public List<string> Actors = new List<string>();
        public List<ParamTarget> Targets = new List<ParamTarget>();

        public string Target;
        public string AnimatorParam;
        public float YawDegrees;
        public float HeightMeters;
        public Color ColorCool;
        public Color ColorWarm;
        public Color ColorPale;
        public Color ColorDeep;

        public bool IsReady
        {
            get { return Requires == null || Requires.Count == 0; }
        }

        public float Clamp(float value)
        {
            return Mathf.Clamp(value, Min, Max);
        }

        /// <summary>The offset from default is clamped by maxDelta — the character always stays recognizably itself.</summary>
        public float ClampDelta(float value)
        {
            float v = Clamp(value);
            return Mathf.Clamp(v, Default - MaxDelta, Default + MaxDelta);
        }
    }

    [Serializable]
    public class ParamTarget
    {
        public string Morph;
        public float Weight = 1f;
        public string Bone;
        public string Axis;
        public float Rotation;
        public float Factor;
        public string Material;
        public string Property;
    }
}
