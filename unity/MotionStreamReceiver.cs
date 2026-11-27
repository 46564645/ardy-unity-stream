using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;

/// <summary>
/// 外部生成式动作流接收器（ARDY/SOMA）：UDP 收 SOMA 全局旋转帧 →
/// 驱动一个运行时构建的 SOMA 源人形骨架 → 经 Unity 原生 HumanPoseHandler（Mecanim 肌肉空间）
/// 重定向到目标角色。与目录动作线路互斥：配合 AvatarActionController.m_ExternalBodyDriver 使用。
///
/// 协议（v1，小端）：
///   u32 magic 'ARDY' | u8 ver=1 | u8 jointCount | u16 flags(bit0=含根位移) | u32 frameId | f32 timeSec
///   [flags&1] 3×f32 根位置（SOMA 空间，米，y-up +z 前向）
///   jointCount × { u8 somaIndex | f32 qx,qy,qz,qw }   ——全局旋转，somaIndex 索引 Somaskel77Names
///
/// 为什么走 HumanPoseHandler 而不是直接写目标骨骼：
///   1. SOMA 是右手系（角色左 = +X），Unity 左手系（角色右 = +X），旋转需做反射共轭
///      (x,y,z,w)→(x,-y,-z,w)；直接写目标骨骼时还要额外抵消角色自身朝向（本场景 A 绕 Y 转 180°），
///      漏掉任一项就会让俯仰/扭转整轴反相（膝盖反折、手臂外架）。
///   2. Daz G8.1 有拆分扭转骨（lShldrTwist/lForearmTwist/lThighTwist）与未映射中间骨，
///      底层 Animator 仍在播 idle_00（背手），逐骨覆盖会与它每帧互拧；肌肉空间重定向由 Unity
///      统一分配扭转，天然消掉这类冲突。
///   3. SOMA 有 Neck1+Neck2 两节颈骨，Humanoid 只有 Neck：走肌肉空间会自动合并。
///
/// 关节名表/静止姿态取自官方 checkpoint 资产（soma_rest_pose.json），映射见 SomaToHuman。
/// 执行顺序 -100：先于口型（BoneJawLipSync）、眼球（EyeMotionController 150）、
/// 垂臂（ArmDrop 200）、手势层（32000），保证后置层能按需覆盖。
/// </summary>
[DefaultExecutionOrder(-100)]
public class MotionStreamReceiver : MonoBehaviour
{
    [Header("接收")]
    [SerializeField] private int m_Port = 6008;
    [SerializeField] private bool m_Listen = true;
    [Tooltip("Optional T-pose calibrated Avatar for stream retargeting; does not replace the Animator's original Avatar.")]
    [SerializeField] private Avatar m_RetargetAvatar;

    [Header("驱动范围")]
    /// <summary>手指：SOMA 30 关节模型的手指来自 relaxed_hands_rest_pose（静止放松手型），
    /// 打开后手掌自然放松；本工程没有别的系统写手指，不存在抢骨。</summary>
    [SerializeField] private bool m_DriveFingers = true;
    /// <summary>骨骼表情（下颌/眼球）：与口型/Audio2Lip、EyeMotionController 冲突，默认关。</summary>
    [SerializeField] private bool m_DriveFaceBones;
    /// <summary>根位移默认关：展陈角色钉在站位点，只取旋转不取位移。</summary>
    [SerializeField] private bool m_DriveRootPosition;
    [SerializeField] private bool m_DriveLegs = true;

    [Header("与修正层的关系")]
    /// <summary>流激活期间放开 ArmDrop（生成的手臂姿态直接上骨骼）。</summary>
    [SerializeField] private bool m_ReleaseArmDropWhileStreaming = true;
    /// <summary>流激活期间停用 IdleSway（脊柱呼吸晃动会叠在生成姿态上打架）。</summary>
    [SerializeField] private bool m_DisableSwayWhileStreaming = true;
    /// <summary>流激活期间停用眼球组件对头骨的缓跟（它写 Head 局部旋转，会覆盖肌肉姿态里的颈头朝向）。</summary>
    [SerializeField] private bool m_DisableHeadFollowWhileStreaming = true;
    /// <summary>无新帧超过此秒数视为流断，停止写骨骼交回 Animator。</summary>
    [SerializeField] private float m_StreamTimeout = 1f;

    [Header("平滑与抖动缓冲")]
    /// <summary>播放落后最新到达帧的秒数：用来吞掉 SSH/网络突发抖动，不跳帧、不停顿。</summary>
    [SerializeField, Range(0f, 1.5f)] private float m_JitterBufferSec = 0.4f;
    /// <summary>队列积压超过此秒数时把播放游标往前拉，避免断档恢复后延迟永久变大。</summary>
    [SerializeField] private float m_MaxBufferSec = 1.2f;

    /// <summary>somaskel77 在 BVH 文档顺序下的关节名表——与服务端 somaIndex 对应（契约以此为准）。</summary>
    public static readonly string[] Somaskel77Names =
    {
        "Root", "Hips", "Spine1", "Spine2", "Chest", "Neck1", "Neck2", "Head",
        "HeadEnd", "Jaw", "LeftEye", "RightEye",
        "LeftShoulder", "LeftArm", "LeftForeArm", "LeftHand",
        "LeftHandThumb1", "LeftHandThumb2", "LeftHandThumb3", "LeftHandThumbEnd",
        "LeftHandIndex1", "LeftHandIndex2", "LeftHandIndex3", "LeftHandIndex4", "LeftHandIndexEnd",
        "LeftHandMiddle1", "LeftHandMiddle2", "LeftHandMiddle3", "LeftHandMiddle4", "LeftHandMiddleEnd",
        "LeftHandRing1", "LeftHandRing2", "LeftHandRing3", "LeftHandRing4", "LeftHandRingEnd",
        "LeftHandPinky1", "LeftHandPinky2", "LeftHandPinky3", "LeftHandPinky4", "LeftHandPinkyEnd",
        "RightShoulder", "RightArm", "RightForeArm", "RightHand",
        "RightHandThumb1", "RightHandThumb2", "RightHandThumb3", "RightHandThumbEnd",
        "RightHandIndex1", "RightHandIndex2", "RightHandIndex3", "RightHandIndex4", "RightHandIndexEnd",
        "RightHandMiddle1", "RightHandMiddle2", "RightHandMiddle3", "RightHandMiddle4", "RightHandMiddleEnd",
        "RightHandRing1", "RightHandRing2", "RightHandRing3", "RightHandRing4", "RightHandRingEnd",
        "RightHandPinky1", "RightHandPinky2", "RightHandPinky3", "RightHandPinky4", "RightHandPinkyEnd",
        "LeftLeg", "LeftShin", "LeftFoot", "LeftToeBase", "LeftToeEnd",
        "RightLeg", "RightShin", "RightFoot", "RightToeBase", "RightToeEnd"
    };

    /// <summary>SOMA 骨名 → Unity 人形骨。用于运行时构建源骨架的 Avatar（社区 Kimodo-Unity 同款映射）。</summary>
    private static readonly Dictionary<string, HumanBodyBones> SomaToHuman =
        new Dictionary<string, HumanBodyBones>
        {
            { "Hips", HumanBodyBones.Hips },
            { "Spine1", HumanBodyBones.Spine },
            { "Spine2", HumanBodyBones.Chest },
            { "Chest", HumanBodyBones.UpperChest },
            { "Neck1", HumanBodyBones.Neck },
            { "Head", HumanBodyBones.Head },
            { "Jaw", HumanBodyBones.Jaw },
            { "LeftEye", HumanBodyBones.LeftEye },
            { "RightEye", HumanBodyBones.RightEye },

            { "LeftShoulder", HumanBodyBones.LeftShoulder },
            { "LeftArm", HumanBodyBones.LeftUpperArm },
            { "LeftForeArm", HumanBodyBones.LeftLowerArm },
            { "LeftHand", HumanBodyBones.LeftHand },
            { "RightShoulder", HumanBodyBones.RightShoulder },
            { "RightArm", HumanBodyBones.RightUpperArm },
            { "RightForeArm", HumanBodyBones.RightLowerArm },
            { "RightHand", HumanBodyBones.RightHand },

            { "LeftLeg", HumanBodyBones.LeftUpperLeg },
            { "LeftShin", HumanBodyBones.LeftLowerLeg },
            { "LeftFoot", HumanBodyBones.LeftFoot },
            { "LeftToeBase", HumanBodyBones.LeftToes },
            { "RightLeg", HumanBodyBones.RightUpperLeg },
            { "RightShin", HumanBodyBones.RightLowerLeg },
            { "RightFoot", HumanBodyBones.RightFoot },
            { "RightToeBase", HumanBodyBones.RightToes },

            { "LeftHandThumb1", HumanBodyBones.LeftThumbProximal },
            { "LeftHandThumb2", HumanBodyBones.LeftThumbIntermediate },
            { "LeftHandThumb3", HumanBodyBones.LeftThumbDistal },
            { "LeftHandIndex1", HumanBodyBones.LeftIndexProximal },
            { "LeftHandIndex2", HumanBodyBones.LeftIndexIntermediate },
            { "LeftHandIndex3", HumanBodyBones.LeftIndexDistal },
            { "LeftHandMiddle1", HumanBodyBones.LeftMiddleProximal },
            { "LeftHandMiddle2", HumanBodyBones.LeftMiddleIntermediate },
            { "LeftHandMiddle3", HumanBodyBones.LeftMiddleDistal },
            { "LeftHandRing1", HumanBodyBones.LeftRingProximal },
            { "LeftHandRing2", HumanBodyBones.LeftRingIntermediate },
            { "LeftHandRing3", HumanBodyBones.LeftRingDistal },
            { "LeftHandPinky1", HumanBodyBones.LeftLittleProximal },
            { "LeftHandPinky2", HumanBodyBones.LeftLittleIntermediate },
            { "LeftHandPinky3", HumanBodyBones.LeftLittleDistal },

            { "RightHandThumb1", HumanBodyBones.RightThumbProximal },
            { "RightHandThumb2", HumanBodyBones.RightThumbIntermediate },
            { "RightHandThumb3", HumanBodyBones.RightThumbDistal },
            { "RightHandIndex1", HumanBodyBones.RightIndexProximal },
            { "RightHandIndex2", HumanBodyBones.RightIndexIntermediate },
            { "RightHandIndex3", HumanBodyBones.RightIndexDistal },
            { "RightHandMiddle1", HumanBodyBones.RightMiddleProximal },
            { "RightHandMiddle2", HumanBodyBones.RightMiddleIntermediate },
            { "RightHandMiddle3", HumanBodyBones.RightMiddleDistal },
            { "RightHandRing1", HumanBodyBones.RightRingProximal },
            { "RightHandRing2", HumanBodyBones.RightRingIntermediate },
            { "RightHandRing3", HumanBodyBones.RightRingDistal },
            { "RightHandPinky1", HumanBodyBones.RightLittleProximal },
            { "RightHandPinky2", HumanBodyBones.RightLittleIntermediate },
            { "RightHandPinky3", HumanBodyBones.RightLittleDistal },
        };

    private class Frame
    {
        public uint Id;
        public float TimeSec;
        public double RecvAt;
        public int JointCount;
        public Vector3 RootPos;
        public bool HasRootPos;
        public Quaternion[] Rot;   // 按 Somaskel77Names 下标，未出现的关节 = null 不覆盖
        public bool[] Has;
    }

    /// <summary>只接受 somaskel77 全关节流（77 关节）。23 关节的调试合成流等一律丢弃，
    /// 否则它们的播放时间轴会劫持本接收器的游标，表现为"冻结 + 偶发跳帧"。</summary>
    private const int MinJointCount = 70;
    /// <summary>已开始播放时，时间戳比队尾前跳超过此秒数的帧视为另一路流，直接丢弃。</summary>
    private const float MaxForwardJumpSec = 5f;

    private Animator m_Animator;
    private ArmDropController m_ArmDrop;
    private IdleSwayController m_IdleSway;
    private EyeMotionController m_EyeMotion;

    /// <summary>跨线程单调钟：Time.* 不能碰子线程，收包线程与 LateUpdate 共用这一个。</summary>
    private static double Now()
    {
        return System.Diagnostics.Stopwatch.GetTimestamp()
            / (double)System.Diagnostics.Stopwatch.Frequency;
    }

    private UdpClient m_Udp;
    private Thread m_Thread;
    private volatile bool m_Run;
    private readonly object m_Lock = new object();

    private readonly List<Frame> m_Queue = new List<Frame>(96);
    private double m_LastRecv;
    private double m_PlaySec;
    private bool m_PlayStarted;

    // ---- 源骨架（somaskel77，索引 = Somaskel77Names[i+1]）----
    private GameObject m_SourceRoot;
    private Transform[] m_SrcBones;
    private int[] m_SrcParents;
    private bool[] m_SrcGated;      // 被开关关掉的关节：每帧写回 identity
    private HumanPoseHandler m_SrcHandler;
    private HumanPoseHandler m_TgtHandler;
    private HumanPose m_Pose;
    private Quaternion m_TgtNeutralBodyRot = Quaternion.identity;
    private Vector3 m_TgtNeutralBodyPos;
    private Quaternion m_SrcNeutralBodyRot = Quaternion.identity;
    private bool m_RigReady;

    // ---- 动作平缓度：>0 时对每帧目标局部旋转做一阶时间阻尼（倾听/待机压小幅用） ----
    private float m_MotionCalm;
    private Quaternion[] m_CalmPrev;
    private bool m_CalmInit;

    /// <summary>由 StreamPersonaDriver 按人格档写入，0=无阻尼，上限 0.9。</summary>
    public float MotionCalm
    {
        get { return m_MotionCalm; }
        set
        {
            value = Mathf.Clamp(value, 0f, 0.9f);
            if (m_MotionCalm <= 0f && value > 0f)
                m_CalmInit = false;   // 0→正 的边沿：首帧不做阻尼，避免从旧姿态缓动回弹
            m_MotionCalm = value;
        }
    }
    private bool m_Initialized;

    private bool m_StreamActive;
    private bool m_ArmDropReleased;
    private bool m_HeadFollowDisabled;

    private void Start()
    {
        Init();
    }

    /// <summary>
    /// 幂等初始化：取组件引用、建源骨架、开收包线程。
    /// Start 可能因为组件在场景里被晚启用/被脚本重复添加而没有执行过，
    /// 所以 LateUpdate 里再兜一次（见 EnsureInit），避免"看起来有流却完全不驱动"。
    /// </summary>
    private void Init()
    {
        if (m_Initialized)
            return;
        m_Initialized = true;

        m_Animator = GetComponent<Animator>();
        m_ArmDrop = GetComponent<ArmDropController>();
        m_IdleSway = GetComponent<IdleSwayController>();
        m_EyeMotion = GetComponent<EyeMotionController>();
        BuildSourceRig();
        if (m_Listen && !m_Run)
            StartListen();
    }

    private void EnsureInit()
    {
        if (!m_Initialized || m_Animator == null)
            Init();
    }

    /// <summary>
    /// 用官方 SOMA 静止姿态（soma_rest_pose.json）在运行时搭一个隐藏的 77 骨源人形骨架，
    /// 并为其构建 Humanoid Avatar。之后每帧把流里的 SOMA 局部旋转写上去，
    /// 用 HumanPoseHandler 取肌肉姿态再写给目标角色。
    /// </summary>
    private void BuildSourceRig()
    {
        if (m_Animator == null || m_Animator.avatar == null || !m_Animator.avatar.isHuman)
        {
            Debug.LogWarning("[MotionStream] 目标 Animator 不是 Humanoid，动作流不可用。");
            return;
        }

        string path = Path.Combine(Application.streamingAssetsPath, "soma_rest_pose.json");
        SimpleJSON.JSONArray list;
        try
        {
            var root = SimpleJSON.JSON.Parse(File.ReadAllText(path));
            list = root["bones"].AsArray;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[MotionStream] 读取 soma_rest_pose.json 失败：" + e.Message);
            return;
        }
        if (list == null || list.Count != Somaskel77Names.Length - 1)
        {
            Debug.LogWarning("[MotionStream] soma_rest_pose.json 关节数不匹配（需要 77，实际 " +
                             (list == null ? 0 : list.Count) + "）。");
            return;
        }

        int n = list.Count;
        m_SrcBones = new Transform[n];
        m_SrcParents = new int[n];
        m_SrcGated = new bool[n];

        m_SourceRoot = new GameObject("SomaStreamSource");
        m_SourceRoot.hideFlags = HideFlags.HideAndDontSave;
        // Canonical source stays at world identity, independent of exhibit placement.
        // GetHumanPose reads world space; SetHumanPose consumes target-root local space.
        m_SourceRoot.transform.localPosition = Vector3.zero;
        m_SourceRoot.transform.localRotation = Quaternion.identity;
        m_SourceRoot.transform.localScale = Vector3.one;

        for (int i = 0; i < n; i++)
        {
            var go = new GameObject(list[i]["name"].Value);
            go.hideFlags = HideFlags.HideAndDontSave;
            m_SrcBones[i] = go.transform;
        }

        for (int i = 0; i < n; i++)
        {
            SimpleJSON.JSONNode e = list[i];
            int p = e["parent"].AsInt;
            m_SrcParents[i] = p;
            string name = e["name"].Value;
            Transform t = m_SrcBones[i];
            t.SetParent(p >= 0 ? m_SrcBones[p] : m_SourceRoot.transform, false);
            // SOMA 右手系 → Unity 左手系：位置取反 X
            t.localPosition = new Vector3(-e["ox"].AsFloat, e["oy"].AsFloat, e["oz"].AsFloat);
            t.localRotation = Quaternion.identity;
            t.localScale = Vector3.one;
            m_SrcGated[i] = IsGated(name);
        }

        Avatar srcAvatar = BuildSourceAvatar(list);
        if (srcAvatar == null || !srcAvatar.isValid || !srcAvatar.isHuman)
        {
            Debug.LogWarning("[MotionStream] 源骨架 Avatar 构建失败，动作流不可用。");
            return;
        }

        var srcAnimator = m_SourceRoot.AddComponent<Animator>();
        srcAnimator.avatar = srcAvatar;
        srcAnimator.enabled = false;

        m_SrcHandler = new HumanPoseHandler(srcAvatar, m_SourceRoot.transform);
        Avatar targetAvatar = m_RetargetAvatar != null ? m_RetargetAvatar : m_Animator.avatar;
        m_TgtHandler = new HumanPoseHandler(targetAvatar, m_Animator.transform);
        m_Pose = new HumanPose();

        // 记录源/目标各自的"静止"身体位姿：只取源的旋转增量贴到目标自身朝向上，
        // 位移保持目标原位（展陈钉点，不随流走）。
        m_SrcHandler.GetHumanPose(ref m_Pose);
        m_SrcNeutralBodyRot = m_Pose.bodyRotation;
        m_TgtHandler.GetHumanPose(ref m_Pose);
        Transform targetRoot = m_Animator.transform;
        float humanScale = m_Animator.humanScale;
        if (m_RetargetAvatar != null)
        {
            // GetHumanPose normalizes by the handler's Avatar, not the original Animator Avatar.
            // Read the calibrated scale without replacing the live Animator's binding.
            var scaleReader = new GameObject("RetargetScaleReader");
            scaleReader.hideFlags = HideFlags.HideAndDontSave;
            var reader = scaleReader.AddComponent<Animator>();
            reader.enabled = false;
            reader.avatar = targetAvatar;
            humanScale = reader.humanScale;
            Destroy(scaleReader);
        }
        m_TgtNeutralBodyRot = Quaternion.Inverse(targetRoot.rotation) * m_Pose.bodyRotation;
        m_TgtNeutralBodyPos = targetRoot.InverseTransformPoint(m_Pose.bodyPosition * humanScale) / humanScale;

        m_RigReady = true;
    }

    private bool IsGated(string _name)
    {
        if (!m_DriveFaceBones && (_name == "Jaw" || _name == "LeftEye" || _name == "RightEye"))
            return true;
        if (!m_DriveLegs && (_name == "LeftLeg" || _name == "LeftShin" || _name == "LeftFoot"
                             || _name == "LeftToeBase" || _name == "LeftToeEnd"
                             || _name == "RightLeg" || _name == "RightShin" || _name == "RightFoot"
                             || _name == "RightToeBase" || _name == "RightToeEnd"))
            return true;
        if (!m_DriveFingers && _name.StartsWith("LeftHand", StringComparison.Ordinal)
                            && _name != "LeftHand" && !_name.Contains("End"))
            return true;
        if (!m_DriveFingers && _name.StartsWith("RightHand", StringComparison.Ordinal)
                            && _name != "RightHand" && !_name.Contains("End"))
            return true;
        return false;
    }

    private Avatar BuildSourceAvatar(SimpleJSON.JSONArray _bones)
    {
        var human = new List<HumanBone>();
        string[] boneNames = HumanTrait.BoneName;
        for (int i = 0; i < _bones.Count; i++)
        {
            SimpleJSON.JSONNode b = _bones[i];
            HumanBodyBones hbb;
            if (!SomaToHuman.TryGetValue(b["name"].Value, out hbb))
                continue;
            var hb = new HumanBone
            {
                boneName = b["name"].Value,
                humanName = boneNames[(int)hbb]
            };
            hb.limit.useDefaultValues = true;
            human.Add(hb);
        }

        var skeleton = new List<SkeletonBone>();
        skeleton.Add(new SkeletonBone
        {
            name = m_SourceRoot.name,
            position = Vector3.zero,
            rotation = Quaternion.identity,
            scale = Vector3.one
        });
        for (int i = 0; i < m_SrcBones.Length; i++)
        {
            Transform t = m_SrcBones[i];
            skeleton.Add(new SkeletonBone
            {
                name = t.name,
                position = t.localPosition,
                rotation = t.localRotation,
                scale = t.localScale
            });
        }

        var desc = new HumanDescription
        {
            human = human.ToArray(),
            skeleton = skeleton.ToArray(),
            upperArmTwist = 0.5f,
            lowerArmTwist = 0.5f,
            upperLegTwist = 0.5f,
            lowerLegTwist = 0.5f,
            armStretch = 0.05f,
            legStretch = 0.05f,
            feetSpacing = 0f,
            hasTranslationDoF = false
        };
        Avatar avatar = AvatarBuilder.BuildHumanAvatar(m_SourceRoot, desc);
        avatar.name = "SomaStreamAvatar";
        return avatar;
    }

    private void StartListen()
    {
        m_Run = true;
        m_Thread = new Thread(RecvLoop) { IsBackground = true, Name = "MotionStreamRecv" };
        m_Thread.Start();
    }

    private void RecvLoop()
    {
        try
        {
            m_Udp = new UdpClient(m_Port);
            IPEndPoint ep = new IPEndPoint(IPAddress.Any, m_Port);
            while (m_Run)
            {
                byte[] data = m_Udp.Receive(ref ep);
                Frame f = Parse(data);
                if (f == null)
                    continue;
                if (f.JointCount < MinJointCount)
                    continue;
                f.RecvAt = Now();
                lock (m_Lock)
                {
                    if (m_Queue.Count > 0)
                    {
                        float lastT = m_Queue[m_Queue.Count - 1].TimeSec;
                        // 服务重启或时间回退：清空旧队列重新对齐游标
                        if (f.TimeSec + 0.5f < lastT)
                        {
                            m_Queue.Clear();
                            m_PlayStarted = false;
                        }
                        // 时间轴大幅前跳 = 另一路发送者（不同时间基准），丢弃
                        else if (f.TimeSec - lastT > MaxForwardJumpSec)
                        {
                            continue;
                        }
                    }
                    m_Queue.Add(f);
                    if (m_Queue.Count > 180)
                        m_Queue.RemoveRange(0, m_Queue.Count - 180);
                    m_LastRecv = f.RecvAt;
                }
            }
        }
        catch (Exception e)
        {
            if (m_Run)
                Debug.LogWarning("[MotionStream] 接收线程异常：" + e.Message);
        }
    }

    private static Frame Parse(byte[] _d)
    {
        if (_d == null || _d.Length < 16)
            return null;
        if (_d[0] != 'A' || _d[1] != 'R' || _d[2] != 'D' || _d[3] != 'Y')
            return null;
        int off = 4;
        byte ver = _d[off++]; if (ver != 1) return null;
        int jointCount = _d[off++];
        ushort flags = BitConverter.ToUInt16(_d, off); off += 2;
        Frame f = new Frame();
        f.JointCount = jointCount;
        f.Id = BitConverter.ToUInt32(_d, off); off += 4;
        f.TimeSec = BitConverter.ToSingle(_d, off); off += 4;
        if ((flags & 1) != 0 && off + 12 <= _d.Length)
        {
            f.RootPos = new Vector3(
                BitConverter.ToSingle(_d, off), BitConverter.ToSingle(_d, off + 4), BitConverter.ToSingle(_d, off + 8));
            f.HasRootPos = true;
            off += 12;
        }
        f.Rot = new Quaternion[Somaskel77Names.Length];
        f.Has = new bool[Somaskel77Names.Length];
        for (int i = 0; i < jointCount; i++)
        {
            if (off + 17 > _d.Length)
                return null;
            int idx = _d[off++];
            if (idx >= Somaskel77Names.Length)
                return null;
            float x = BitConverter.ToSingle(_d, off);
            float y = BitConverter.ToSingle(_d, off + 4);
            float z = BitConverter.ToSingle(_d, off + 8);
            float w = BitConverter.ToSingle(_d, off + 12);
            off += 16;
            f.Rot[idx] = new Quaternion(x, y, z, w);
            f.Has[idx] = true;
        }
        return f;
    }

    private void LateUpdate()
    {
        EnsureInit();
        Frame a = null, b = null;
        float alpha = 1f;
        bool fresh;
        float dt = Time.deltaTime;
        lock (m_Lock)
        {
            fresh = m_Queue.Count > 0 && (Now() - m_LastRecv) <= m_StreamTimeout;
            if (fresh)
                SampleLocked(dt, out a, out b, out alpha);
            else
                m_PlayStarted = false;
        }
        if (!fresh || b == null || !m_RigReady)
        {
            if (m_StreamActive)
            {
                m_StreamActive = false;
                RestoreStreamOverrides();
            }
            return;
        }

        if (!m_StreamActive)
        {
            m_StreamActive = true;
            ApplyStreamOverrides();
        }

        // 全局旋转按关节插值后转局部，写进源骨架
        int n = m_SrcBones.Length;
        for (int i = 0; i < n; i++)
        {
            int si = i + 1;                       // Somaskel77Names 下标（跳过 Root）
            if (!b.Has[si])
                continue;
            Quaternion g = b.Rot[si];
            if (a != null && a != b && a.Has[si] && alpha < 1f)
                g = Quaternion.Slerp(a.Rot[si], g, alpha);

            int p = m_SrcParents[i];
            Quaternion local = g;
            if (p >= 0 && b.Has[p + 1])
            {
                Quaternion gp = b.Rot[p + 1];
                if (a != null && a != b && a.Has[p + 1] && alpha < 1f)
                    gp = Quaternion.Slerp(a.Rot[p + 1], gp, alpha);
                local = Quaternion.Inverse(gp) * g;
            }
            Quaternion targetRot = m_SrcGated[i] ? Quaternion.identity : ConvertSomaQuat(local);
            if (m_MotionCalm > 0f)
            {
                if (m_CalmPrev == null || m_CalmPrev.Length != n)
                {
                    m_CalmPrev = new Quaternion[n];
                    m_CalmInit = false;
                }
                if (m_CalmInit)
                    targetRot = Quaternion.Slerp(targetRot, m_CalmPrev[i], m_MotionCalm);
                m_CalmPrev[i] = targetRot;
            }
            m_SrcBones[i].localRotation = targetRot;
        }
        if (m_MotionCalm > 0f)
            m_CalmInit = true;

        // 根位移默认不驱动：髋保持在源骨架原点，角色钉在展位
        if (m_DriveRootPosition && HasRootPos(b) && m_SrcBones.Length > 0)
        {
            Vector3 rp = a != null && HasRootPos(a) ? Vector3.Lerp(a.RootPos, b.RootPos, alpha) : b.RootPos;
            m_SrcBones[0].localPosition = new Vector3(-rp.x, rp.y, rp.z);
        }

        m_SrcHandler.GetHumanPose(ref m_Pose);
        // Target neutral is root-local: the target transform applies exhibit heading once.
        Quaternion delta = Quaternion.Inverse(m_SrcNeutralBodyRot) * m_Pose.bodyRotation;
        m_Pose.bodyRotation = m_TgtNeutralBodyRot * delta;
        m_Pose.bodyPosition = m_TgtNeutralBodyPos;
        m_TgtHandler.SetHumanPose(ref m_Pose);
    }

    /// <summary>
    /// 按服务端时间戳推进播放游标，返回包围游标的 [a,b] 两帧与插值权重。
    /// 队列未攒够缓冲深度前先停在首帧；网络突发涌入导致落后超上限时软追赶。
    /// </summary>
    private void SampleLocked(float _dt, out Frame _a, out Frame _b, out float _alpha)
    {
        Frame first = m_Queue[0];
        Frame last = m_Queue[m_Queue.Count - 1];
        float targetDelay = Mathf.Max(0f, m_JitterBufferSec);
        float maxDelay = Mathf.Max(targetDelay + 0.1f, m_MaxBufferSec);

        if (!m_PlayStarted)
        {
            if (last.TimeSec - first.TimeSec < targetDelay)
            {
                _a = first; _b = first; _alpha = 1f;
                return;
            }
            m_PlaySec = last.TimeSec - targetDelay;
            m_PlayStarted = true;
        }
        else
        {
            double lag = last.TimeSec - m_PlaySec;
            // 积压超上限：直接拉回目标延迟；轻度偏离则用 ±5~8% 速率微调钟速追齐，不跳变
            if (lag > maxDelay)
                m_PlaySec = last.TimeSec - targetDelay;
            else
            {
                double rate = 1.0 + Mathf.Clamp((float)(lag - targetDelay) * 0.15f, -0.05f, 0.08f);
                m_PlaySec += Math.Max(0f, _dt) * rate;
            }
            if (m_PlaySec > last.TimeSec)
                m_PlaySec = last.TimeSec;
        }

        // 丢弃游标之前的过时帧，保留紧邻游标左侧的一帧做插值起点
        while (m_Queue.Count >= 2 && m_Queue[1].TimeSec <= m_PlaySec)
            m_Queue.RemoveAt(0);

        _a = m_Queue[0];
        if (m_Queue.Count >= 2 && m_PlaySec >= _a.TimeSec)
        {
            _b = m_Queue[1];
            double span = Math.Max(1e-4, _b.TimeSec - _a.TimeSec);
            _alpha = Mathf.Clamp01((float)((m_PlaySec - _a.TimeSec) / span));
        }
        else
        {
            _b = _a;
            _alpha = 1f;
        }
    }

    /// <summary>
    /// SOMA(右手系, 角色左=+X) → Unity(左手系, 角色右=+X) 的旋转换算：
    /// 基变换 S=diag(-1,1,1)，四元数 (x,y,z,w) → (x,-y,-z,w)。位置换算为 (-x,y,z)。
    /// </summary>
    private static Quaternion ConvertSomaQuat(Quaternion _q)
    {
        return new Quaternion(_q.x, -_q.y, -_q.z, _q.w);
    }

    private static bool HasRootPos(Frame _f) { return _f != null && _f.HasRootPos; }

    private void ApplyStreamOverrides()
    {
        if (m_ReleaseArmDropWhileStreaming && m_ArmDrop != null)
        {
            m_ArmDrop.SetArmRelease(true, true);
            m_ArmDropReleased = true;
        }
        if (m_DisableSwayWhileStreaming && m_IdleSway != null)
            m_IdleSway.enabled = false;
        if (m_DisableHeadFollowWhileStreaming && m_EyeMotion != null)
        {
            m_EyeMotion.SetHeadFollow(false);
            m_HeadFollowDisabled = true;
        }
    }

    private void RestoreStreamOverrides()
    {
        if (m_ArmDropReleased && m_ArmDrop != null)
            m_ArmDrop.SetArmRelease(false, false);
        m_ArmDropReleased = false;
        if (m_DisableSwayWhileStreaming && m_IdleSway != null)
            m_IdleSway.enabled = true;
        if (m_HeadFollowDisabled && m_EyeMotion != null)
            m_EyeMotion.SetHeadFollow(true);
        m_HeadFollowDisabled = false;
    }

    /// <summary>流是否在有效驱动中（供上层 UI/诊断查询）。</summary>
    public bool StreamActive { get { return m_StreamActive; } }

    private void OnDisable()
    {
        RestoreStreamOverrides();
    }

    private void OnDestroy()
    {
        m_Run = false;
        if (m_Udp != null)
        {
            try { m_Udp.Close(); } catch { }
            m_Udp = null;
        }
        if (m_SrcHandler != null) { m_SrcHandler.Dispose(); m_SrcHandler = null; }
        if (m_TgtHandler != null) { m_TgtHandler.Dispose(); m_TgtHandler = null; }
        if (m_SourceRoot != null)
        {
            if (Application.isPlaying) Destroy(m_SourceRoot);
            else DestroyImmediate(m_SourceRoot);
            m_SourceRoot = null;
        }
    }
}
