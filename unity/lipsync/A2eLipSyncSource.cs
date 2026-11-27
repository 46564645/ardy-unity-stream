using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace EmbodiedHuman
{
    /// <summary>
    /// Neural lip-sync source: sends TTS AudioClips to a local Audio2Expression-style
    /// HTTP service (see server/a2e_server.py — LAM or any compatible model), receives
    /// per-frame ARKit-52 weights, and drives the MorphArbiter Lip channel through the
    /// rig mapping.
    ///
    /// Timing design — the part that matters more than the model:
    ///
    ///   Analysis depends only on the audio content, not on when playback starts.
    ///   So call Prefetch() the moment a clip enters your playback queue (typically
    ///   0.5-3s+ before it actually plays). By the time the first syllable sounds,
    ///   the frame data is already in hand and the lip-sync is exact from frame one.
    ///
    ///   Without prefetch, analysis only starts at playback time (~0.4-1s of latency),
    ///   and the first second of every sentence falls back to a volume-driven mouth —
    ///   flapping in the right rhythm but forming none of the right shapes. Viewers
    ///   read the start of a sentence most closely, so this is exactly where it hurts.
    ///
    /// Audio plays immediately without waiting for data; a configurable fallback
    /// driver (volume-driven jaw etc.) covers the gap, gets disabled once frames
    /// arrive, and owns the whole clip if the service is unreachable.
    /// </summary>
    public class A2eLipSyncSource : MonoBehaviour
    {
        [Header("Service and mapping")]
        [SerializeField] private string m_Endpoint = "http://127.0.0.1:7860/a2e";
        [SerializeField] private string m_MapPath = "a2e/arkit_map.json";
        [SerializeField] private int m_TimeoutSeconds = 30;

        [Header("Driven objects")]
        [SerializeField] private SkinnedMeshRenderer m_Renderer;
        /// <summary>Explicitly assign the character-root arbiter. Auto-discovery can pick a wrong
        /// instance when prefabs carry their own arbiters, producing two arbiters overwriting each other.</summary>
        [SerializeField] private MorphArbiter m_Arbiter;
        /// <summary>Volume-driven fallback components. Disabled once frame data arrives.</summary>
        [SerializeField] private Behaviour[] m_FallbackDrivers;

        [Header("Channel toggles and gain")]
        [SerializeField] private bool m_DriveEyes = false;
        [SerializeField] private bool m_DriveBrow = true;
        [SerializeField] private bool m_DriveMouth = true;
        [SerializeField] private bool m_DriveJaw = true;
        [SerializeField] private bool m_Debias = true;
        [SerializeField] private float m_Gain = 1f;
        [SerializeField] private float m_JawGain = 1f;

        public bool DriveEyes
        {
            get { return m_DriveEyes; }
            set { m_DriveEyes = value; }
        }

        private MorphArbiter m_ResolvedArbiter;
        private bool[] m_FallbackOriginal;
        private readonly List<ArkitBlendshapeMap.Entry> m_Map = new List<ArkitBlendshapeMap.Entry>();
        private readonly HashSet<int> m_DebiasIndices = new HashSet<int>();
        private readonly ArkitBlendshapeMap.Jaw m_Jaw = new ArkitBlendshapeMap.Jaw();
        private bool m_MapLoaded;

        private float[,] m_Frames;
        private float[] m_ChannelMean;
        private float m_JawSignalMean;
        private float m_Fps = 30f;
        private int m_FrameCount;
        private AudioSource m_Source;
        private bool m_Active;

        // ---- Prefetch cache: send the analysis the moment a clip is queued (typically
        // 0.5-3s+ before playback) — frames are in hand when the first syllable sounds.
        private readonly Dictionary<AudioClip, string> m_PrefetchCache = new Dictionary<AudioClip, string>();
        private readonly HashSet<AudioClip> m_PrefetchInFlight = new HashSet<AudioClip>();
        private readonly Queue<AudioClip> m_PrefetchOrder = new Queue<AudioClip>();
        private const int PrefetchCacheCap = 8;

        /// <summary>Call when a clip enters the playback queue: posts the wav for analysis
        /// in the background, results cached per clip. Idempotent — cached/in-flight clips return immediately.</summary>
        public void Prefetch(AudioClip clip)
        {
            if (clip == null || !m_MapLoaded || m_PrefetchCache.ContainsKey(clip) || m_PrefetchInFlight.Contains(clip))
                return;
            StartCoroutine(FetchIntoCache(clip));
        }

        private IEnumerator FetchIntoCache(AudioClip clip)
        {
            m_PrefetchInFlight.Add(clip);
            m_PrefetchOrder.Enqueue(clip);

            byte[] wav = EncodeWav(clip);
            if (wav != null)
            {
                using (UnityWebRequest req = new UnityWebRequest(m_Endpoint, "POST"))
                {
                    req.uploadHandler = new UploadHandlerRaw(wav);
                    req.downloadHandler = new DownloadHandlerBuffer();
                    req.SetRequestHeader("Content-Type", "audio/wav");
                    req.timeout = m_TimeoutSeconds;
                    yield return req.SendWebRequest();
                    if (req.responseCode == 200)
                    {
                        while (m_PrefetchCache.Count >= PrefetchCacheCap && m_PrefetchOrder.Count > 0)
                        {
                            AudioClip evict = m_PrefetchOrder.Dequeue();
                            m_PrefetchCache.Remove(evict);
                        }
                        m_PrefetchCache[clip] = req.downloadHandler.text;
                    }
                    else
                    {
                        Debug.LogWarning("[A2eLipSyncSource] Prefetch failed (" + req.responseCode + "); will retry at playback time.");
                    }
                }
            }
            m_PrefetchInFlight.Remove(clip);
        }

        private void Awake()
        {
            m_ResolvedArbiter = m_Arbiter != null ? m_Arbiter
                : (m_Renderer != null ? MorphArbiter.For(m_Renderer) : null);
            if (m_FallbackDrivers != null)
            {
                m_FallbackOriginal = new bool[m_FallbackDrivers.Length];
                for (int i = 0; i < m_FallbackDrivers.Length; i++)
                    m_FallbackOriginal[i] = m_FallbackDrivers[i] != null && m_FallbackDrivers[i].enabled;
            }
            LoadMap();
        }

        private void LoadMap()
        {
            m_MapLoaded = false;
            string path = System.IO.Path.Combine(Application.streamingAssetsPath, m_MapPath);
            if (!System.IO.File.Exists(path))
            {
                Debug.LogWarning("[A2eLipSyncSource] Missing mapping file " + path + "; component inactive.");
                return;
            }
            JObject map = JObject.Parse(System.IO.File.ReadAllText(path));
            ArkitBlendshapeMap.Parse(map, ArkitNames.Names, m_Map, m_DebiasIndices, m_Jaw);
            m_MapLoaded = true;
        }

        /// <summary>
        /// Lip-follow entry: the clip is handed to the AudioSource by the caller;
        /// this method only fetches frames in the background and writes the Lip channel in Update.
        /// </summary>
        public void PlayForClip(AudioClip clip, AudioSource source)
        {
            // A previous successful request may have disabled the fallback. Restore it
            // before starting every clip, including when this clip cannot be analysed.
            StopLipSync();
            if (!m_MapLoaded || m_ResolvedArbiter == null || clip == null || source == null)
                return;

            m_Source = source;
            m_Frames = null;
            m_Active = true;                  // Update waits for data; fallback drives meanwhile
            StopCoroutine("FetchFrames");
            StartCoroutine("FetchFrames", clip);
        }

        public void StopLipSync()
        {
            m_Active = false;
            m_Frames = null;
            m_FrameCount = 0;
            StopCoroutine("FetchFrames");
            ZeroLip();
            SetFallback(true);
        }

        private void OnDisable()
        {
            if (Application.isPlaying && m_FallbackOriginal != null) StopLipSync();
        }

        private IEnumerator FetchFrames(AudioClip clip)
        {
            string json = null;

            // Prefetch in flight: wait for it to land (usually a few hundred ms) instead of re-posting.
            if (!m_PrefetchCache.ContainsKey(clip) && m_PrefetchInFlight.Contains(clip))
            {
                float wait0 = Time.time;
                while (!m_PrefetchCache.ContainsKey(clip) && m_PrefetchInFlight.Contains(clip)
                       && Time.time - wait0 < m_TimeoutSeconds)
                    yield return null;
            }

            if (m_PrefetchCache.TryGetValue(clip, out json))
            {
                m_PrefetchCache.Remove(clip);   // single consumption — done clips don't hold memory
            }
            else
            {
                // Original path: no prefetch happened or it failed — analyze at playback time,
                // the first ~0.5s falls back to volume-driven motion.
                byte[] wav = EncodeWav(clip);
                if (wav == null)
                    yield break;

                using (UnityWebRequest req = new UnityWebRequest(m_Endpoint, "POST"))
                {
                    req.uploadHandler = new UploadHandlerRaw(wav);
                    req.downloadHandler = new DownloadHandlerBuffer();
                    req.SetRequestHeader("Content-Type", "audio/wav");
                    req.timeout = m_TimeoutSeconds;
                    yield return req.SendWebRequest();

                    if (req.responseCode != 200)
                    {
                        Debug.LogWarning("[A2eLipSyncSource] Service unreachable (" + req.responseCode + " " + req.error
                            + "); this clip uses the volume fallback.");
                        yield break;
                    }
                    json = req.downloadHandler.text;
                }
            }

            try
            {
                ParseFrames(json);
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[A2eLipSyncSource] Frame parse failed: " + e.Message);
                yield break;
            }

            // Data ready: take over the Lip channel.
            // Do not let a late response disable the fallback after playback has ended.
            if (!m_Active || m_Source == null || !m_Source.isPlaying)
                yield break;
            SetFallback(false);
            Debug.Log("[A2eLipSyncSource] frames ready " + m_FrameCount + "@" + m_Fps + "fps, taking over lip-sync.");
        }

        private void ParseFrames(string json)
        {
            JObject data = JObject.Parse(json);
            string[] names = data["names"].ToObject<string[]>();
            JArray frames = (JArray)data["frames"];
            if (frames == null || frames.Count == 0 || names == null || names.Length == 0)
                throw new System.FormatException("Empty lip-sync frames");
            // Resolve against the returned channel order, not an assumed server order.
            JObject map = JObject.Parse(System.IO.File.ReadAllText(
                System.IO.Path.Combine(Application.streamingAssetsPath, m_MapPath)));
            m_Map.Clear();
            m_DebiasIndices.Clear();
            ArkitBlendshapeMap.Parse(map, names, m_Map, m_DebiasIndices, m_Jaw);
            m_Frames = new float[frames.Count, names.Length];
            for (int f = 0; f < frames.Count; f++)
            {
                JArray w = (JArray)frames[f]["weights"];
                for (int i = 0; i < names.Length && i < w.Count; i++)
                    m_Frames[f, i] = w[i].Value<float>();
            }
            m_FrameCount = frames.Count;
            JToken meta = data["metadata"];
            if (meta != null && meta["fps"] != null)
                m_Fps = meta["fps"].Value<float>();

            m_ChannelMean = new float[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                float sum = 0f;
                for (int f = 0; f < m_FrameCount; f++)
                    sum += m_Frames[f, i];
                m_ChannelMean[i] = sum / Mathf.Max(m_FrameCount, 1);
            }

            float js = 0f;
            for (int f = 0; f < m_FrameCount; f++)
                js += JawSignal(f);
            m_JawSignalMean = js / Mathf.Max(m_FrameCount, 1);
        }

        private float JawSignal(int f)
        {
            float s = m_Jaw.ArkitIndex >= 0 ? m_Frames[f, m_Jaw.ArkitIndex] : 0f;
            for (int k = 0; k < m_Jaw.CompIndex.Length; k++)
                s += m_Frames[f, m_Jaw.CompIndex[k]] * m_Jaw.CompWeight[k];
            return s;
        }

        private void Update()
        {
            if (!m_Active || m_Source == null)
                return;

            // Playback finished (or interrupted): zero the lip shapes, hand back to the fallback.
            if (!m_Source.isPlaying)
            {
                StopLipSync();
                return;
            }

            if (m_Frames == null || m_FrameCount == 0)
                return;   // data not yet in — the fallback is writing

            float pos = Mathf.Clamp(m_Source.time * m_Fps, 0f, m_FrameCount - 1.001f);
            int f0 = (int)pos;
            int f1 = Mathf.Min(f0 + 1, m_FrameCount - 1);
            float frac = pos - f0;

            for (int m = 0; m < m_Map.Count; m++)
            {
                ArkitBlendshapeMap.Entry e = m_Map[m];
                if (!GroupEnabled(e.Group) || string.IsNullOrEmpty(e.Shape))
                    continue;
                int i = e.ArkitIndex;
                float v = Mathf.Lerp(m_Frames[f0, i], m_Frames[f1, i], frac);
                if (m_Debias && m_DebiasIndices.Contains(i))
                    v -= m_ChannelMean[i];
                m_ResolvedArbiter.SetWeight(m_Renderer, e.Shape, MorphChannel.Lip, Mathf.Clamp01(v) * m_Gain * 100f);
            }

            if (m_DriveJaw && !string.IsNullOrEmpty(m_Jaw.Shape))
            {
                float s = Mathf.Lerp(JawSignal(f0), JawSignal(f1), frac);
                if (m_Jaw.Debias)
                    s -= m_JawSignalMean;
                m_ResolvedArbiter.SetWeight(m_Renderer, m_Jaw.Shape, MorphChannel.Lip,
                    Mathf.Clamp01(s * m_Jaw.Gain * m_JawGain) * 100f);
            }
        }

        private void ZeroLip()
        {
            if (m_ResolvedArbiter == null || m_Renderer == null)
                return;
            for (int m = 0; m < m_Map.Count; m++)
                if (!string.IsNullOrEmpty(m_Map[m].Shape))
                    m_ResolvedArbiter.SetWeight(m_Renderer, m_Map[m].Shape, MorphChannel.Lip, 0f);
            if (!string.IsNullOrEmpty(m_Jaw.Shape))
                m_ResolvedArbiter.SetWeight(m_Renderer, m_Jaw.Shape, MorphChannel.Lip, 0f);
        }

        private void SetFallback(bool enabled)
        {
            if (m_FallbackDrivers == null)
                return;
            for (int i = 0; i < m_FallbackDrivers.Length; i++)
                if (m_FallbackDrivers[i] != null)
                    m_FallbackDrivers[i].enabled = enabled
                        && (m_FallbackOriginal == null || i >= m_FallbackOriginal.Length || m_FallbackOriginal[i]);
        }

        private bool GroupEnabled(string group)
        {
            switch (group)
            {
                case "eye": return m_DriveEyes;
                case "brow": return m_DriveBrow;
                case "jaw": return m_DriveJaw;
                default: return m_DriveMouth;
            }
        }

        /// <summary>AudioClip → 16-bit PCM wav bytes (the server reads with soundfile).</summary>
        private static byte[] EncodeWav(AudioClip clip)
        {
            if (clip == null || clip.samples == 0)
                return null;
            float[] samples = new float[clip.samples * clip.channels];
            clip.GetData(samples, 0);

            int dataLen = samples.Length * 2;
            byte[] wav = new byte[44 + dataLen];
            System.Buffer.BlockCopy(System.Text.Encoding.ASCII.GetBytes("RIFF"), 0, wav, 0, 4);
            System.BitConverter.GetBytes(wav.Length - 8).CopyTo(wav, 4);
            System.Buffer.BlockCopy(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "), 0, wav, 8, 8);
            System.BitConverter.GetBytes(16).CopyTo(wav, 16);          // fmt chunk size
            System.BitConverter.GetBytes((short)1).CopyTo(wav, 20);    // PCM
            System.BitConverter.GetBytes((short)clip.channels).CopyTo(wav, 22);
            System.BitConverter.GetBytes(clip.frequency).CopyTo(wav, 24);
            System.BitConverter.GetBytes(clip.frequency * clip.channels * 2).CopyTo(wav, 28);
            System.BitConverter.GetBytes((short)(clip.channels * 2)).CopyTo(wav, 32);
            System.BitConverter.GetBytes((short)16).CopyTo(wav, 34);
            System.Buffer.BlockCopy(System.Text.Encoding.ASCII.GetBytes("data"), 0, wav, 36, 4);
            System.BitConverter.GetBytes(dataLen).CopyTo(wav, 40);
            for (int i = 0; i < samples.Length; i++)
            {
                short s = (short)Mathf.Clamp(samples[i] * 32767f, -32768f, 32767f);
                System.BitConverter.GetBytes(s).CopyTo(wav, 44 + i * 2);
            }
            return wav;
        }
    }
}
