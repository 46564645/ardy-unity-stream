using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace EmbodiedHuman
{
    /// <summary>
    /// Param applier: lands the params declared in param_manifest.json onto the
    /// rig's channels. Coroutine-lerped transitions; on continuous Apply calls the
    /// new target replaces the old one (no queueing).
    /// All blendshape writes go through MorphArbiter.
    ///
    /// Supported param types in the manifest:
    ///   blendshape / bone / material / root_scale / light / camera / anim
    ///
    /// This is the rig-facing muscle of the consistency layer. Control code above
    /// it speaks in semantic parameter ids ("expr_smile"); this component is the
    /// only place that knows what those mean on a specific character.
    /// </summary>
    public class AvatarParamApplier : MonoBehaviour
    {
        [Header("Configuration")]
        [SerializeField] private string m_ManifestFile = "param_manifest.json";
        /// <summary>The actor this instance plays: a / b. Params whose manifest entry lists actors are only open to those listed.</summary>
        [SerializeField] private string m_Actor = "b";
        [SerializeField] private Transform m_Root;
        [SerializeField] private MorphArbiter m_MorphArbiter;
        [SerializeField] private Animator m_Animator;
        [SerializeField] private Light m_Light;
        [SerializeField] private Camera m_Camera;
        [SerializeField] private float m_TransitionSeconds = 1.5f;
        [SerializeField] private bool m_LogSkippedParams = true;

        /// <summary>Fired when one Apply transition completes; payload is a snapshot of all current param values.</summary>
        public event Action<Dictionary<string, float>> ParamsApplied;

        private ParamManifest m_Manifest;
        private readonly Dictionary<string, ParamBinding> m_Bindings = new Dictionary<string, ParamBinding>();
        private readonly Dictionary<string, float> m_Current = new Dictionary<string, float>();
        private readonly Dictionary<string, float> m_Target = new Dictionary<string, float>();
        private readonly Dictionary<string, int> m_RequestOrder = new Dictionary<string, int>();
        private int m_RequestSequence;

        private SkinnedMeshRenderer[] m_Renderers = new SkinnedMeshRenderer[0];
        private readonly Dictionary<string, Transform> m_Bones = new Dictionary<string, Transform>();
        private readonly HashSet<string> m_AnimatorParams = new HashSet<string>();

        private Vector3 m_InitialRootScale = Vector3.one;
        private Color m_InitialLightColor = Color.white;
        private bool m_LightCaptured;
        private Vector3 m_InitialCameraPosition;
        private Quaternion m_InitialCameraRotation = Quaternion.identity;
        private bool m_CameraCaptured;

        private Coroutine m_ApplyRoutine;
        private int m_ApplyVersion;
        private Coroutine m_ExpressionRoutine;
        private Coroutine m_ReloadRetryRoutine;
        private readonly HashSet<string> m_TransientExpressions = new HashSet<string>();

        public ParamManifest Manifest
        {
            get { return m_Manifest; }
        }

        /// <summary>The actor this instance plays (a / b); the manifest's actors filter matches it.</summary>
        public string Actor
        {
            get { return m_Actor; }
        }

        public float TransitionSeconds
        {
            get { return m_TransitionSeconds; }
            set { m_TransitionSeconds = Mathf.Max(0f, value); }
        }

        public bool IsApplying
        {
            get { return m_ApplyRoutine != null || m_ExpressionRoutine != null; }
        }

        private void Awake()
        {
            if (m_Root == null)
                m_Root = transform;

            if (m_Animator == null)
                m_Animator = GetComponentInChildren<Animator>(true);

            if (m_Light == null)
                m_Light = GetComponentInChildren<Light>(true);
            if (m_Camera == null)
                m_Camera = GetComponentInChildren<Camera>(true);

            m_InitialRootScale = m_Root != null ? m_Root.localScale : Vector3.one;
            if (m_Light != null)
            {
                m_InitialLightColor = m_Light.color;
                m_LightCaptured = true;
            }
            if (m_Camera != null)
            {
                m_InitialCameraPosition = m_Camera.transform.localPosition;
                m_InitialCameraRotation = m_Camera.transform.localRotation;
                m_CameraCaptured = true;
            }

            CacheAnimatorParams();
            ReloadManifest();
        }

        private void OnDisable()
        {
            StopTransientExpressions();
            if (m_ApplyRoutine != null)
            {
                StopCoroutine(m_ApplyRoutine);
                m_ApplyRoutine = null;
            }
        }

        /// <summary>
        /// Re-read the manifest and rebuild bindings. Editing the manifest then
        /// calling this is enough — no code changes needed.
        /// </summary>
        public void ReloadManifest()
        {
            StopTransientExpressions();
            if (m_ApplyRoutine != null)
            {
                StopCoroutine(m_ApplyRoutine);
                m_ApplyRoutine = null;
            }

            string path = Path.Combine(Application.streamingAssetsPath, m_ManifestFile);
            ParamManifest manifest = ParamManifest.Load(path);
            if (manifest == null)
            {
                Debug.LogError("[AvatarParamApplier] manifest load failed, params will not apply: " + path);
                // The file may be mid-rewrite by a hot edit — retry in 5s rather than
                // losing the expression chain for the whole session.
                if (m_ReloadRetryRoutine == null)
                    m_ReloadRetryRoutine = StartCoroutine(CoRetryManifest());
                return;
            }

            m_Manifest = manifest;
            m_Bindings.Clear();
            m_Renderers = m_Root != null
                ? m_Root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                : new SkinnedMeshRenderer[0];

            CacheBones();
            CacheAnimatorParams();

            List<string> staleTargets = new List<string>();
            foreach (string id in m_Target.Keys)
            {
                if (m_Manifest.Find(id) == null)
                    staleTargets.Add(id);
            }
            for (int i = 0; i < staleTargets.Count; i++)
            {
                m_Target.Remove(staleTargets[i]);
                m_RequestOrder.Remove(staleTargets[i]);
            }

            for (int i = 0; i < m_Manifest.Parameters.Count; i++)
            {
                ParamDef def = m_Manifest.Parameters[i];
                ParamBinding binding = Resolve(def);
                m_Bindings[def.Id] = binding;

                if (!m_Current.ContainsKey(def.Id))
                    m_Current[def.Id] = def.Default;

                if (binding.SkipReason != null && m_LogSkippedParams)
                    Debug.LogWarning("[AvatarParamApplier] Skipping param " + def.Id + ": " + binding.SkipReason);
            }

            Debug.Log("[AvatarParamApplier] manifest v" + m_Manifest.Version + " loaded, "
                + m_Manifest.Parameters.Count + " params, " + CountReady() + " applicable.");
        }

        private IEnumerator CoRetryManifest()
        {
            yield return new WaitForSeconds(5f);
            m_ReloadRetryRoutine = null;
            ReloadManifest();
        }

        /// <summary>
        /// Apply a set of params. Params absent from the input stay unchanged (sparse semantics).
        /// </summary>
        public void Apply(IDictionary<string, float> parameters)
        {
            if (m_Manifest == null || parameters == null || parameters.Count == 0)
                return;

            int accepted = 0;
            Dictionary<string, float> expressions = new Dictionary<string, float>();
            foreach (KeyValuePair<string, float> pair in parameters)
            {
                ParamDef def = m_Manifest.Find(pair.Key);
                if (def == null)
                {
                    Debug.LogWarning("[AvatarParamApplier] param not declared in manifest, dropped: " + pair.Key);
                    continue;
                }

                ParamBinding binding;
                if (!m_Bindings.TryGetValue(def.Id, out binding) || binding.SkipReason != null)
                    continue;

                if (def.Id.StartsWith("expr_", StringComparison.Ordinal))
                {
                    expressions[def.Id] = def.ClampDelta(pair.Value);
                    // Expressions are transient. Retaining them in m_Target causes every
                    // later sparse Apply to resurrect old emotions during its transition.
                    m_Target.Remove(def.Id);
                    m_RequestOrder.Remove(def.Id);
                    continue;
                }

                m_Target[def.Id] = def.ClampDelta(pair.Value);
                m_RequestOrder[def.Id] = ++m_RequestSequence;
                if (!m_Current.ContainsKey(def.Id))
                    m_Current[def.Id] = def.Default;
                accepted++;
            }

            if (expressions.Count > 0)
                PlayTransientExpressions(expressions);
            if (accepted == 0)
                return;

            m_ApplyVersion++;
            if (m_ApplyRoutine != null)
                StopCoroutine(m_ApplyRoutine);

            if (m_TransitionSeconds <= 0f)
            {
                ApplyTargetsImmediately();
                return;
            }

            m_ApplyRoutine = StartCoroutine(CoApply(m_ApplyVersion));
        }

        public void Apply(string id, float value)
        {
            Apply(new Dictionary<string, float> { { id, value } });
        }

        /// <summary>Cross-instance expression claims: the same expr belongs to one applier at a time (two characters never pull the same face simultaneously).</summary>
        private static readonly Dictionary<string, KeyValuePair<AvatarParamApplier, float>> s_ExprClaims =
            new Dictionary<string, KeyValuePair<AvatarParamApplier, float>>();
        /// <summary>Claim duration covers the whole expression envelope (attack+hold+release ≈ 1.4s), with margin.</summary>
        private const float ExprClaimSeconds = 1.6f;

        private void PlayTransientExpressions(Dictionary<string, float> expressions)
        {
            StopTransientExpressions();

            // Expressions currently claimed by another instance are skipped this round:
            // first come first served — the later speaker simply gets one expression less.
            var blocked = new List<string>();
            foreach (var pair in expressions)
            {
                KeyValuePair<AvatarParamApplier, float> claim;
                if (s_ExprClaims.TryGetValue(pair.Key, out claim)
                    && claim.Key != null && claim.Key != this && Time.time < claim.Value)
                    blocked.Add(pair.Key);
            }
            if (blocked.Count > 0)
            {
                Debug.Log("[AvatarParamApplier] expressions claimed by another instance, skipped: " + string.Join(", ", blocked));
                foreach (string id in blocked) expressions.Remove(id);
            }
            if (expressions.Count == 0)
                return;

            foreach (string id in expressions.Keys)
            {
                m_TransientExpressions.Add(id);
                s_ExprClaims[id] = new KeyValuePair<AvatarParamApplier, float>(this, Time.time + ExprClaimSeconds);
            }
            m_ExpressionRoutine = StartCoroutine(CoExpressions(expressions));
        }

        private IEnumerator CoExpressions(Dictionary<string, float> expressions)
        {
            // Short facial response: ease in, briefly hold, then release. Identity/Idle,
            // lip-sync and blink channels are not cleared or changed by this envelope.
            const float attack = 0.20f, hold = 0.65f, release = 0.55f;
            float elapsed = 0f;
            var values = new Dictionary<string, float>();
            while (elapsed < attack + hold + release)
            {
                float amount = elapsed < attack ? Mathf.SmoothStep(0f, 1f, elapsed / attack)
                    : elapsed < attack + hold ? 1f
                    : Mathf.SmoothStep(1f, 0f, (elapsed - attack - hold) / release);
                foreach (var pair in expressions)
                {
                    values[pair.Key] = pair.Value * amount;
                    m_Current[pair.Key] = values[pair.Key];
                }
                ApplyMorphsToChannel(values, MorphChannel.Expression);
                elapsed += Time.deltaTime;
                yield return null;
            }
            ClearTransientExpressions();
            m_ExpressionRoutine = null;
        }

        private void StopTransientExpressions()
        {
            if (m_ExpressionRoutine != null) StopCoroutine(m_ExpressionRoutine);
            m_ExpressionRoutine = null;
            ClearTransientExpressions();
        }

        private void ClearTransientExpressions()
        {
            if (m_TransientExpressions.Count == 0) return;
            var zeros = new Dictionary<string, float>();
            foreach (string id in m_TransientExpressions)
            {
                zeros[id] = 0f;
                m_Current[id] = 0f;
                // Release claims on early clear too: only withdraw our own claims, never others'.
                KeyValuePair<AvatarParamApplier, float> claim;
                if (s_ExprClaims.TryGetValue(id, out claim) && claim.Key == this)
                    s_ExprClaims.Remove(id);
            }
            ApplyMorphsToChannel(zeros, MorphChannel.Expression);
            m_TransientExpressions.Clear();
        }

        /// <summary>
        /// Write a set of params' blendshape targets directly into the given channel
        /// (no transition coroutine, immediate). Morph targets only; other types ignored.
        /// Used by the personality baseline writing to MorphChannel.Idle.
        /// </summary>
        public void ApplyMorphsToChannel(IDictionary<string, float> parameters, MorphChannel channel)
        {
            if (m_Manifest == null || parameters == null || m_MorphArbiter == null)
                return;

            foreach (KeyValuePair<string, float> pair in parameters)
            {
                ParamDef def = m_Manifest.Find(pair.Key);
                if (def == null)
                    continue;

                ParamBinding binding;
                if (!m_Bindings.TryGetValue(def.Id, out binding) || binding.SkipReason != null)
                    continue;

                float normalized = Normalize(def, pair.Value);
                for (int i = 0; i < binding.Morphs.Count; i++)
                {
                    MorphBinding morph = binding.Morphs[i];
                    m_MorphArbiter.SetWeight(morph.Renderer, morph.Index, channel,
                        normalized * 100f * morph.Weight);
                }
            }
        }

        /// <summary>Clear a morph channel (through the arbiter), e.g. before rewriting the personality baseline.</summary>
        public void ClearMorphChannel(MorphChannel channel)
        {
            if (m_MorphArbiter != null)
                m_MorphArbiter.ClearChannel(channel);
        }

        /// <summary>
        /// Return all params to manifest defaults.
        /// </summary>
        public void ResetToDefault(bool instant = false)
        {
            StopTransientExpressions();
            if (m_Manifest == null)
                return;

            Dictionary<string, float> defaults = new Dictionary<string, float>();
            for (int i = 0; i < m_Manifest.Parameters.Count; i++)
            {
                ParamDef def = m_Manifest.Parameters[i];
                ParamBinding binding;
                if (m_Bindings.TryGetValue(def.Id, out binding) && binding.SkipReason == null)
                    defaults[def.Id] = def.Default;
            }

            m_RequestOrder.Clear();
            m_RequestSequence = 0;

            if (instant)
            {
                foreach (KeyValuePair<string, float> pair in defaults)
                {
                    m_Current[pair.Key] = pair.Value;
                    m_Target[pair.Key] = pair.Value;
                    ApplyParam(pair.Key, pair.Value);
                }
                ParamsApplied?.Invoke(new Dictionary<string, float>(m_Current));
                return;
            }

            Apply(defaults);
        }

        public float GetValue(string id)
        {
            float value;
            return m_Current.TryGetValue(id, out value) ? value : 0f;
        }

        public Dictionary<string, float> Snapshot()
        {
            return new Dictionary<string, float>(m_Current);
        }

        private IEnumerator CoApply(int version)
        {
            Dictionary<string, float> start = new Dictionary<string, float>(m_Current);
            List<string> order = OrderedIds();
            float elapsed = 0f;
            float duration = Mathf.Max(0.0001f, m_TransitionSeconds);

            while (elapsed < duration)
            {
                elapsed += Time.deltaTime;
                float t = Mathf.Clamp01(elapsed / duration);
                float smooth = t * t * (3f - 2f * t);

                for (int i = 0; i < order.Count; i++)
                {
                    string id = order[i];
                    float target = m_Target[id];
                    float from;
                    if (!start.TryGetValue(id, out from))
                        from = m_Current.ContainsKey(id) ? m_Current[id] : target;

                    float value = Mathf.Lerp(from, target, smooth);
                    m_Current[id] = value;
                    ApplyParam(id, value);
                }

                yield return null;
            }

            for (int i = 0; i < order.Count; i++)
            {
                string id = order[i];
                m_Current[id] = m_Target[id];
                ApplyParam(id, m_Target[id]);
            }

            m_ApplyRoutine = null;

            if (version != m_ApplyVersion)
                yield break;

            Dictionary<string, float> snapshot = new Dictionary<string, float>(m_Current);
            Debug.Log("[AvatarParamApplier] apply complete: " + Format(snapshot));
            ParamsApplied?.Invoke(snapshot);
        }

        /// <summary>
        /// Param ids ordered "last requested sorts last". When several params write the
        /// same blendshape, the later write wins — so the most recently Applied param
        /// overrides earlier ones.
        /// </summary>
        private List<string> OrderedIds()
        {
            List<string> ids = new List<string>(m_Target.Keys);
            ids.Sort((a, b) => OrderOf(a).CompareTo(OrderOf(b)));
            return ids;
        }

        private int OrderOf(string id)
        {
            int order;
            return m_RequestOrder.TryGetValue(id, out order) ? order : 0;
        }

        private void ApplyTargetsImmediately()
        {
            List<string> order = OrderedIds();
            for (int i = 0; i < order.Count; i++)
            {
                string id = order[i];
                m_Current[id] = m_Target[id];
                ApplyParam(id, m_Target[id]);
            }

            m_ApplyRoutine = null;
            Dictionary<string, float> snapshot = new Dictionary<string, float>(m_Current);
            Debug.Log("[AvatarParamApplier] apply complete (instant): " + Format(snapshot));
            ParamsApplied?.Invoke(snapshot);
        }

        private void ApplyParam(string id, float value)
        {
            ParamBinding binding;
            if (!m_Bindings.TryGetValue(id, out binding) || binding.SkipReason != null)
                return;

            ParamDef def = binding.Def;

            if (binding.Morphs.Count > 0)
            {
                float normalized = Normalize(def, value);
                for (int i = 0; i < binding.Morphs.Count; i++)
                {
                    MorphBinding morph = binding.Morphs[i];
                    m_MorphArbiter.SetWeight(morph.Renderer, morph.Index, MorphChannel.Expression,
                        normalized * 100f * morph.Weight);
                }
            }

            for (int i = 0; i < binding.Bones.Count; i++)
                ApplyBone(binding.Bones[i], value);

            for (int i = 0; i < binding.Materials.Count; i++)
                ApplyMaterial(def, binding.Materials[i], value);

            if (binding.RootScale && m_Root != null)
                m_Root.localScale = m_InitialRootScale * value;

            if (binding.Light && m_Light != null)
            {
                float v = Mathf.Clamp01(value);
                m_Light.color = v < 0.5f
                    ? Color.Lerp(def.ColorCool, m_InitialLightColor, v * 2f)
                    : Color.Lerp(m_InitialLightColor, def.ColorWarm, (v - 0.5f) * 2f);
            }

            if (binding.Camera && m_Camera != null)
            {
                float yaw = value * def.YawDegrees;
                float height = value * def.HeightMeters;
                m_Camera.transform.localRotation = m_InitialCameraRotation * Quaternion.Euler(0f, yaw, 0f);
                m_Camera.transform.localPosition = m_InitialCameraPosition + Vector3.up * height;
            }

            if (binding.AnimatorParam != null && m_Animator != null)
            {
                m_Animator.SetFloat(binding.AnimatorParam, value);
            }
        }

        private static void ApplyBone(BoneBinding binding, float value)
        {
            if (binding.Transform == null)
                return;

            if (binding.IsScale)
            {
                Vector3 scale = binding.RestScale;
                float factor = 1f + value * binding.Factor;
                if (binding.Axis == BoneAxis.ScaleX) scale.x *= factor;
                else if (binding.Axis == BoneAxis.ScaleY) scale.y *= factor;
                else scale.z *= factor;
                binding.Transform.localScale = scale;
                return;
            }

            float angle = value * binding.Rotation;
            Quaternion delta = Quaternion.identity;
            if (binding.Axis == BoneAxis.X) delta = Quaternion.Euler(angle, 0f, 0f);
            else if (binding.Axis == BoneAxis.Y) delta = Quaternion.Euler(0f, angle, 0f);
            else if (binding.Axis == BoneAxis.Z) delta = Quaternion.Euler(0f, 0f, angle);
            binding.Transform.localRotation = binding.RestRotation * delta;
        }

        private void ApplyMaterial(ParamDef def, MaterialBinding binding, float value)
        {
            if (binding.Renderer == null || binding.Property == null)
                return;

            Color tint = value < 0f
                ? Color.Lerp(Color.white, def.ColorPale, -value)
                : Color.Lerp(Color.white, def.ColorWarm, value);

            Color color = new Color(
                binding.BaseColor.r * tint.r,
                binding.BaseColor.g * tint.g,
                binding.BaseColor.b * tint.b,
                binding.BaseColor.a);

            binding.Block.SetColor(binding.Property, color);
            binding.Renderer.SetPropertyBlock(binding.Block, binding.MaterialIndex);
        }

        private ParamBinding Resolve(ParamDef def)
        {
            ParamBinding binding = new ParamBinding { Def = def };

            string missing;
            if (!CheckRequires(def, out missing))
            {
                binding.SkipReason = "requirement unmet: " + missing;
                return binding;
            }

            if (!ActorAllowed(def))
            {
                binding.SkipReason = "param not open to actor " + m_Actor;
                return binding;
            }

            string type = (def.Type ?? string.Empty).ToLowerInvariant();
            switch (type)
            {
                case "blendshape":
                    ResolveMorphs(def, binding);
                    break;
                case "bone":
                    ResolveBones(def, binding);
                    break;
                case "material":
                    ResolveMaterials(def, binding);
                    break;
                case "root_scale":
                    binding.RootScale = true;
                    break;
                case "light":
                    ResolveLight(def, binding);
                    break;
                case "camera":
                    ResolveCamera(def, binding);
                    break;
                case "anim":
                    ResolveAnimator(def, binding);
                    break;
                default:
                    binding.SkipReason = "unknown type: " + def.Type;
                    break;
            }

            if (binding.SkipReason == null && binding.IsEmpty)
                binding.SkipReason = "no usable target";

            return binding;
        }

        private void ResolveMorphs(ParamDef def, ParamBinding binding)
        {
            if (m_MorphArbiter == null)
            {
                for (int i = 0; i < m_Renderers.Length && m_MorphArbiter == null; i++)
                    m_MorphArbiter = MorphArbiter.For(m_Renderers[i]);
            }

            if (m_MorphArbiter == null)
            {
                binding.SkipReason = "no MorphArbiter found";
                return;
            }

            for (int t = 0; t < def.Targets.Count; t++)
            {
                ParamTarget target = def.Targets[t];
                if (string.IsNullOrEmpty(target.Morph))
                    continue;

                string suffix = MorphSuffix(target.Morph);
                for (int r = 0; r < m_Renderers.Length; r++)
                {
                    SkinnedMeshRenderer renderer = m_Renderers[r];
                    int index = FindBlendShapeIndex(renderer, target.Morph, suffix);
                    if (index >= 0)
                        binding.Morphs.Add(new MorphBinding(renderer, index, target.Weight));
                }
            }
        }

        private void ResolveBones(ParamDef def, ParamBinding binding)
        {
            for (int i = 0; i < def.Targets.Count; i++)
            {
                ParamTarget target = def.Targets[i];
                if (string.IsNullOrEmpty(target.Bone))
                    continue;

                Transform bone;
                if (!m_Bones.TryGetValue(target.Bone, out bone))
                    continue;

                BoneAxis axis;
                if (!TryParseAxis(target.Axis, out axis))
                    continue;

                bool isScale = axis == BoneAxis.ScaleX || axis == BoneAxis.ScaleY || axis == BoneAxis.ScaleZ;
                binding.Bones.Add(new BoneBinding
                {
                    Transform = bone,
                    Axis = axis,
                    IsScale = isScale,
                    Rotation = target.Rotation,
                    Factor = target.Factor,
                    RestRotation = bone.localRotation,
                    RestScale = bone.localScale
                });
            }
        }

        private void ResolveMaterials(ParamDef def, ParamBinding binding)
        {
            Renderer[] renderers = m_Root != null
                ? m_Root.GetComponentsInChildren<Renderer>(true)
                : new Renderer[0];

            for (int t = 0; t < def.Targets.Count; t++)
            {
                ParamTarget target = def.Targets[t];
                if (string.IsNullOrEmpty(target.Material) || string.IsNullOrEmpty(target.Property))
                    continue;

                for (int r = 0; r < renderers.Length; r++)
                {
                    Renderer renderer = renderers[r];
                    Material[] materials = renderer.sharedMaterials;
                    for (int m = 0; m < materials.Length; m++)
                    {
                        Material material = materials[m];
                        if (material == null || material.name != target.Material)
                            continue;
                        if (!material.HasProperty(target.Property))
                            continue;

                        binding.Materials.Add(new MaterialBinding
                        {
                            Renderer = renderer,
                            MaterialIndex = m,
                            Property = target.Property,
                            Block = new MaterialPropertyBlock(),
                            BaseColor = material.GetColor(target.Property)
                        });
                    }
                }
            }
        }

        private void ResolveLight(ParamDef def, ParamBinding binding)
        {
            if (m_Light == null && !string.IsNullOrEmpty(def.Target))
            {
                GameObject go = GameObject.Find(def.Target);
                if (go != null)
                    m_Light = go.GetComponent<Light>();
            }

            if (m_Light == null)
            {
                binding.SkipReason = "no Light found: " + def.Target;
                return;
            }

            if (!m_LightCaptured)
            {
                m_InitialLightColor = m_Light.color;
                m_LightCaptured = true;
            }
            binding.Light = true;
        }

        private void ResolveCamera(ParamDef def, ParamBinding binding)
        {
            if (m_Camera == null && !string.IsNullOrEmpty(def.Target))
            {
                GameObject go = GameObject.Find(def.Target);
                if (go != null)
                    m_Camera = go.GetComponent<Camera>();
            }

            if (m_Camera == null)
            {
                binding.SkipReason = "no Camera found: " + def.Target;
                return;
            }

            if (!m_CameraCaptured)
            {
                m_InitialCameraPosition = m_Camera.transform.localPosition;
                m_InitialCameraRotation = m_Camera.transform.localRotation;
                m_CameraCaptured = true;
            }
            binding.Camera = true;
        }

        private void ResolveAnimator(ParamDef def, ParamBinding binding)
        {
            if (string.IsNullOrEmpty(def.AnimatorParam))
            {
                binding.SkipReason = "anim param missing animatorParam";
                return;
            }

            if (m_Animator == null)
            {
                binding.SkipReason = "no Animator found";
                return;
            }

            if (!m_AnimatorParams.Contains(def.AnimatorParam))
            {
                binding.SkipReason = "Animator has no param " + def.AnimatorParam;
                return;
            }

            binding.AnimatorParam = def.AnimatorParam;
        }

        /// <summary>
        /// Params with actors listed in the manifest are only open to those actors;
        /// unlisted params are available to everyone.
        /// </summary>
        private bool ActorAllowed(ParamDef def)
        {
            if (def.Actors == null || def.Actors.Count == 0)
                return true;

            string actor = (m_Actor ?? string.Empty).Trim().ToLowerInvariant();
            for (int i = 0; i < def.Actors.Count; i++)
            {
                if (string.Equals((def.Actors[i] ?? string.Empty).Trim(), actor, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private bool CheckRequires(ParamDef def, out string missing)
        {
            missing = null;
            for (int i = 0; i < def.Requires.Count; i++)
            {
                string requirement = def.Requires[i];
                if (!IsRequirementMet(requirement, def))
                {
                    missing = requirement;
                    return false;
                }
            }
            return true;
        }

        private bool IsRequirementMet(string requirement, ParamDef def)
        {
            switch (requirement)
            {
                case "face_bones":
                    if (def.Targets.Count == 0)
                        return false;
                    for (int i = 0; i < def.Targets.Count; i++)
                    {
                        string boneName = def.Targets[i].Bone;
                        if (string.IsNullOrEmpty(boneName) || !m_Bones.ContainsKey(boneName))
                            return false;
                    }
                    return true;

                case "blink_morphs":
                    return HasMorphContaining("EyeBlink") || HasMorphContaining("EyesClosed");

                case "jaw_morph":
                    return HasMorphContaining("JawOpen");

                case "hair":
                    return HasMaterialContaining("Hair") || HasRendererContaining("Hair");

                default:
                    return false;
            }
        }

        private bool HasMorphContaining(string keyword)
        {
            for (int r = 0; r < m_Renderers.Length; r++)
            {
                Mesh mesh = m_Renderers[r].sharedMesh;
                if (mesh == null)
                    continue;
                for (int i = 0; i < mesh.blendShapeCount; i++)
                {
                    if (mesh.GetBlendShapeName(i).IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            return false;
        }

        private bool HasMaterialContaining(string keyword)
        {
            for (int r = 0; r < m_Renderers.Length; r++)
            {
                Material[] materials = m_Renderers[r].sharedMaterials;
                for (int m = 0; m < materials.Length; m++)
                {
                    if (materials[m] != null &&
                        materials[m].name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            return false;
        }

        private bool HasRendererContaining(string keyword)
        {
            for (int r = 0; r < m_Renderers.Length; r++)
            {
                if (m_Renderers[r].name.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private void CacheBones()
        {
            m_Bones.Clear();
            if (m_Root == null)
                return;

            Transform[] transforms = m_Root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < transforms.Length; i++)
            {
                if (!m_Bones.ContainsKey(transforms[i].name))
                    m_Bones.Add(transforms[i].name, transforms[i]);
            }
        }

        private void CacheAnimatorParams()
        {
            m_AnimatorParams.Clear();
            if (m_Animator == null)
                return;

            AnimatorControllerParameter[] parameters = m_Animator.parameters;
            for (int i = 0; i < parameters.Length; i++)
                m_AnimatorParams.Add(parameters[i].name);
        }

        private int CountReady()
        {
            int count = 0;
            foreach (KeyValuePair<string, ParamBinding> pair in m_Bindings)
            {
                if (pair.Value.SkipReason == null)
                    count++;
            }
            return count;
        }

        private static float Normalize(ParamDef def, float value)
        {
            if (def.Max <= def.Min)
                return Mathf.Clamp01(value);
            return Mathf.Clamp01((value - def.Min) / (def.Max - def.Min));
        }

        private static string MorphSuffix(string morph)
        {
            int index = morph.LastIndexOf("__", StringComparison.Ordinal);
            return index >= 0 ? morph.Substring(index + 2) : morph;
        }

        private static int FindBlendShapeIndex(SkinnedMeshRenderer renderer, string fullName, string suffix)
        {
            if (renderer == null || renderer.sharedMesh == null)
                return -1;

            Mesh mesh = renderer.sharedMesh;
            int exact = mesh.GetBlendShapeIndex(fullName);
            if (exact >= 0)
                return exact;

            for (int i = 0; i < mesh.blendShapeCount; i++)
            {
                string name = mesh.GetBlendShapeName(i);
                int split = name.LastIndexOf("__", StringComparison.Ordinal);
                string nameSuffix = split >= 0 ? name.Substring(split + 2) : name;
                if (nameSuffix == suffix)
                    return i;
            }

            return -1;
        }

        private static bool TryParseAxis(string axis, out BoneAxis result)
        {
            switch ((axis ?? string.Empty).ToLowerInvariant())
            {
                case "x": result = BoneAxis.X; return true;
                case "y": result = BoneAxis.Y; return true;
                case "z": result = BoneAxis.Z; return true;
                case "scale_x": result = BoneAxis.ScaleX; return true;
                case "scale_y": result = BoneAxis.ScaleY; return true;
                case "scale_z": result = BoneAxis.ScaleZ; return true;
                default: result = BoneAxis.X; return false;
            }
        }

        private static string Format(Dictionary<string, float> values)
        {
            List<string> parts = new List<string>();
            foreach (KeyValuePair<string, float> pair in values)
                parts.Add(pair.Key + "=" + pair.Value.ToString("0.00"));
            return string.Join(", ", parts.ToArray());
        }

        private enum BoneAxis
        {
            X,
            Y,
            Z,
            ScaleX,
            ScaleY,
            ScaleZ
        }

        private class ParamBinding
        {
            public ParamDef Def;
            public string SkipReason;
            public bool RootScale;
            public bool Light;
            public bool Camera;
            public string AnimatorParam;
            public readonly List<MorphBinding> Morphs = new List<MorphBinding>();
            public readonly List<BoneBinding> Bones = new List<BoneBinding>();
            public readonly List<MaterialBinding> Materials = new List<MaterialBinding>();

            public bool IsEmpty
            {
                get
                {
                    return Morphs.Count == 0 && Bones.Count == 0 && Materials.Count == 0
                        && !RootScale && !Light && !Camera && AnimatorParam == null;
                }
            }
        }

        private class MorphBinding
        {
            public readonly SkinnedMeshRenderer Renderer;
            public readonly int Index;
            public readonly float Weight;

            public MorphBinding(SkinnedMeshRenderer renderer, int index, float weight)
            {
                Renderer = renderer;
                Index = index;
                Weight = weight;
            }
        }

        private class BoneBinding
        {
            public Transform Transform;
            public BoneAxis Axis;
            public bool IsScale;
            public float Rotation;
            public float Factor;
            public Quaternion RestRotation;
            public Vector3 RestScale;
        }

        private class MaterialBinding
        {
            public Renderer Renderer;
            public int MaterialIndex;
            public string Property;
            public MaterialPropertyBlock Block;
            public Color BaseColor;
        }
    }
}
