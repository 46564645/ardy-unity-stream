using System.Collections;
using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Periodic procedural blinking on two blendshape indices (left/right eye).
    /// All writes go through the MorphArbiter Blink channel; falls back to direct
    /// writes only when no arbiter exists.
    ///
    /// For rigs whose eyelids are bones rather than blendshapes, use a bone-blink
    /// component instead — but it must still respect the arbitration pattern
    /// (i.e. not fight other writers of the same transforms).
    /// </summary>
    public class BlinkController : MonoBehaviour
    {
        public SkinnedMeshRenderer skinnedMeshRenderer;
        public int leftEyeBlinkBlendIndex;
        public int rightEyeBlinkBlendIndex;
        public float blinkWeight = 0.0f;
        public float blinkDuration = 0.2f;
        public float blinkInterval = 3.0f;

        /// <summary>
        /// The single write point for blendshape weights; auto-located from
        /// skinnedMeshRenderer when left empty.
        /// </summary>
        [SerializeField] private MorphArbiter m_MorphArbiter;

        private float blinkTimer = 0.0f;

        void Start()
        {
            if (m_MorphArbiter == null && skinnedMeshRenderer != null)
            {
                m_MorphArbiter = MorphArbiter.For(skinnedMeshRenderer);
            }

            WriteWeight(leftEyeBlinkBlendIndex, blinkWeight);
            WriteWeight(rightEyeBlinkBlendIndex, blinkWeight);
        }

        void Update()
        {
            blinkTimer += Time.deltaTime;

            if (blinkTimer >= blinkInterval)
            {
                StartCoroutine(BlinkCoroutine());
                blinkTimer = 0.0f;
            }
        }

        IEnumerator BlinkCoroutine()
        {
            for (float t = 0.0f; t < blinkDuration; t += Time.deltaTime)
            {
                float weight = Mathf.Lerp(blinkWeight, 100.0f, t / blinkDuration);
                WriteWeight(leftEyeBlinkBlendIndex, weight);
                WriteWeight(rightEyeBlinkBlendIndex, weight);
                yield return null;
            }

            for (float t = 0.0f; t < blinkDuration; t += Time.deltaTime)
            {
                float weight = Mathf.Lerp(100.0f, blinkWeight, t / blinkDuration);
                WriteWeight(leftEyeBlinkBlendIndex, weight);
                WriteWeight(rightEyeBlinkBlendIndex, weight);
                yield return null;
            }

            WriteWeight(leftEyeBlinkBlendIndex, blinkWeight);
            WriteWeight(rightEyeBlinkBlendIndex, blinkWeight);
        }

        /// <summary>
        /// Blink weight always goes through the arbiter; direct write is the
        /// last-resort fallback when none exists.
        /// </summary>
        private void WriteWeight(int blendShapeIndex, float weight)
        {
            if (skinnedMeshRenderer == null)
                return;

            if (m_MorphArbiter != null)
                m_MorphArbiter.SetWeight(skinnedMeshRenderer, blendShapeIndex, MorphChannel.Blink, weight);
            else
                skinnedMeshRenderer.SetBlendShapeWeight(blendShapeIndex, weight);
        }
    }
}
