using System.Collections.Generic;
using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Blendshape weight source channels. Lip, blink, expression and idle are
    /// independent and never overwrite each other.
    /// </summary>
    public enum MorphChannel
    {
        Lip = 0,
        Blink = 1,
        Expression = 2,
        Idle = 3
    }

    /// <summary>
    /// How the per-channel weights compose into the final value.
    /// </summary>
    public enum MorphComposeMode
    {
        /// <summary>Per-channel maximum (default).</summary>
        Max = 0,
        /// <summary>Channels summed, clamped to 0..100.</summary>
        AdditiveClamp = 1
    }

    /// <summary>
    /// The single write point for all blendshape weights in the project.
    ///
    /// The problem this solves: lip-sync, blinking, emotional expressions and idle
    /// micro-motion all want to write the same blendshapes. If each writes the
    /// SkinnedMeshRenderer directly, whichever writes last in a frame wins — the
    /// mouth freezes during emotional peaks, or the emotion flashes for one frame
    /// and vanishes under the lip-sync writer.
    ///
    /// Here every source only registers "how much weight I want" on its own channel;
    /// the arbiter merges all channels once per frame (in LateUpdate) and performs
    /// the single write. A loud channel never starves a quiet one: with the default
    /// Max composition, a big emotional expression covers the subtle micro-motion
    /// while it lasts, and the micro-motion is still there when the emotion releases.
    ///
    /// Weight units match Unity: 0..100.
    /// </summary>
    public class MorphArbiter : MonoBehaviour
    {
        public const int ChannelCount = 4;
        private const float MaxWeight = 100f;

        [SerializeField] private MorphComposeMode m_ComposeMode = MorphComposeMode.Max;
        [SerializeField] private bool m_LipEnabled = true;
        [SerializeField] private bool m_BlinkEnabled = true;
        [SerializeField] private bool m_ExpressionEnabled = true;
        [SerializeField] private bool m_IdleEnabled = true;
        /// <summary>Expression-channel decay seconds: written expression weights linearly decay back to 0. 0 = no decay (persistent).</summary>
        [SerializeField] private float m_ExpressionDecaySeconds = 3f;

        private readonly List<Binding> m_Bindings = new List<Binding>();
        private readonly Dictionary<SkinnedMeshRenderer, Dictionary<int, Binding>> m_Lookup =
            new Dictionary<SkinnedMeshRenderer, Dictionary<int, Binding>>();
        private readonly HashSet<long> m_ReportedMissing = new HashSet<long>();

        private int m_LastFlushFrame = -1;

        public MorphComposeMode ComposeMode
        {
            get { return m_ComposeMode; }
            set { m_ComposeMode = value; }
        }

        /// <summary>
        /// Get the arbiter owning a renderer's character; adds one if missing.
        /// Prefers enabled arbiters: head/body prefabs may carry scene-disabled legacy
        /// arbiters, and picking by nearest parent alone would route writes into a
        /// channel that never flushes.
        /// With two characters (A/B), mount explicitly on each root — do not rely on auto-adding.
        /// </summary>
        public static MorphArbiter For(SkinnedMeshRenderer renderer)
        {
            if (renderer == null)
                return null;

            MorphArbiter disabled = null;
            Transform current = renderer.transform;
            while (current != null)
            {
                MorphArbiter arbiter = current.GetComponent<MorphArbiter>();
                if (arbiter != null)
                {
                    if (arbiter.isActiveAndEnabled)
                        return arbiter;
                    if (disabled == null)
                        disabled = arbiter;
                }
                current = current.parent;
            }

            Transform root = renderer.transform.root;
            MorphArbiter[] inRoot = root.GetComponentsInChildren<MorphArbiter>(true);
            for (int i = 0; i < inRoot.Length; i++)
            {
                if (inRoot[i].isActiveAndEnabled)
                    return inRoot[i];
            }

            if (disabled != null)
                return disabled;

            MorphArbiter added = root.gameObject.AddComponent<MorphArbiter>();
            Debug.LogWarning("[MorphArbiter] " + root.name + " had no arbiter; added one at runtime.");
            return added;
        }

        public void SetWeight(SkinnedMeshRenderer renderer, int blendShapeIndex, MorphChannel channel, float weight)
        {
            if (renderer == null || renderer.sharedMesh == null)
                return;

            if (blendShapeIndex < 0 || blendShapeIndex >= renderer.sharedMesh.blendShapeCount)
                return;

            if (channel < 0 || (int)channel >= ChannelCount)
                return;

            if (!isActiveAndEnabled)
            {
                MorphArbiter fallback = For(renderer);
                if (fallback != null && fallback != this)
                {
                    fallback.SetWeight(renderer, blendShapeIndex, channel, weight);
                    return;
                }
            }

            Binding binding = GetOrCreateBinding(renderer, blendShapeIndex);
            binding.Weights[(int)channel] = Mathf.Clamp(weight, 0f, MaxWeight);
        }

        public void SetWeight(SkinnedMeshRenderer renderer, string blendShapeName, MorphChannel channel, float weight)
        {
            int index = FindBlendShapeIndex(renderer, blendShapeName);
            if (index < 0)
            {
                ReportMissing(renderer, blendShapeName);
                return;
            }

            SetWeight(renderer, index, channel, weight);
        }

        public float GetWeight(SkinnedMeshRenderer renderer, int blendShapeIndex, MorphChannel channel)
        {
            if (renderer == null || channel < 0 || (int)channel >= ChannelCount)
                return 0f;

            Dictionary<int, Binding> byIndex;
            Binding binding;
            if (m_Lookup.TryGetValue(renderer, out byIndex) && byIndex.TryGetValue(blendShapeIndex, out binding))
                return binding.Weights[(int)channel];

            return 0f;
        }

        /// <summary>
        /// Clear all registered values of one channel. Call when disabling an expression
        /// source — lip and blink are unaffected.
        /// </summary>
        public void ClearChannel(MorphChannel channel)
        {
            if (channel < 0 || (int)channel >= ChannelCount)
                return;

            for (int i = 0; i < m_Bindings.Count; i++)
                m_Bindings[i].Weights[(int)channel] = 0f;
        }

        public void Clear(SkinnedMeshRenderer renderer, int blendShapeIndex, MorphChannel channel)
        {
            if (channel < 0 || (int)channel >= ChannelCount)
                return;

            Dictionary<int, Binding> byIndex;
            Binding binding;
            if (m_Lookup.TryGetValue(renderer, out byIndex) && byIndex.TryGetValue(blendShapeIndex, out binding))
                binding.Weights[(int)channel] = 0f;
        }

        public bool IsChannelEnabled(MorphChannel channel)
        {
            switch (channel)
            {
                case MorphChannel.Lip: return m_LipEnabled;
                case MorphChannel.Blink: return m_BlinkEnabled;
                case MorphChannel.Expression: return m_ExpressionEnabled;
                case MorphChannel.Idle: return m_IdleEnabled;
                default: return false;
            }
        }

        public void SetChannelEnabled(MorphChannel channel, bool enabled)
        {
            switch (channel)
            {
                case MorphChannel.Lip: m_LipEnabled = enabled; break;
                case MorphChannel.Blink: m_BlinkEnabled = enabled; break;
                case MorphChannel.Expression: m_ExpressionEnabled = enabled; break;
                case MorphChannel.Idle: m_IdleEnabled = enabled; break;
            }
        }

        /// <summary>
        /// Merge and write immediately. By default writes happen once per frame;
        /// repeated calls in the same frame are ignored unless forced.
        /// </summary>
        public void Flush(bool force = false)
        {
            if (!force && m_LastFlushFrame == Time.frameCount)
                return;

            m_LastFlushFrame = Time.frameCount;

            for (int i = 0; i < m_Bindings.Count; i++)
            {
                Binding binding = m_Bindings[i];
                if (binding.Renderer == null)
                    continue;
                binding.Renderer.SetBlendShapeWeight(binding.Index, Compose(binding));
            }
        }

        private void LateUpdate()
        {
            if (m_ExpressionDecaySeconds > 0f)
            {
                float step = (MaxWeight / m_ExpressionDecaySeconds) * Time.deltaTime;
                for (int i = 0; i < m_Bindings.Count; i++)
                {
                    float[] weights = m_Bindings[i].Weights;
                    int expression = (int)MorphChannel.Expression;
                    if (weights[expression] > 0f)
                        weights[expression] = Mathf.Max(0f, weights[expression] - step);
                }
            }
            Flush();
        }

        private float Compose(Binding binding)
        {
            if (m_ComposeMode == MorphComposeMode.AdditiveClamp)
            {
                float sum = 0f;
                for (int c = 0; c < ChannelCount; c++)
                {
                    if (IsChannelEnabled((MorphChannel)c))
                        sum += binding.Weights[c];
                }
                return Mathf.Clamp(sum, 0f, MaxWeight);
            }

            float max = 0f;
            for (int c = 0; c < ChannelCount; c++)
            {
                if (IsChannelEnabled((MorphChannel)c))
                    max = Mathf.Max(max, binding.Weights[c]);
            }
            return max;
        }

        private Binding GetOrCreateBinding(SkinnedMeshRenderer renderer, int blendShapeIndex)
        {
            Dictionary<int, Binding> byIndex;
            if (!m_Lookup.TryGetValue(renderer, out byIndex))
            {
                byIndex = new Dictionary<int, Binding>();
                m_Lookup.Add(renderer, byIndex);
            }

            Binding binding;
            if (!byIndex.TryGetValue(blendShapeIndex, out binding))
            {
                binding = new Binding(renderer, blendShapeIndex);
                byIndex.Add(blendShapeIndex, binding);
                m_Bindings.Add(binding);
            }

            return binding;
        }

        private static int FindBlendShapeIndex(SkinnedMeshRenderer renderer, string blendShapeName)
        {
            if (renderer == null || renderer.sharedMesh == null || string.IsNullOrEmpty(blendShapeName))
                return -1;

            return renderer.sharedMesh.GetBlendShapeIndex(blendShapeName);
        }

        private void ReportMissing(SkinnedMeshRenderer renderer, string blendShapeName)
        {
            long key = ((long)renderer.GetInstanceID() << 20) ^ (uint)blendShapeName.GetHashCode();
            if (!m_ReportedMissing.Add(key))
                return;

            Debug.LogWarning("[MorphArbiter] Blendshape not found on " + renderer.name + ": " + blendShapeName);
        }

        private class Binding
        {
            public readonly SkinnedMeshRenderer Renderer;
            public readonly int Index;
            public readonly float[] Weights = new float[ChannelCount];

            public Binding(SkinnedMeshRenderer renderer, int index)
            {
                Renderer = renderer;
                Index = index;
            }
        }
    }
}
