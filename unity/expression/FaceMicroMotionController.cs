using System.Collections.Generic;
using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Facial micro-motion: every few seconds, a small random pulse on a few facial
    /// blendshapes (brow corners / mouth corners / eyelids), so the resting face is
    /// not the dead combination of "baseline + blink".
    ///
    /// Runs during speech too — real expressions share the same channel with Max
    /// composition, so a larger expression naturally covers the micro-motion, which
    /// resumes after the expression releases. This is also why the pulse amplitude
    /// is deliberately small (4-9% of full weight): large enough to read as alive,
    /// small enough never to be confused for a semantic expression.
    ///
    /// Writes to the MorphArbiter.Expression channel; does not go through expr_*
    /// params and does not take cross-instance expression claims — it is ambient
    /// motion, not semantic expression.
    /// </summary>
    public class FaceMicroMotionController : MonoBehaviour
    {
        [Header("Pulse targets: blendshapes whose names contain these fragments join the pool; each fragment is one group that rises and falls together")]
        [SerializeField] private string[] m_MorphPatterns = { "browInnerUp", "browOuterUp", "mouthSmile", "cheekSquint" };
        [Header("Interval between pulses (seconds, random)")]
        [SerializeField] private float m_MinInterval = 3.5f;
        [SerializeField] private float m_MaxInterval = 7f;
        [Header("Pulse envelope (seconds)")]
        [SerializeField] private float m_Attack = 0.3f;
        [SerializeField] private float m_Hold = 0.45f;
        [SerializeField] private float m_Release = 0.5f;
        [Header("Pulse amplitude (arbiter weight 0-100; default 4~9 = 4%~9%)")]
        [SerializeField] private float m_MinWeight = 4f;
        [SerializeField] private float m_MaxWeight = 9f;

        private struct MorphRef { public SkinnedMeshRenderer Renderer; public int Index; }
        private readonly List<List<MorphRef>> m_Pools = new List<List<MorphRef>>();
        private readonly List<MorphRef> m_Active = new List<MorphRef>();
        private float m_NextAt;
        private float m_PulseT = -1f;
        private float m_PulseW;

        private void Awake()
        {
            m_NextAt = Time.time + Random.Range(m_MinInterval, m_MaxInterval);
            var renderers = GetComponentsInChildren<SkinnedMeshRenderer>(true);
            foreach (string pat in m_MorphPatterns)
            {
                var group = new List<MorphRef>();
                foreach (var smr in renderers)
                {
                    var mesh = smr.sharedMesh;
                    if (mesh == null) continue;
                    for (int i = 0; i < mesh.blendShapeCount; i++)
                        if (mesh.GetBlendShapeName(i).IndexOf(pat, System.StringComparison.OrdinalIgnoreCase) >= 0)
                            group.Add(new MorphRef { Renderer = smr, Index = i });
                }
                if (group.Count > 0)
                    m_Pools.Add(group);
            }
        }

        private void Update()
        {
            if (m_Pools.Count == 0)
                return;

            if (m_PulseT >= 0f)
            {
                m_PulseT += Time.deltaTime;
                float total = m_Attack + m_Hold + m_Release;
                if (m_PulseT >= total)
                {
                    for (int i = 0; i < m_Active.Count; i++)
                        Write(m_Active[i], 0f);
                    m_Active.Clear();
                    m_PulseT = -1f;
                    m_NextAt = Time.time + Random.Range(m_MinInterval, m_MaxInterval);
                    return;
                }
                float u = m_PulseT < m_Attack ? m_PulseT / Mathf.Max(0.01f, m_Attack)
                    : m_PulseT < m_Attack + m_Hold ? 1f
                    : 1f - (m_PulseT - m_Attack - m_Hold) / Mathf.Max(0.01f, m_Release);
                float w = m_PulseW * Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(u));
                for (int i = 0; i < m_Active.Count; i++)
                    Write(m_Active[i], w);
                return;
            }

            if (Time.time >= m_NextAt)
            {
                var group = m_Pools[Random.Range(0, m_Pools.Count)];
                m_Active.AddRange(group);
                m_PulseW = Random.Range(m_MinWeight, m_MaxWeight);
                m_PulseT = 0f;
            }
        }

        private static void Write(MorphRef mr, float w)
        {
            var arb = MorphArbiter.For(mr.Renderer);
            if (arb != null)
                arb.SetWeight(mr.Renderer, mr.Index, MorphChannel.Expression, w);
        }
    }
}
