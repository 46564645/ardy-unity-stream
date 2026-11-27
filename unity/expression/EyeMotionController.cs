using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Natural eye micro-motion: fixates on nothing in particular, simulating the
    /// physical ingredients of real eyes —
    ///   tremor (high-frequency noise) + slow drift + micro-saccades (~1/s small jumps)
    ///   + fixation-switching saccades (undershoot ~10%, corrective saccade after a short delay)
    ///   + occasional zoning out (drift collapses, gaze parks slightly upward for seconds).
    ///
    /// Eye bones are written absolutely as rest×offset; head/upper-eyelids use
    /// delta-multiplication (store last frame's delta and roll it back), so the
    /// component never fights Animators or gesture layers over bones.
    ///
    /// Large saccades sometimes trigger a blink in real humans — wire
    /// OnLargeSaccade to your blink component to reproduce that coupling.
    ///
    /// Note: if your lip-sync drives eye channels (e.g. A2eLipSyncSource.DriveEyes),
    /// pick one owner for the eyes or they will overwrite each other.
    /// </summary>
    [DefaultExecutionOrder(150)]
    public class EyeMotionController : MonoBehaviour
    {
        [Header("Bones (auto-located by name when empty)")]
        [SerializeField] private Transform m_LEye;
        [SerializeField] private Transform m_REye;
        [SerializeField] private Transform m_Head;
        [SerializeField] private Transform m_LEyelid;
        [SerializeField] private Transform m_REyelid;

        [Header("Micro-motion (within fixation)")]
        [SerializeField] private float m_TremorDeg = 0.008f;    // high-frequency fine noise
        [SerializeField] private float m_DriftDeg = 0.4f;       // slow drift amplitude
        [SerializeField] private float m_DriftSpeed = 0.35f;
        [SerializeField] private float m_MicroRate = 1.1f;      // micro-saccades per second
        [SerializeField] private float m_MicroDeg = 0.45f;

        [Header("Fixation switching")]
        [SerializeField] private float m_FixMin = 0.35f;        // fixation duration lower bound
        [SerializeField] private float m_FixMax = 3f;           // upper bound (truncated log-normal)
        [SerializeField] private float m_FieldYaw = 14f;        // saccade field half-width
        [SerializeField] private float m_FieldPitchUp = 6f;
        [SerializeField] private float m_FieldPitchDown = 10f;
        [SerializeField] private float m_Undershoot = 0.9f;     // undershoot ratio
        [SerializeField] private float m_BlinkOnSaccadeDeg = 8f;
        [SerializeField] private float m_BlinkOnSaccadeProb = 0.3f;

        [Header("Zoning out")]
        [SerializeField] private float m_DazeMinInterval = 18f;
        [SerializeField] private float m_DazeMaxInterval = 45f;
        [SerializeField] private float m_DazeMinSeconds = 2.5f;
        [SerializeField] private float m_DazeMaxSeconds = 6f;
        [SerializeField] private float m_DazeDriftScale = 0.15f;
        [SerializeField] private float m_DazeMicroScale = 0.2f;

        [Header("Head/eyelid coupling")]
        [SerializeField] private float m_HeadFollowGain = 0.15f;
        [SerializeField] private float m_HeadFollowSpeed = 1.6f;
        [SerializeField] private float m_LidFollowDegPerDeg = 0.25f;  // upper lid follows when looking down
        /// <summary>Head-follow switch: external body drivers (motion streams) disable this while they own the neck/head.</summary>
        [SerializeField] private bool m_HeadFollow = true;

        [Header("Axis signs (flip here if a direction is inverted on your rig)")]
        [SerializeField] private float m_PitchSign = 1f;
        [SerializeField] private float m_YawSign = 1f;

        [Header("Overall")]
        [SerializeField] private float m_Amplitude = 1f;

        /// <summary>
        /// Fired when a large saccade occurs that should probabilistically couple a blink.
        /// Wire to your blink component's trigger method (e.g. BlinkController or a bone blink).
        /// The probability roll is already done — subscribers should just blink.
        /// </summary>
        public event System.Action OnLargeSaccadeBlink;

        [Header("Bone-name lookup hints (adjust to your rig's naming)")]
        [SerializeField] private string m_LEyeName = "lEye";
        [SerializeField] private string m_REyeName = "rEye";
        [SerializeField] private string m_HeadName = "head";
        [SerializeField] private string m_LEyelidName = "lEyelidUpper";
        [SerializeField] private string m_REyelidName = "rEyelidUpper";

        Quaternion m_LRest, m_RRest;
        Quaternion m_PrevHeadQ = Quaternion.identity;
        Quaternion m_PrevLLidQ = Quaternion.identity, m_PrevRLidQ = Quaternion.identity;

        Vector2 m_Off;                    // current fixation offset (x=pitch, y=yaw, degrees)
        Vector2 m_SacFrom, m_SacTo, m_SacFull;
        float m_SacT = 1f, m_SacDur = 0.05f;
        float m_CorrectAt = -1f;
        float m_NextFixAt;
        float m_NextMicroAt;
        Vector2 m_Micro;

        float m_DazeAt, m_DazeUntil = -1f;
        Vector2 m_DazeFrom, m_DazeTo;
        bool Dazing => Time.time < m_DazeUntil;

        float m_HeadYaw;
        float m_Seed;

        static float Gauss()
        {
            float u1 = 1f - Random.value, u2 = Random.value;
            return Mathf.Sqrt(-2f * Mathf.Log(u1)) * Mathf.Cos(2f * Mathf.PI * u2);
        }

        static Transform FindDeep(Transform r, string name)
        {
            for (int i = 0; i < r.childCount; ++i)
            {
                Transform c = r.GetChild(i);
                if (c.name == name) return c;
                Transform f = FindDeep(c, name);
                if (f != null) return f;
            }
            return null;
        }

        void Awake()
        {
            m_Seed = GetInstanceID() * 0.37f;
            if (m_LEye == null) m_LEye = FindDeep(transform, m_LEyeName);
            if (m_REye == null) m_REye = FindDeep(transform, m_REyeName);
            if (m_Head == null) m_Head = FindDeep(transform, m_HeadName);
            if (m_LEyelid == null) m_LEyelid = FindDeep(transform, m_LEyelidName);
            if (m_REyelid == null) m_REyelid = FindDeep(transform, m_REyelidName);
            if (m_LEye == null && m_REye == null)
            {
                Debug.LogWarning("[EyeMotion] no eye bones found, component disabled: " + name);
                enabled = false;
                return;
            }
            if (m_LEye != null) m_LRest = m_LEye.localRotation;
            if (m_REye != null) m_RRest = m_REye.localRotation;
            m_NextFixAt = Time.time + Random.Range(0.2f, 1.2f);
            m_DazeAt = Time.time + Random.Range(m_DazeMinInterval, m_DazeMaxInterval) * 0.6f;
        }

        void OnDisable()
        {
            if (m_LEye != null) m_LEye.localRotation = m_LRest;
            if (m_REye != null) m_REye.localRotation = m_RRest;
            m_PrevHeadQ = m_PrevLLidQ = m_PrevRLidQ = Quaternion.identity;
        }

        float SampleFixDur()
        {
            // Log-normal: median ~0.9s, long tail to the cap — real fixation durations are heavy-tailed.
            return Mathf.Clamp(Mathf.Exp(-0.1f + 0.55f * Gauss()), m_FixMin, m_FixMax);
        }

        Vector2 PickFixPoint()
        {
            // Elliptical field, center-weighted: yaw ±14°, up 6°/down 10°;
            // log-normal radial decay makes returning toward center more common.
            float r = Mathf.Clamp(Mathf.Exp(0.6f * Gauss()), 0.15f, 1f);
            float a = Random.Range(0f, 2f * Mathf.PI);
            float pitch = Mathf.Sin(a) * r * (Mathf.Sin(a) > 0f ? m_FieldPitchDown : m_FieldPitchUp);
            float yaw = Mathf.Cos(a) * r * m_FieldYaw;
            return new Vector2(pitch, yaw);
        }

        void StartSaccade(Vector2 to, bool undershoot)
        {
            m_SacFrom = m_Off;
            m_SacFull = to;
            m_SacTo = undershoot ? to * m_Undershoot : to;
            m_SacT = 0f;
            float amp = Vector2.Distance(m_SacFrom, m_SacTo);
            m_SacDur = Mathf.Clamp(amp * 0.004f, 0.022f, 0.09f);   // main sequence: ~4ms/degree
            if (undershoot && amp > 1.5f)
                m_CorrectAt = Time.time + m_SacDur + Random.Range(0.1f, 0.2f);   // corrective saccade
            if (amp >= m_BlinkOnSaccadeDeg && Random.value < m_BlinkOnSaccadeProb)
                OnLargeSaccadeBlink?.Invoke();
        }

        void LateUpdate()
        {
            float now = Time.time, dt = Time.deltaTime;
            float amp = Mathf.Max(0f, m_Amplitude);

            // ---- Fixation layer: daze or saccade cycle ----
            if (Dazing)
            {
                // Zoning out: gaze settles slowly toward an upward distant point, micro-motion collapses.
                m_Off = Vector2.Lerp(m_Off, m_DazeTo, 1f - Mathf.Exp(-1.8f * dt));
                m_SacT = 1f; m_CorrectAt = -1f;
            }
            else
            {
                if (m_DazeUntil >= 0f && now >= m_DazeUntil)
                {
                    m_DazeUntil = -1f;
                    m_NextFixAt = now + Random.Range(0.3f, 0.9f);   // brief pause after snapping back
                    m_DazeAt = now + Random.Range(m_DazeMinInterval, m_DazeMaxInterval);
                }
                if (now >= m_DazeAt)
                {
                    m_DazeFrom = m_Off;
                    // Daze target biased upward/lateral-up (cognitive aversion statistics).
                    m_DazeTo = new Vector2(-Random.Range(2f, 7f), Random.Range(-12f, 12f));
                    m_DazeUntil = now + Random.Range(m_DazeMinSeconds, m_DazeMaxSeconds);
                    m_DazeAt = float.MaxValue;
                }
                if (m_SacT < 1f)
                {
                    m_SacT = Mathf.Min(1f, m_SacT + dt / m_SacDur);
                    float e = 1f - (1f - m_SacT) * (1f - m_SacT) * (1f - m_SacT);  // easeOutCubic
                    m_Off = Vector2.Lerp(m_SacFrom, m_SacTo, e);
                }
                else if (m_CorrectAt > 0f && now >= m_CorrectAt)
                {
                    m_CorrectAt = -1f;
                    StartSaccade(m_SacFull, false);
                }
                else if (now >= m_NextFixAt)
                {
                    m_NextFixAt = now + SampleFixDur();
                    StartSaccade(PickFixPoint(), true);
                }
            }

            // ---- Micro-motion layer ----
            float dazeK = Dazing ? m_DazeDriftScale : 1f;
            float microK = Dazing ? m_DazeMicroScale : 1f;
            Vector2 drift = new Vector2(
                (Mathf.PerlinNoise(now * m_DriftSpeed, m_Seed) - 0.5f) * 2f,
                (Mathf.PerlinNoise(now * m_DriftSpeed, m_Seed + 40f) - 0.5f) * 2f) * (m_DriftDeg * dazeK);
            if (now >= m_NextMicroAt)
            {
                m_NextMicroAt = now - Mathf.Log(1f - Random.value) / Mathf.Max(0.05f, m_MicroRate);
                m_Micro = Random.insideUnitCircle * m_MicroDeg * Random.Range(0.3f, 1f);
            }
            m_Micro = Vector2.Lerp(m_Micro, Vector2.zero, dt * 0.6f);   // slow recentering after a micro-saccade

            // ---- Compose eye offset and clamp ----
            Vector2 tot = (m_Off + drift + m_Micro * microK) * amp;
            tot.x = Mathf.Clamp(tot.x, -m_FieldPitchDown * 1.2f, m_FieldPitchUp * 1.4f + 7f);
            tot.y = Mathf.Clamp(tot.y, -m_FieldYaw * 1.3f, m_FieldYaw * 1.3f);
            ApplyEye(m_LEye, m_LRest, tot, new Vector2(m_Seed, m_Seed + 1f));
            // Eyes are not perfectly synchronized (vergence): small noise on the right eye.
            Vector2 vg = new Vector2(Random.Range(-0.15f, 0.15f), Random.Range(-0.15f, 0.15f));
            ApplyEye(m_REye, m_RRest, tot + vg, new Vector2(m_Seed + 2f, m_Seed + 3f));

            // ---- Lazy head follow (delta-multiplied, never fights the gesture layer) ----
            if (!m_HeadFollow)
            {
                // While an external body driver (motion stream) owns the neck/head, keep the
                // previous delta in sync so re-enabling does not pop.
                if (m_Head != null) m_PrevHeadQ = Quaternion.identity;
                m_HeadYaw = 0f;
            }
            else if (m_Head != null)
            {
                float headT = tot.y * m_HeadFollowGain;
                m_HeadYaw = Mathf.Lerp(m_HeadYaw, headT, 1f - Mathf.Exp(-m_HeadFollowSpeed * dt));
                Quaternion q = Quaternion.Euler(0f, m_HeadYaw * m_YawSign, 0f);
                m_Head.localRotation = m_Head.localRotation * Quaternion.Inverse(m_PrevHeadQ) * q;
                m_PrevHeadQ = q;
            }

            // ---- Upper lids follow pitch (droop slightly when looking down; delta-multiplied after any blink writer) ----
            if (m_LEyelid != null || m_REyelid != null)
            {
                float lid = Mathf.Clamp(-tot.x * m_LidFollowDegPerDeg, -2f, 4f) * m_PitchSign;
                Quaternion lq = Quaternion.Euler(lid, 0f, 0f);
                if (m_LEyelid != null)
                {
                    m_LEyelid.localRotation = m_LEyelid.localRotation * Quaternion.Inverse(m_PrevLLidQ) * lq;
                    m_PrevLLidQ = lq;
                }
                if (m_REyelid != null)
                {
                    m_REyelid.localRotation = m_REyelid.localRotation * Quaternion.Inverse(m_PrevRLidQ) * lq;
                    m_PrevRLidQ = lq;
                }
            }
        }

        /// <summary>External body drivers call this to disable head-follow while they own the neck (eye/lid micro-motion continues).</summary>
        public void SetHeadFollow(bool on)
        {
            m_HeadFollow = on;
        }

        void ApplyEye(Transform eye, Quaternion rest, Vector2 deg, Vector2 tremorSeed)
        {
            if (eye == null) return;
            float now = Time.time;
            // Tremor: fine noise at ~25Hz apparent frequency.
            float tx = (Mathf.PerlinNoise(now * 25f, tremorSeed.x) - 0.5f) * 2f * m_TremorDeg;
            float ty = (Mathf.PerlinNoise(now * 25f, tremorSeed.y) - 0.5f) * 2f * m_TremorDeg;
            eye.localRotation = rest * Quaternion.Euler(
                (deg.x + tx) * m_PitchSign, (deg.y + ty) * m_YawSign, 0f);
        }
    }
}
