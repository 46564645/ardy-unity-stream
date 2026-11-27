using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Personality driver layer: attach next to the AvatarParamApplier of one character.
    ///
    /// Responsibilities:
    ///  - load personality.json / emotion_map.json;
    ///  - write the personality baseline into MorphArbiter.Idle;
    ///  - fade the baseline while the character speaks with emotion, restore afterwards;
    ///  - resolve hidden-JSON payloads through EmotionResolver (the fan-out entry point);
    ///  - forward speech emotion to the body channel if an IBodyEmotionSink is present.
    ///
    /// Without this component the whole personality/emotion chain is inert and the
    /// character renders whatever the other layers produce — the system degrades
    /// gracefully rather than requiring every piece.
    /// </summary>
    public class PersonalityDriver : MonoBehaviour
    {
        [Header("Configuration")]
        [SerializeField] private string m_PersonalityFile = "personality.json";
        [SerializeField] private string m_EmotionMapFile = "emotion_map.json";
        /// <summary>Personality profile id to use; empty = neutral (no baseline).</summary>
        [SerializeField] private string m_PersonalityId = string.Empty;
        [SerializeField] private AvatarParamApplier m_Applier;

        [Header("Blending rules")]
        /// <summary>Baseline fade ratio at full emotion strength (0.8 = fade up to 80%).</summary>
        [Range(0f, 1f)]
        [SerializeField] private float m_FadeFactor = 0.8f;
        /// <summary>Extra seconds the baseline stays faded after speech ends.</summary>
        [SerializeField] private float m_RestoreDelaySeconds = 0.6f;

        private PersonalityConfig m_Config;
        private EmotionMap m_Map;
        private PersonalityConfig.Profile m_Profile;
        private Coroutine m_RestoreRoutine;
        private Coroutine m_ReloadRoutine;
        private int m_ExpressionVariation;

        private void Awake()
        {
            if (m_Applier == null)
                m_Applier = GetComponent<AvatarParamApplier>();
            if (m_Applier == null)
                m_Applier = GetComponentInChildren<AvatarParamApplier>(true);

            LoadAll();

            ApplyPersonality(m_PersonalityId);
        }

        /// <summary>Read both configs; on failure retry every 5s until success —
        /// an Awake that races a hot file edit gets half a file, and without retry
        /// the face stays dead for the whole session.</summary>
        private void LoadAll()
        {
            var newCfg = PersonalityConfig.Load(Path.Combine(Application.streamingAssetsPath, m_PersonalityFile));
            var newMap = EmotionMap.Load(Path.Combine(Application.streamingAssetsPath, m_EmotionMapFile));
            if (newCfg != null) m_Config = newCfg;
            if (newMap != null) m_Map = newMap;
            if (m_Config == null || m_Map == null)
            {
                Debug.LogWarning("[PersonalityDriver] " + gameObject.name + " config load failed, retrying in 5s");
                if (m_ReloadRoutine == null)
                    m_ReloadRoutine = StartCoroutine(CoRetryLoad());
            }
        }

        private IEnumerator CoRetryLoad()
        {
            while (m_Config == null || m_Map == null)
            {
                yield return new WaitForSeconds(5f);
                LoadAll();
            }
            m_ReloadRoutine = null;
            ApplyPersonality(m_PersonalityId);
            WriteBaseline(1f);
            Debug.Log("[PersonalityDriver] " + gameObject.name + " config loaded on retry, personality=" + PersonalityId);
        }

        private void Start()
        {
            WriteBaseline(1f);
        }

        /// <summary>This instance's actor (from the param applier); emotion fallbacks and action permissions filter by it.</summary>
        public string Actor
        {
            get { return m_Applier != null ? m_Applier.Actor : string.Empty; }
        }

        public string PersonalityId
        {
            get { return m_Profile != null ? m_Profile.Id : string.Empty; }
        }

        /// <summary>Action ids the current profile allows (empty = unrestricted). Feed into the prompt so the LLM knows its body.</summary>
        public List<string> AllowedActions
        {
            get { return m_Profile != null ? m_Profile.AllowedActions : null; }
        }

        /// <summary>Switch personality; unknown ids fall back to neutral.</summary>
        public void SetPersonality(string id)
        {
            m_PersonalityId = id;
            ApplyPersonality(id);
            WriteBaseline(1f);
        }

        /// <summary>Re-read personality.json and apply the given profile (call after rewriting the file).</summary>
        public void ReloadAndSetPersonality(string id)
        {
            m_Config = PersonalityConfig.Load(Path.Combine(Application.streamingAssetsPath, m_PersonalityFile));
            SetPersonality(id);
        }

        /// <summary>Resolve one hidden-JSON payload — the consistency fan-out entry point.</summary>
        public EmotionResolver.Result Resolve(ParamPayload payload)
        {
            EmotionResolver resolver = new EmotionResolver(m_Profile, m_Map, Actor);
            return resolver.Resolve(
                payload != null ? payload.Emotion : null,
                payload != null ? payload.Action : null, m_ExpressionVariation++);
        }

        /// <summary>Dominant emotion key of the most recent speech (EmotionSpec keys); listening reactions read it to decide mirroring.</summary>
        public string LastDominant { get; private set; }

        /// <summary>Call when speech begins: fade the baseline by emotion strength, forward to the body channel,
        /// and schedule restoration after restoreAfter seconds.</summary>
        public void OnSpeechStart(EmotionResolver.Result intent, float restoreAfter)
        {
            LastDominant = intent != null ? intent.Dominant : null;
            float strength = intent != null ? intent.EmotionStrength : 0f;
            WriteBaseline(1f - m_FadeFactor * strength);

            var sink = GetComponent<IBodyEmotionSink>();
            if (sink != null && intent != null)
                sink.SetSpeechEmotion(intent.Dominant, strength, restoreAfter);

            if (m_RestoreRoutine != null)
                StopCoroutine(m_RestoreRoutine);
            if (restoreAfter > 0f)
                m_RestoreRoutine = StartCoroutine(CoRestore(restoreAfter + m_RestoreDelaySeconds));
        }

        /// <summary>Restore the personality baseline after delay seconds; overrides any older pending restore.</summary>
        public void ScheduleRestore(float delay)
        {
            if (m_RestoreRoutine != null)
                StopCoroutine(m_RestoreRoutine);
            m_RestoreRoutine = StartCoroutine(CoRestore(delay + m_RestoreDelaySeconds));
        }

        private IEnumerator CoRestore(float delay)
        {
            yield return new WaitForSeconds(delay);
            m_RestoreRoutine = null;
            WriteBaseline(1f);
        }

        private void ApplyPersonality(string id)
        {
            if (m_Config != null)
            {
                m_Profile = m_Config.Find(id);
                if (m_Profile == null && m_Config.Profiles.Count > 0 && string.IsNullOrEmpty(id))
                    m_Profile = m_Config.Find("neutral");
            }

            if (m_Profile == null)
                m_Profile = PersonalityConfig.Neutral();
        }

        /// <summary>Write baseline params scaled into the Idle channel; clears the channel first to avoid residue.</summary>
        private void WriteBaseline(float scale)
        {
            if (m_Applier == null || m_Profile == null)
                return;

            m_Applier.ClearMorphChannel(MorphChannel.Idle);

            // B's dedicated substitute baseline wins when present (A-only exprs get skipped on B —
            // they need an equivalent replacement, not nothing).
            Dictionary<string, float> baseline =
                (Actor == "b" && m_Profile.BaselineB.Count > 0) ? m_Profile.BaselineB : m_Profile.Baseline;
            if (baseline.Count == 0 || scale <= 0.001f)
                return;

            Dictionary<string, float> scaled = new Dictionary<string, float>();
            foreach (KeyValuePair<string, float> pair in baseline)
                scaled[pair.Key] = pair.Value * scale;

            m_Applier.ApplyMorphsToChannel(scaled, MorphChannel.Idle);
        }
    }
}
