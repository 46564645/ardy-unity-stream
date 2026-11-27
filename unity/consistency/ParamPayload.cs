using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace EmbodiedHuman
{
    /// <summary>
    /// Payload of the hidden JSON: slots are kept verbatim, params are validated
    /// and clamped against the manifest. Pure C#, no UnityEngine dependency.
    ///
    /// Parsing is deliberately forgiving. LLMs occasionally produce malformed output
    /// (emotion keys at top level, trailing garbage) — the salvage path recovers what
    /// it can instead of dropping the whole utterance's emotional content.
    /// </summary>
    public class ParamPayload
    {
        public JObject Slots;
        public readonly Dictionary<string, float> Params = new Dictionary<string, float>();
        /// <summary>Emotion vector (protocol v2): keys are a subset of EmotionSpec.Keys, values clamped to 0..1.</summary>
        public readonly Dictionary<string, float> Emotion = new Dictionary<string, float>();
        /// <summary>Action catalog id (protocol v2); null = this sentence specifies no action.</summary>
        public string Action;
        /// <summary>Interview-complete flag (interview protocols): the LLM sets true when material suffices.</summary>
        public bool Done;
        public readonly List<string> Dropped = new List<string>();

        /// <summary>
        /// Parse the JSON. Missing/empty params are valid input; param names not declared
        /// in the manifest are dropped and recorded in Dropped.
        /// </summary>
        public static bool TryParse(string json, ParamManifest manifest, out ParamPayload payload, out string error)
        {
            payload = null;
            error = null;

            if (string.IsNullOrEmpty(json))
            {
                error = "JSON empty";
                return false;
            }

            JObject root;
            bool salvaged = false;
            try
            {
                root = JObject.Parse(json);
            }
            catch (Exception e)
            {
                // Fallback: LLMs occasionally write emotion keys at top level
                // (missing one layer of wrapping). Extracting the first balanced object
                // plus regexing back the action beats dropping the whole payload.
                string recoveredAction;
                if (!TrySalvage(json, out root, out recoveredAction))
                {
                    error = "JSON parse failed: " + e.Message;
                    return false;
                }
                if (recoveredAction != null)
                {
                    root = (JObject)root.DeepClone();
                    root["action"] = recoveredAction;
                }
                salvaged = true;
            }

            payload = new ParamPayload();
            if (salvaged)
                payload.Dropped.Add("(non-standard JSON, salvaged)");
            payload.Slots = root["slots"] as JObject;

            ParseEmotion(root["emotion"], payload);
            ParseAction(root["action"], payload);
            ParseDone(root["done"], payload);

            JObject paramsObject = root["params"] as JObject;
            if (paramsObject == null)
                return true;

            foreach (JProperty property in paramsObject.Properties())
            {
                float value;
                if (!TryGetFloat(property.Value, out value))
                {
                    payload.Dropped.Add(property.Name + " (non-numeric)");
                    continue;
                }

                if (manifest != null)
                {
                    ParamDef def = manifest.Find(property.Name);
                    if (def == null)
                    {
                        payload.Dropped.Add(property.Name + " (not declared in manifest)");
                        continue;
                    }
                    value = def.Clamp(value);
                }

                payload.Params[property.Name] = value;
            }

            return true;
        }

        /// <summary>emotion must be an object; unknown keys dropped, non-numeric values dropped, valid values clamped to 0..1.</summary>
        private static void ParseEmotion(JToken token, ParamPayload payload)
        {
            if (token == null || token.Type == JTokenType.Null)
                return;

            JObject obj = token as JObject;
            if (obj == null)
            {
                payload.Dropped.Add("emotion (not an object)");
                return;
            }

            foreach (JProperty property in obj.Properties())
            {
                if (!EmotionSpec.IsKnownKey(property.Name))
                {
                    payload.Dropped.Add("emotion." + property.Name + " (unknown emotion key)");
                    continue;
                }

                float value;
                if (!TryGetFloat(property.Value, out value))
                {
                    payload.Dropped.Add("emotion." + property.Name + " (non-numeric)");
                    continue;
                }

                payload.Emotion[property.Name] = value < 0f ? 0f : (value > 1f ? 1f : value);
            }
        }

        /// <summary>action accepts a string, an integer, or an {"id": "..."} object; other types dropped.</summary>
        private static void ParseAction(JToken token, ParamPayload payload)
        {
            if (token == null || token.Type == JTokenType.Null)
                return;

            if (token.Type == JTokenType.Object)
            {
                JToken id = token["id"];
                if (id != null && id.Type == JTokenType.String)
                {
                    string value = ((string)id).Trim();
                    if (value.Length > 0)
                        payload.Action = value;
                    return;
                }
                payload.Dropped.Add("action (object missing id)");
                return;
            }

            if (token.Type == JTokenType.String)
            {
                string id = ((string)token).Trim();
                if (id.Length > 0)
                    payload.Action = id;
                return;
            }

            if (token.Type == JTokenType.Integer)
            {
                payload.Action = ((int)token).ToString(CultureInfo.InvariantCulture);
                return;
            }

            payload.Dropped.Add("action (unsupported type)");
        }

        /// <summary>done accepts bool, 0/1 integer, or "true"/"false" strings; other types ignored.</summary>
        private static void ParseDone(JToken token, ParamPayload payload)
        {
            if (token == null || token.Type == JTokenType.Null)
                return;

            if (token.Type == JTokenType.Boolean)
            {
                payload.Done = (bool)token;
                return;
            }
            if (token.Type == JTokenType.Integer)
            {
                payload.Done = (int)token != 0;
                return;
            }
            if (token.Type == JTokenType.String)
            {
                string v = ((string)token).Trim().ToLowerInvariant();
                payload.Done = v == "true" || v == "1";
            }
        }

        /// <summary>
        /// Salvage parsing: find the first balanced {...} object containing at least one
        /// known emotion key — wrap it as {"emotion": obj}; also regex the action back
        /// from the full text.
        /// </summary>
        private static bool TrySalvage(string json, out JObject root, out string action)
        {
            root = null;
            action = null;

            int start = json.IndexOf('{');
            if (start < 0)
                return false;

            int depth = 0;
            int end = -1;
            for (int i = start; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) { end = i; break; }
                }
            }
            if (end <= start)
                return false;

            JObject obj;
            try
            {
                obj = JObject.Parse(json.Substring(start, end - start + 1));
            }
            catch (Exception)
            {
                return false;
            }

            // Shape one: the first object is itself a valid payload (the whole JSON just
            // has trailing garbage) → use it directly.
            if (obj["emotion"] != null || obj["action"] != null || obj["slots"] != null || obj["params"] != null)
            {
                root = obj;
            }
            else
            {
                // Shape two: emotion keys bare at top level (missing one "emotion" wrap) → wrap once.
                bool hasEmotionKey = false;
                foreach (JProperty p in obj.Properties())
                    if (EmotionSpec.IsKnownKey(p.Name))
                    {
                        hasEmotionKey = true;
                        break;
                    }
                if (!hasEmotionKey)
                    return false;
                root = new JObject { ["emotion"] = obj };
            }

            System.Text.RegularExpressions.Match m =
                System.Text.RegularExpressions.Regex.Match(json, "\"action\"\\s*:\\s*\"(?<id>[A-Za-z0-9_]+)\"");
            if (m.Success)
                action = m.Groups["id"].Value;
            return true;
        }

        private static bool TryGetFloat(JToken token, out float value)
        {
            value = 0f;
            if (token == null)
                return false;

            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            {
                value = (float)token;
                return true;
            }

            if (token.Type == JTokenType.String)
            {
                return float.TryParse((string)token, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            }

            return false;
        }
    }
}
