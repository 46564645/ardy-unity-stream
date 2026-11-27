using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Data model and loader for personality.json: one file holds multiple personality profiles.
    /// A personality = a persistent baseline expression + per-emotion gains + an action
    /// whitelist + voice habits.
    ///
    /// Personalities are the control surface of the consistency layer: the same LLM
    /// emotion vector produces visibly different voice/face/body behavior under
    /// different profiles, because gains reshape the vector before it fans out.
    /// </summary>
    public class PersonalityConfig
    {
        public class Profile
        {
            public string Id = string.Empty;
            /// <summary>Persistent expression params (written to MorphArbiter.Idle), e.g. { "expr_cold": 0.4 }.</summary>
            public readonly Dictionary<string, float> Baseline = new Dictionary<string, float>();
            /// <summary>Optional substitute baseline for actor "b": entries only licensed to actor "a"
            /// get skipped on B, so B needs an equivalent replacement rather than nothing.</summary>
            public readonly Dictionary<string, float> BaselineB = new Dictionary<string, float>();
            /// <summary>Per-emotion-dimension gains (missing keys default to 1).</summary>
            public readonly Dictionary<string, float> Gain = new Dictionary<string, float>();
            /// <summary>Action ids this personality allows; empty = unrestricted.</summary>
            public readonly List<string> AllowedActions = new List<string>();
            /// <summary>Speech-rate multiplier.</summary>
            public float Rate = 1f;
            /// <summary>Pitch offset, -1..1.</summary>
            public float Pitch;
        }

        public int Version;
        public readonly List<Profile> Profiles = new List<Profile>();

        public Profile Find(string id)
        {
            for (int i = 0; i < Profiles.Count; i++)
            {
                if (string.Equals(Profiles[i].Id, id, System.StringComparison.OrdinalIgnoreCase))
                    return Profiles[i];
            }
            return null;
        }

        /// <summary>Empty personality: no baseline, all gains 1, unrestricted actions, normal voice.</summary>
        public static Profile Neutral()
        {
            return new Profile { Id = "neutral" };
        }

        public static PersonalityConfig Load(string path)
        {
            if (!File.Exists(path))
            {
                Debug.LogWarning("[PersonalityConfig] File not found (personality features disabled): " + path);
                return null;
            }

            JObject root;
            try
            {
                root = JObject.Parse(File.ReadAllText(path));
            }
            catch (System.Exception e)
            {
                Debug.LogError("[PersonalityConfig] Parse failed: " + e.Message);
                return null;
            }

            PersonalityConfig config = new PersonalityConfig();
            config.Version = (int)(root["version"] ?? 1);

            JArray list = root["profiles"] as JArray;
            if (list != null)
            {
                foreach (JToken token in list)
                {
                    JObject obj = token as JObject;
                    if (obj == null)
                        continue;
                    config.Profiles.Add(ParseProfile(obj));
                }
            }

            return config;
        }

        private static Profile ParseProfile(JObject obj)
        {
            Profile profile = new Profile();
            profile.Id = (string)obj["id"] ?? string.Empty;

            JObject baseline = obj["baseline"] as JObject;
            if (baseline != null)
                foreach (JProperty p in baseline.Properties())
                    profile.Baseline[p.Name] = p.Value.Type == JTokenType.Float || p.Value.Type == JTokenType.Integer
                        ? (float)p.Value : 0f;

            JObject baselineB = obj["baseline_b"] as JObject;
            if (baselineB != null)
                foreach (JProperty p in baselineB.Properties())
                    profile.BaselineB[p.Name] = p.Value.Type == JTokenType.Float || p.Value.Type == JTokenType.Integer
                        ? (float)p.Value : 0f;

            JObject gain = obj["gain"] as JObject;
            if (gain != null)
                foreach (JProperty p in gain.Properties())
                    profile.Gain[p.Name] = p.Value.Type == JTokenType.Float || p.Value.Type == JTokenType.Integer
                        ? (float)p.Value : 1f;

            JArray actions = obj["allowed_actions"] as JArray;
            if (actions != null)
                foreach (JToken a in actions)
                    profile.AllowedActions.Add((string)a);

            JObject voice = obj["voice"] as JObject;
            if (voice != null)
            {
                profile.Rate = voice["rate"] != null ? (float)voice["rate"] : 1f;
                profile.Pitch = voice["pitch"] != null ? (float)voice["pitch"] : 0f;
            }

            return profile;
        }
    }
}
