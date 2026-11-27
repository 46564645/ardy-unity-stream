using System;

namespace EmbodiedHuman
{
    /// <summary>
    /// The emotional intent of one speech synthesis pass: an 8-dimensional vector + speech rate + pitch.
    /// The vector dimensions match IndexTTS2's emo_vec ordering; simpler TTS engines (e.g. Azure)
    /// typically consume only the dominant component mapped to a style.
    ///
    /// This is the shared currency of the consistency layer: the same vector shape is
    /// resolved once per utterance and then consumed by voice (TTS), face (expression
    /// presets) and body (motion persona) — one emotion, three bodies of evidence.
    /// </summary>
    public class EmotionSpec
    {
        /// <summary>Emotion key order: matches IndexTTS2's emo_vec layout.</summary>
        public static readonly string[] Keys =
        {
            "happy", "angry", "sad", "afraid", "disgusted", "melancholic", "surprised", "calm"
        };

        /// <summary>8-dimensional emotion intensity, each dimension 0..1.</summary>
        public float[] Vector = new float[Keys.Length];

        /// <summary>Speech-rate multiplier, 1 = normal.</summary>
        public float Rate = 1f;

        /// <summary>Pitch offset, -1..1, 0 = unchanged.</summary>
        public float Pitch;

        public static bool IsKnownKey(string key)
        {
            return IndexOf(key) >= 0;
        }

        public static int IndexOf(string key)
        {
            for (int i = 0; i < Keys.Length; i++)
            {
                if (string.Equals(Keys[i], key, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return -1;
        }

        /// <summary>Write dictionary-form emotion into the vector; unknown keys are ignored.</summary>
        public void Set(string key, float value)
        {
            int index = IndexOf(key);
            if (index < 0)
                return;
            Vector[index] = value < 0f ? 0f : (value > 1f ? 1f : value);
        }

        /// <summary>Strongest component intensity; an all-zero emotion reads as calm.</summary>
        public float Strength
        {
            get
            {
                float max = 0f;
                for (int i = 0; i < Vector.Length; i++)
                    if (Vector[i] > max) max = Vector[i];
                return max;
            }
        }

        /// <summary>Emotion key of the strongest component; returns "calm" when all zero.</summary>
        public string Dominant
        {
            get
            {
                int index = 0;
                float max = 0f;
                for (int i = 0; i < Vector.Length; i++)
                {
                    if (Vector[i] > max)
                    {
                        max = Vector[i];
                        index = i;
                    }
                }
                return Keys[index];
            }
        }

        /// <summary>True when no component carries meaningful intensity.</summary>
        public bool IsNeutral
        {
            get { return Strength < 0.05f; }
        }
    }
}
