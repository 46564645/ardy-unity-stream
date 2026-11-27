using System.Net.Sockets;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Reference implementation of IBodyEmotionSink for the ARDY motion stream:
    /// translates the character's conversational state and speech emotion into
    /// persona-switching and gesture commands on the stream's control channel.
    ///
    /// Background: the ARDY server switches each character's stance/gesture style
    /// via control packets — `P:&lt;name&gt;` for the persistent persona, `T:&lt;text&gt;` for
    /// a one-shot gesture injection (see docs/architecture.md). This component is
    /// the Unity-side driver of that protocol:
    ///
    ///   IsSpeaking = true   → the talking persona (default "NO"), or an
    ///                         emotion-inflected variant while SetSpeechEmotion
    ///                         is inside its window
    ///   IsListening = true  → the listening persona (or idle)
    ///   neither             → idle
    ///
    /// Link path: this component → TCP 127.0.0.1:6011 → ssh -L tunnel → the
    /// box's ardy_stream control port. TCP rather than UDP because ssh port
    /// forwarding only carries TCP. Reconnects silently on failure — the picture
    /// never breaks because the control channel hiccuped.
    ///
    /// Your app layer sets IsSpeaking/IsListening from whatever dialogue state
    /// machine you run; nothing here knows about your conversation logic.
    /// </summary>
    public class ArdyPersonaSink : MonoBehaviour, IBodyEmotionSink
    {
        [Header("Control channel")]
        [SerializeField] private string m_Host = "127.0.0.1";
        /// <summary>Local tunnel port mapping the box's ardy_stream --ctrl-tcp-port.</summary>
        [SerializeField] private int m_Port = 6011;

        [Header("Persona mapping")]
        /// <summary>Persona while speaking (key in motion_prompts.json).</summary>
        [SerializeField] private string m_SpeakingPersona = "NO";
        /// <summary>Enable a distinct listening persona (off = listening uses idle).</summary>
        [SerializeField] private bool m_UseListeningPersona = false;
        [SerializeField] private string m_ListeningPersona = "listening";
        [SerializeField] private string m_IdlePersona = "idle";
        /// <summary>Minimum seconds between two switches — prevents state jitter from flapping personas.</summary>
        [SerializeField] private float m_MinInterval = 2f;
        /// <summary>Minimum seconds between reconnect attempts.</summary>
        [SerializeField] private float m_ReconnectInterval = 3f;
        [SerializeField] private string m_PromptsFile = "motion_prompts.json";

        [Header("Motion calm (written to MotionStreamReceiver, 0 = no smoothing)")]
        [SerializeField] private float m_SpeakingCalm = 0f;
        [SerializeField] private float m_ListeningCalm = 0.6f;
        [SerializeField] private float m_IdleCalm = 0.35f;

        /// <summary>Set by your app layer: the character is currently vocalizing.</summary>
        public bool IsSpeaking;
        /// <summary>Set by your app layer: the character is in an attentive listening context.</summary>
        public bool IsListening;

        private TcpClient m_Client;
        private MotionStreamReceiver m_Receiver;
        private NetworkStream m_Stream;
        private string m_Sent;
        private float m_NextAllowed;
        private float m_NextConnect;
        private readonly Dictionary<string, string> m_PromptBases = new Dictionary<string, string>();
        private string m_ActionText;
        private string m_ActionKey;
        private bool m_ActionIsHold;
        private float m_ActionUntil;
        private string m_Emotion;
        private float m_EmotionUntil;
        private string m_ManualPersona;

        public string LastSentCommand { get { return m_Sent; } }

        private void Awake()
        {
            m_Receiver = GetComponentInParent<MotionStreamReceiver>();
            if (m_Receiver == null)
                m_Receiver = GetComponentInChildren<MotionStreamReceiver>(true);
            try
            {
                var json = JObject.Parse(File.ReadAllText(Path.Combine(Application.streamingAssetsPath, m_PromptsFile)));
                foreach (var group in new[] { "octants", "modes" })
                {
                    var groupToken = json[group] as JObject;
                    if (groupToken == null) continue;
                    foreach (var item in groupToken.Properties())
                        m_PromptBases[item.Name] = (string)item.Value["base"];
                }
            }
            catch (System.Exception e) { Debug.LogWarning("[ArdyPersonaSink] prompt library read failed: " + e.Message); }
        }

        private void Start()
        {
            Send(Desired(), true);
        }

        private void Update()
        {
            // Connected alone stays true after a peer closes; detect EOF before deduplicating.
            if (m_Client != null && m_Client.Client.Poll(0, SelectMode.SelectRead)
                && m_Client.Client.Available == 0)
                Close();
            string want = Desired();
            if (want != m_Sent && Time.time >= m_NextAllowed)
                Send(want, false);
            if (m_Receiver != null)
                m_Receiver.MotionCalm = DesiredCalm();
        }

        private string Desired()
        {
            if (!string.IsNullOrEmpty(m_ManualPersona)) return "P:" + m_ManualPersona;
            bool speaking = IsSpeaking;
            if (!string.IsNullOrEmpty(m_ActionText) && Time.time < m_ActionUntil)
            {
                // T:'s base phrasing follows the current state: speech uses the persona
                // baseline; outside speech (listening micro-motion etc.) use the
                // listening/idle baseline — otherwise a listening nod gets dragged
                // into the speaking persona's "gesturing while talking" phrasing.
                string baseId = speaking ? m_SpeakingPersona
                    : (m_UseListeningPersona && IsListening ? m_ListeningPersona : m_IdlePersona);
                return "T:" + Prompt(baseId) + " The person stays in place facing forward, hands never touching or crossing the torso. " + m_ActionText + EmotionText();
            }
            if (speaking)
            {
                if (Time.time < m_EmotionUntil && !string.IsNullOrEmpty(m_Emotion))
                    return "T:" + Prompt(m_SpeakingPersona) + " The person talks while standing in place facing forward, hands never touching or crossing the torso." + EmotionText();
                return "P:" + m_SpeakingPersona;
            }
            if (IsListening)
                return "P:" + (m_UseListeningPersona ? m_ListeningPersona : m_IdlePersona);
            return "P:" + m_IdlePersona;
        }

        /// <summary>Motion calm per state: speech uncompressed, everything else lightly compressed as idle.</summary>
        private float DesiredCalm()
        {
            if (!string.IsNullOrEmpty(m_ManualPersona))
                return 0f;
            if (IsSpeaking)
                return m_SpeakingCalm;
            if (m_UseListeningPersona && IsListening)
                return m_ListeningCalm;
            return m_IdleCalm;
        }

        private string Prompt(string id)
        {
            string text;
            return m_PromptBases.TryGetValue(id, out text) ? text : "A person stands relaxed.";
        }

        private string EmotionText()
        {
            return Time.time < m_EmotionUntil && !string.IsNullOrEmpty(m_Emotion)
                ? " The movement expresses a " + m_Emotion + " mood." : string.Empty;
        }

        /// <summary>
        /// IBodyEmotionSink: the consistency fan-out lands here. While the emotion
        /// window lasts, speech persona commands carry a mood clause — the same
        /// emotion that bends the voice and the face bends the body.
        /// </summary>
        public void SetSpeechEmotion(string emotion, float strength, float duration)
        {
            m_Emotion = EmotionSpec.IsKnownKey(emotion) && strength >= 0.2f ? emotion : null;
            m_EmotionUntil = Time.time + Mathf.Clamp(duration, 2f, 20f);
        }

        /// <summary>
        /// Receive a free-text gesture phrase (LLM output or scripted mapping) and
        /// turn it into a T: intent for live generation. Cooldown/dedup belong upstream.
        /// holdSeconds >= 7 is stance-level: within the window, re-fires only renew
        /// the lease instead of re-sending (re-sending would flush+reset the stream
        /// and visibly restart the pose). Long stance actions never interrupt an
        /// in-progress short gesture — they yield and renew on the next re-fire.
        /// </summary>
        public bool RequestAction(string gestureText, float amplitude, float holdSeconds)
        {
            if (string.IsNullOrWhiteSpace(gestureText)) return false;
            string text = System.Text.RegularExpressions.Regex.Replace(gestureText.Trim(), @"\s+", " ");
            if (text.Length > 160) text = text.Substring(0, 160);
            if (text.Length == 0) return false;
            string key = text.ToLowerInvariant();
            float dur = Mathf.Clamp(holdSeconds > 0f ? holdSeconds : 6f, 4f, 10f);
            bool isHold = holdSeconds >= 7f;
            if (key == m_ActionKey && Time.time < m_ActionUntil)
            {
                m_ActionUntil = Time.time + dur;
                return true;
            }
            if (isHold && !m_ActionIsHold && m_ActionText != null && Time.time < m_ActionUntil)
                return true;
            string vigor = amplitude >= 1.15f ? " Make the gesture emphatic." : amplitude <= 0.6f ? " Make the gesture small." : string.Empty;
            m_ActionText = char.ToUpperInvariant(text[0]) + text.Substring(1) + "." + vigor;
            m_ActionKey = key;
            m_ActionIsHold = isHold;
            m_ActionUntil = Time.time + dur;
            return true;
        }

        /// <summary>Manually pin a persona (diagnostics); pass empty to resume automatic behavior.</summary>
        public void SetPersona(string personaName)
        {
            m_ManualPersona = personaName;
            if (string.IsNullOrEmpty(personaName))
            {
                m_Sent = null;
                return;
            }
            Send("P:" + personaName, true);
        }

        private void Send(string persona, bool force)
        {
            if (string.IsNullOrEmpty(persona))
                return;
            if (!force && persona == m_Sent)
                return;
            if (!EnsureConnected())
                return;
            try
            {
                byte[] data = System.Text.Encoding.UTF8.GetBytes(persona + "\n");
                m_Stream.Write(data, 0, data.Length);
                m_Stream.Flush();
                m_Sent = persona;
                m_NextAllowed = Time.time + Mathf.Max(0f, m_MinInterval);
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[ArdyPersonaSink] send failed, will reconnect: " + e.Message);
                Close();
            }
        }

        private bool EnsureConnected()
        {
            if (m_Client != null && m_Client.Connected)
                return true;
            if (Time.time < m_NextConnect)
                return false;
            m_NextConnect = Time.time + Mathf.Max(0.5f, m_ReconnectInterval);
            try
            {
                m_Client = new TcpClient();
                m_Client.NoDelay = true;
                m_Client.Connect(m_Host, m_Port);
                m_Stream = m_Client.GetStream();
                return true;
            }
            catch
            {
                Close();
                return false;
            }
        }

        private void Close()
        {
            try { if (m_Stream != null) m_Stream.Close(); } catch { }
            try { if (m_Client != null) m_Client.Close(); } catch { }
            m_Stream = null;
            m_Client = null;
            m_Sent = null;
        }

        private void OnDestroy()
        {
            Close();
        }
    }
}
