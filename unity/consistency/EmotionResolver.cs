using System.Collections.Generic;

namespace EmbodiedHuman
{
    /// <summary>
    /// Emotion × personality resolver (pure C#, no Unity dependency — unit-testable).
    ///
    /// Input: the LLM's 8-dimensional emotion vector and an optional action id.
    /// Output: facial expression params, the TTS emotion intent, the passed-through
    /// action, and the overall emotion strength.
    ///
    /// Rules: personality gains multiply per dimension; the dominant emotion maps to
    /// an expression preset (second-strongest blends in at half weight); intensity is
    /// capped at 0.9 to avoid blendshape creasing.
    ///
    /// Personality is what makes the same sentence land differently on different
    /// characters: a reserved profile dampens happy/surprised, so the same LLM output
    /// produces a smaller smile, a flatter voice and — downstream — a quieter body.
    /// </summary>
    public class EmotionResolver
    {
        /// <summary>Per-blendshape / per-param ceiling, preventing stacked deformation artifacts.</summary>
        public const float ExprCap = 0.9f;

        public class Result
        {
            /// <summary>Emotion-resolved expression params (applied after explicit LLM params, which win on conflict).</summary>
            public readonly Dictionary<string, float> ExprParams = new Dictionary<string, float>();
            /// <summary>Personality-gain-adjusted TTS intent (vector + rate + pitch).</summary>
            public readonly EmotionSpec Tts = new EmotionSpec();
            /// <summary>Action id after personality gating; null when absent or rejected.</summary>
            public string Action;
            /// <summary>Gain-adjusted dominant intensity, used to fade the personality baseline.</summary>
            public float EmotionStrength;
            /// <summary>The dominant emotion key used for resolution; null when no valid emotion.</summary>
            public string Dominant;
        }

        private readonly PersonalityConfig.Profile m_Profile;
        private readonly EmotionMap m_Map;
        private readonly string m_Actor;

        public EmotionResolver(PersonalityConfig.Profile profile, EmotionMap map, string actor)
        {
            m_Profile = profile ?? PersonalityConfig.Neutral();
            m_Map = map;
            m_Actor = actor;
        }

        /// <summary>
        /// Resolve one round of hidden-JSON intent. emotion / action may both be null.
        /// </summary>
        public Result Resolve(IDictionary<string, float> emotion, string action, int variation = 0)
        {
            Result result = new Result();

            // 1) Personality gains correct each dimension → TTS vector + find dominant and runner-up.
            float best = 0f;
            float second = 0f;
            string dominant = null;
            string secondary = null;
            if (emotion != null)
            {
                foreach (KeyValuePair<string, float> pair in emotion)
                {
                    float gain = GainOf(pair.Key);
                    float effective = pair.Value * gain;
                    if (effective > 1f) effective = 1f;
                    result.Tts.Set(pair.Key, effective);

                    if (EmotionSpec.IsKnownKey(pair.Key))
                    {
                        if (effective > best)
                        {
                            second = best;
                            secondary = dominant;
                            best = effective;
                            dominant = pair.Key;
                        }
                        else if (effective > second)
                        {
                            second = effective;
                            secondary = pair.Key;
                        }
                    }
                }
            }

            result.EmotionStrength = best;
            result.Dominant = dominant;
            result.Tts.Rate = m_Profile.Rate;
            result.Tts.Pitch = m_Profile.Pitch;

            // Emotion nudges speech rate: excited states run slightly fast, low states slightly slow,
            // scaled by intensity. Within one reply, emotion switches become audible as rate shifts.
            float rateBias;
            if (dominant != null && s_RateBias.TryGetValue(dominant, out rateBias))
            {
                float scale = result.Tts.Rate * (1f + rateBias * (best > 0.3f ? best - 0.3f : 0f));
                result.Tts.Rate = scale < 0.7f ? 0.7f : (scale > 1.4f ? 1.4f : scale);
            }

            // 2) Dominant + runner-up → expression presets (runner-up at half weight, max wins per morph).
            if (m_Map != null)
            {
                if (dominant != null && best > 0.05f)
                    AddExpr(result.ExprParams, dominant, best, variation);
                if (secondary != null && second > 0.1f)
                    AddExpr(result.ExprParams, secondary, second * 0.5f, variation + 1);
            }

            // 3) Action: free-text phrases pass through (sanitizing/cooldowns live in the gesture layer).
            if (!string.IsNullOrEmpty(action))
                result.Action = action;

            return result;
        }

        /// <summary>Per-dominant-emotion speech-rate bias (scaled by intensity-0.3, applied to the profile rate).</summary>
        private static readonly Dictionary<string, float> s_RateBias = new Dictionary<string, float>
        {
            { "angry", 0.35f }, { "surprised", 0.3f }, { "afraid", 0.22f }, { "happy", 0.15f },
            { "sad", -0.28f }, { "melancholic", -0.22f }, { "disgusted", -0.1f }, { "calm", -0.08f }
        };

        private float GainOf(string key)
        {
            float gain;
            if (m_Profile.Gain.TryGetValue(key, out gain))
                return gain;
            return 1f;
        }

        /// <summary>Map an emotion onto one expression morph and write it into the target dict; existing larger values win.</summary>
        private void AddExpr(Dictionary<string, float> target, string emotionKey, float strength, int variation)
        {
            EmotionMap.Entry entry = m_Map.Find(emotionKey, m_Actor, variation);
            if (entry == null || string.IsNullOrEmpty(entry.Expr))
                return;
            float value = strength * entry.Scale;
            if (value > ExprCap) value = ExprCap;
            if (value <= 0.01f)
                return;
            float existing;
            if (target.TryGetValue(entry.Expr, out existing) && existing >= value)
                return;
            target[entry.Expr] = value;
        }
    }
}
