using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Shared parser for the ARKit→rig blendshape mapping JSON.
    /// Input: the mapping JSON + the 52 ARKit channel names in frame-data order.
    /// Output: channel mappings, the debias set, and jaw configuration.
    ///
    /// The mapping file is what makes neural lip-sync rig-independent: the network
    /// speaks ARKit52, your rig speaks whatever it speaks — the map translates,
    /// including one-to-many fan-out, per-channel grouping (for toggling eyes/brow/
    /// mouth/jaw independently) and mean-debiasing of channels whose rest pose is
    /// not zero on the target rig.
    /// </summary>
    public static class ArkitBlendshapeMap
    {
        public class Entry
        {
            public int ArkitIndex;
            public string Shape;
            public string Group;
        }

        public class Jaw
        {
            public string Shape;
            public float Gain = 1f;
            public bool Debias = true;
            public int ArkitIndex = -1;
            public int[] CompIndex = new int[0];
            public float[] CompWeight = new float[0];
        }

        /// <summary>
        /// Parse the mapping file. names are the frame data's channel names (52 ARKit channels).
        /// </summary>
        public static void Parse(JObject map, string[] names,
            List<Entry> entries, HashSet<int> debiasIndices, Jaw jaw)
        {
            Dictionary<string, int> index = new Dictionary<string, int>();
            for (int i = 0; i < names.Length; i++)
                index[names[i]] = i;

            HashSet<string> debias = new HashSet<string>();
            JArray debiasArr = (JArray)map["debias"];
            if (debiasArr != null)
                foreach (JToken t in debiasArr)
                    debias.Add(t.Value<string>());

            foreach (JObject ch in (JArray)map["channels"])
            {
                string arkit = ch["arkit"].Value<string>();
                int i;
                if (!index.TryGetValue(arkit, out i))
                    continue;
                entries.Add(new Entry
                {
                    ArkitIndex = i,
                    Shape = ch["shape"] != null ? ch["shape"].Value<string>() : string.Empty,
                    Group = ch["group"] != null ? ch["group"].Value<string>() : "mouth",
                });
                if (debias.Contains(arkit))
                    debiasIndices.Add(i);
            }

            JToken jawToken = map["jaw"];
            jaw.Shape = jawToken != null && jawToken["shape"] != null ? jawToken["shape"].Value<string>() : null;
            jaw.Gain = jawToken != null && jawToken["gain"] != null ? jawToken["gain"].Value<float>() : 1f;
            jaw.Debias = jawToken == null || jawToken["debias"] == null || jawToken["debias"].Value<bool>();
            index.TryGetValue("jawOpen", out jaw.ArkitIndex);

            List<int> ci = new List<int>();
            List<float> cw = new List<float>();
            JArray comp = jawToken != null ? (JArray)jawToken["compensate"] : null;
            if (comp != null)
            {
                foreach (JObject c in comp)
                {
                    int i;
                    if (index.TryGetValue(c["channel"].Value<string>(), out i))
                    {
                        ci.Add(i);
                        cw.Add(c["weight"].Value<float>());
                    }
                }
            }
            jaw.CompIndex = ci.ToArray();
            jaw.CompWeight = cw.ToArray();
        }
    }
}
