using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using Google.Protobuf;
using HarmonyLib;
using Protocol;
using Server.Game;
using HideAndSeek.Core;
using HideAndSeek.Game;
using GamePlayer = Server.Game.Player;

namespace HideAndSeek.Features.Rule
{
    /// <summary>
    /// 传统模式（雕像式捉迷藏）。
    ///
    /// 规则（房主口径）：
    ///   ① 黑方**第一次**拿到刀 ⇒ 立刻冻结黑方 N 秒（默认 30），并把倒计时剩余时间设为 N 秒。
    ///      这一帧是「白方的躲藏准备时间」：黑方在数数，白方可以自由躲。
    ///   ② 第一段倒计时**不真正结束**：在剩余 1 秒时就切换到第二段（避免归 0 触发客户端问题），
    ///      把倒计时重置为「初始限制时间」，进入「黑方的寻找时间」。
    ///      空壳旁观（实验，默认关闭；仅 DT_Tools 配置页可改）：真人变幽灵、原位置留 dummy 空壳；
    ///      关闭后冻结全体白方。
    ///   ③ 第二段归零后走原版/本仓既有的胜负判定（其他判定不变）。
    ///   ④ 本局只重置一次；黑方之后掉刀再捡不再触发。
    ///   ⑤ 任务完成、黑方击杀都**不再改变倒计时**（任务仍推进进度，只是不加/减时间）。
    ///   ⑥ 传统模式开启时，游戏内指令系统与「额外的技能修改」全部关闭，
    ///      唯一例外是黑洞（Noel 的 Teleport，`TeleportGuardFeature`）。
    ///
    /// 实现要点：
    ///   · 状态在 <c>StartSurvive</c> 一次性锁存（设置页只在大厅可改），
    ///     所以不存在「局内热切换」导致的活动状态清理问题；关总开关 <c>HS_Mode</c> 仍即时生效。
    ///   · 旧冻结用 `EBuffType.Stop`（只锁操作，不 `CancelAllInteract`）；
    ///     空壳旁观改为 ConvertToDummy + 同一 Session 重进 spectator（默认关闭）。
    ///     黑方计数仍用 `EBuffType.TheWorld`（灰屏时停观感）。
    ///   · 第一段在 `RemainTime &lt;= 1` 时切换；`SurvivalTick` 是自续约的，
    ///     所以 Prefix 里**只改 RemainTime、返回 true**，绝不 `return false` 阻断循环。
    ///     并钉 `Priority.First` 抢在 `WhiteWinFeature`（默认优先级）之前。
    /// </summary>
    [PatchFeature(
        section: "TraditionalMode",
        description: "传统模式：黑方拿刀后等待 N 秒（冻结黑方、倒计时设为 N），随后把倒计时重置为初始限制并进入黑找阶段（空壳旁观默认关闭、仅 DT_Tools 可改，关闭时走 Stop 冻结）；只重置一次，任务与击杀不再改变倒计时。",
        defaultEnabled: true,
        side: FeatureSide.Host)]
    internal static class TraditionalModeFeature
    {
        // ══ 配置 ══════════════════════════════════════════════════════

        [ConfigField(false,
            "启用传统模式：黑方拿刀后等待 N 秒（冻结黑方、倒计时设为 N），" +
            "随后把倒计时重置为初始限制并冻结白方至本轮结束。只重置一次；任务与击杀不再改变倒计时。\n" +
            "默认关闭。只在大厅设置页改动，开局锁存（下一局生效）；关总开关 HS_Mode 仍即时生效。")]
        public static ConfigEntry<bool> EnabledMode;

        [ConfigField(30,
            "黑方拿刀后等待/冻结秒数（独立设置，不受传统模式开关影响；传统模式关闭时不生效）。",
            Min = 5f, Max = 60f)]
        public static ConfigEntry<int> CountSeconds;

        [ConfigField(false,
            "倒计时剩余 30 秒时提前结束本局（实际在剩余 31 秒归零，避开客户端最后 30 秒的项圈警报闪烁）。" +
            "只在本模式生效；会少打约 30 秒。默认关闭。")]
        public static ConfigEntry<bool> EndAtThirty;

        [ConfigField(false,
            "空壳旁观（实验，默认关闭；仅 DT_Tools 配置页可改，大厅设置页已移除）：" +
            "黑找阶段让白方真人客户端走原版死亡幽灵视角，" +
            "服务端保留原 ID 的 dummy 空壳（可被黑刀、计入白方存活），另建一个新 ID 的旁观幽灵承载移动/区域。" +
            "关闭则沿用 Stop 冻结。")]
        public static ConfigEntry<bool> ShellSpectator;

        // ══ 状态 ══════════════════════════════════════════════════════

        private enum Phase
        {
            None = 0,
            Countdown = 1,
            Search = 2
        }

        private static Phase _phase = Phase.None;

        /// <summary>本局是否启用传统模式。StartSurvive 时从配置锁存。</summary>
        private static bool _latched;

        /// <summary>本局是否已经触发过（只触发第一次拿刀）。</summary>
        private static bool _triggered;

        /// <summary>开局时的剩余倒计时 = 初始限制时间（StartSurvive 时捕获）。</summary>
        private static float _initialRemain;

        /// <summary>正在计数的黑方。到期要撤 TheWorld，所以留对象引用。</summary>
        private static GamePlayer _black;

        /// <summary>等待期间发给白方的“指向黑方”箭头目标位置；结束时要按同位置撤销。</summary>
        private static PosInfo _arrowPos;

        /// <summary>箭头目标黑方的 PlayerId；S_PIN_MOVE 必须用真实 PlayerId 才会加载角色头像。</summary>
        private static int _arrowTargetId;

        /// <summary>是否已经给白方发过指向黑方的箭头。</summary>
        private static bool _arrowSent;

        /// <summary>
        /// 空壳旁观：原 ID 空壳 ↔ 新 ID 服务端幽灵的映射。
        /// 客户端主视角仍是原 ID 的 MyPlayer（收 S_DEAD 变死亡幽灵），
        /// 服务端幽灵只承载移动/区域/会话，不参与胜负与人数结算。
        /// </summary>
        private sealed class ShellLink
        {
            public int ShellId;
            public GamePlayer Shell;
            public GamePlayer Ghost;
            public HostPeerSession LiveSession;
            public string Account;
            /// <summary>仅发给本人客户端的视觉空壳（独立 ID，避免与原 ID 的 MyPlayer 冲突）。</summary>
            public GamePlayer Visual;
            public int VisualId;
        }

        private static readonly List<ShellLink> ShellLinks = new List<ShellLink>();

        /// <summary>
        /// 客户端视觉空壳的 ID 段。不能用真实座位号：原版座位只有 16 个，
        /// 真人 + 幽灵 + 视觉壳会超；这个 ID 只存在于客户端缓存，服务端不放进 Players。
        /// </summary>
        private static int _visualSeq;
        private const int VisualIdBase = 800000;

        /// <summary>本局空壳的 PlayerId（roster 里把 IsDummy 伪装成 false）。</summary>
        private static readonly HashSet<int> ShellIds = new HashSet<int>();

        /// <summary>本局服务端幽灵的 PlayerId（roster 里过滤掉，客户端不知道它的存在）。</summary>
        private static readonly HashSet<int> GhostIds = new HashSet<int>();

        /// <summary>服务端 Player.IsDummy 的私有 setter backing field（0.1.18c Server.Game.Player）。</summary>
        private static readonly FieldInfo IsDummyField =
            AccessTools.Field(typeof(GamePlayer), "<IsDummy>k__BackingField");

        /// <summary>服务端 Player.IsAlive 的私有 setter backing field。</summary>
        private static readonly FieldInfo IsAliveField =
            AccessTools.Field(typeof(GamePlayer), "<IsAlive>k__BackingField");

        /// <summary>本模式施加了 Stop 的白方；归零/换阶段时逐个撤销。</summary>
        private static readonly List<GamePlayer> FrozenWhites = new List<GamePlayer>();

        /// <summary>冻结白方的 PlayerId。断线重连后 Player 对象会换，门闩按 ID 判才不失效。</summary>
        private static readonly HashSet<int> FrozenWhiteIds = new HashSet<int>();

        /// <summary>ClearMission 的执行深度（>0 = 当前这次加时来自任务完成）。</summary>
        private static int _missionDepth;

        /// <summary>
        /// 白方 Stop 的额外缓冲秒数。真实撤销由倒计时归零/阶段切换主动做，
        /// 这个余量只保证「即使撤销失败也不会提前解冻」。
        /// </summary>
        private const int FreezeBufferSeconds = 600;

        // ══ 对外门闩 ══════════════════════════════════════════════════

        /// <summary>本局传统模式是否生效（总开关关掉时立即失效）。</summary>
        internal static bool ActiveThisRound => !ModeRuntime.Bypass && _latched;

        /// <summary>
        /// 第二段「黑方寻找」是否已经开始。
        /// 物品伪装用它做兼容：黑找期间不新进入伪装；空壳旁观转换前会强制清掉伪装。
        /// </summary>
        internal static bool IsFrozenPhase => ActiveThisRound && _phase == Phase.Search;

        /// <summary>指令系统是否关闭。</summary>
        internal static bool BanCommands => ActiveThisRound;

        /// <summary>额外的技能修改是否关闭（黑洞除外）。</summary>
        internal static bool BanSkillExtras => ActiveThisRound;

        /// <summary>任务/击杀是否不再改变倒计时。</summary>
        internal static bool SuppressTimeChanges => ActiveThisRound;

        /// <summary>
        /// 传统模式要拼进**原版消息开头**的那一行。
        /// 不能单独发一条：客户端的 SecretChat 气泡同一时刻只留一条，后发的会把前一条顶掉。
        /// </summary>
        internal static string KnifeNotice(GamePlayer black)
        {
            if (!ActiveThisRound || black?.PublicInfo == null)
                return null;
            if (black.Color != EPlayerColor.Black && black.Color != EPlayerColor.Dark)
                return null;

            int secs = CountSeconds?.Value ?? 30;
            return "传统模式：黑方在「" + RoomDisplay.AreaNameOf(black)
                   + "」计数 " + secs + " 秒。";
        }

        /// <summary>开局发刀模式：在开局提示里找当前黑方，拼同一行。</summary>
        internal static string AutoStartNotice(GameRoom room)
        {
            if (!ActiveThisRound || room?.Players == null)
                return null;

            foreach (var p in room.Players)
            {
                if (p?.PublicInfo == null)
                    continue;
                if (p.Color != EPlayerColor.Black && p.Color != EPlayerColor.Dark)
                    continue;
                return KnifeNotice(p);
            }
            return null;
        }

        // ══ 生命周期 ══════════════════════════════════════════════════

        [HarmonyPatch(typeof(GameRoom), "StartSurvive")]
        internal static class StartHook
        {
            [HarmonyPostfix]
            private static void Postfix(GameRoom __instance)
            {
                // 先把上一局可能残留的 Stop/TheWorld/空壳链接清掉，再锁存本局设置。
                ResetShellState();
                CleanupBuffs();
                _phase = Phase.None;
                _triggered = false;
                _latched = EnabledMode != null && EnabledMode.Value;

                var tm = TimeManager.Instance;
                // 权威口径 = 大厅难度里的「初始限制时间」（InitSecond）；
                // ResetSurvival 也是把它与 TotalTime 取小后写进 RemainTime。
                float init = __instance != null ? __instance.DifficultPreset.InitSecond : 0f;
                if (tm != null && tm.TotalTime > 0f)
                    init = global::System.Math.Min(init, tm.TotalTime);
                if (init <= 1f)
                    init = tm?.RemainTime ?? 180f;

                _initialRemain = global::System.Math.Max(5f, init);

                if (ActiveThisRound)
                {
                    Plugin.Log.LogInfo(
                        $"[HS] TraditionalMode：本局启用传统模式（计数 {CountSeconds?.Value ?? 30} 秒，"
                        + $"初始限制 {_initialRemain:F0} 秒）。");
                }
            }
        }

        [HarmonyPatch(typeof(GameRoom), "StartLobby")]
        internal static class LobbyHook
        {
            /// <summary>
            /// 回大厅：客户端回执已经完成，此时才安全移除幽灵/把原 ID 交还。
            /// 必须在 StartLobby 原方法之前做 —— 原方法会把 IsDummy 玩家当断线替身清理掉。
            /// </summary>
            [HarmonyPrefix]
            private static void Prefix(GameRoom __instance)
            {
                ReleaseShells(__instance, "回到大厅");
            }

            [HarmonyPostfix]
            private static void Postfix()
            {
                _latched = false;
                _phase = Phase.None;
                _triggered = false;
                _initialRemain = 0f;
                CleanupBuffs();
            }
        }

        /// <summary>
        /// 进入结算：阶段切换已完成，先把原 ID 交还、移除幽灵，
        /// 让结算列表里只出现原 ID 玩家，而不是空壳 + 幽灵两份。
        /// </summary>
        [HarmonyPatch(typeof(GameRoom), "StartTotalResult")]
        internal static class TotalResultHook
        {
            [HarmonyPrefix]
            private static void Prefix(GameRoom __instance)
            {
                ReleaseShells(__instance, "进入结算");
            }
        }

        [HarmonyPatch(typeof(GameRoom), nameof(GameRoom.ChangeGameState), new[] { typeof(EGameState) })]
        internal static class StateHook
        {
            [HarmonyPostfix]
            private static void Postfix(EGameState state)
            {
                if (state == EGameState.Survive)
                    return;

                // 离开生存阶段：只撤 Buff。空壳/幽灵的身份交接放到 StartLobby / StartTotalResult
                // 之后做 —— 阶段切换的 CompleteWaitCount 是在广播前算的，提前移除幽灵会少一个回执。
                _phase = Phase.None;
                CleanupBuffs();
            }
        }

        // ══ 触发：黑方第一次拿到刀 ═══════════════════════════════════

        [HarmonyPatch(typeof(ItemManager), nameof(ItemManager.InsertWeapon))]
        internal static class KnifeTakenHook
        {
            [HarmonyPostfix]
            private static void Postfix(GamePlayer player, Server.Game.Item item)
            {
                Diagnostics.Hit("TraditionalMode");
                if (ModeRuntime.Bypass || !ActiveThisRound)
                    return;
                if (player?.PublicInfo == null)
                    return;

                // 只有这次插入真的生效才算「获得刀」：已有刀时 InsertWeapon 整段跳过，
                // 但 Postfix 照样会跑。
                if (!ReferenceEquals(player.Weapon, item))
                    return;

                if (player.Color != EPlayerColor.Black && player.Color != EPlayerColor.Dark)
                    return;

                var room = GameRoom.Instance;
                if (room?.Players == null || room.State != EGameState.Survive)
                    return;

                if (_triggered)
                    return;                      // 本局只触发一次

                StartCountdown(room, player);
            }
        }

        private static void StartCountdown(GameRoom room, GamePlayer black)
        {
            var tm = TimeManager.Instance;
            if (tm == null)
                return;

            int secs = global::System.Math.Max(1, CountSeconds?.Value ?? 30);
            float target = global::System.Math.Min(secs, tm.TotalTime > 0f ? tm.TotalTime : secs);

            _triggered = true;
            _phase = Phase.Countdown;
            _black = black;
            NotifyBlackArrow(room);

            // 倒计时直接设为 N 秒（UpdateRemainTime 会 clamp 到 [0, TotalTime] 并广播）。
            tm.UpdateRemainTime(target - tm.RemainTime);

            // 黑方：时停观感（灰屏 + 动画冻结 + 锁操作）。先清掉同类型残留，保证时长精确。
            black.BuffComponent?.RemoveBuffForce(EBuffType.TheWorld);
            black.BuffComponent?.AddBuff(EBuffType.TheWorld, secs * 1000);

            try
            {
                room.BroadcastWorldSFX(ESoundType.TheWorldSfx, black.PublicInfo.Pos, 896f);
            }
            catch (global::System.Exception ex)
            {
                Plugin.Log.LogWarning($"[HS] TraditionalMode：计数音效广播失败 — {ex.Message}");
            }

            Plugin.Log.LogInfo(
                $"[HS] TraditionalMode：黑方 #{black.PublicInfo.PlayerId}（{black.Name}）拿到刀 ⇒ "
                + $"冻结 {secs} 秒、倒计时设为 {target:F0} 秒（白方躲藏准备）。");
        }

        /// <summary>
        /// 等待期间给所有白方发一个指向黑方的角色箭头。
        /// 黑方被 TheWorld 冻结，位置不会变，所以只需发一次；结束时按同一坐标撤销。
        /// 必须走 S_PIN_MOVE + 真实 PlayerId：客户端 RefreshComplyRulesPin →
        /// SetComplyRulesArrow 才会加载 {角色}_Map_Black.sprite；S_NOTIFY_ARROW
        /// 的 CharacterArrow 只保留 prefab 默认 Mark，会出现“箭头指自己”的假象。
        /// </summary>
        private static void NotifyBlackArrow(GameRoom room)
        {
            if (room?.Players == null || _black?.PublicInfo == null)
                return;

            ClearBlackArrow();
            _arrowTargetId = _black.PublicInfo.PlayerId;
            _arrowPos = _black.PublicInfo.Pos.Clone();
            _arrowSent = true;

            foreach (var player in room.Players)
            {
                if (player?.Session == null || player.PublicInfo == null)
                    continue;
                if (!player.IsAlive || player.IsSpectator)
                    continue;
                if (player.Color == EPlayerColor.Black || player.Color == EPlayerColor.Dark)
                    continue;

                player.Session.Send(new S_PIN_MOVE
                {
                    Type = _arrowTargetId,
                    Pos = _arrowPos.Clone(),
                    IsForce = true
                });
            }
        }

        private static void ClearBlackArrow()
        {
            if (!_arrowSent || _arrowPos == null)
                return;

            _arrowSent = false;
            var room = GameRoom.Instance;
            int targetId = _arrowTargetId;
            _arrowTargetId = 0;
            _arrowPos = null;

            if (room?.Players == null || targetId == 0)
                return;

            foreach (var player in room.Players)
            {
                if (player?.Session == null || player.PublicInfo == null)
                    continue;
                if (player.Color == EPlayerColor.Black || player.Color == EPlayerColor.Dark)
                    continue;

                // Pos=(0,0) 是客户端删除 pin/角色箭头的哨兵；不能用 S_REMOVE_ARROW。
                player.Session.Send(new S_PIN_MOVE
                {
                    Type = targetId,
                    Pos = new PosInfo(),
                    IsForce = false
                });
            }
        }

        // ══ 冻结期：白方的主动技能一律不生效（黑洞由黑方保留）═════════

        /// <summary>
        /// 白方被 Stop 冻结后，服务端仍可能收到已经在队列里的 C_USE_SKILL；
        /// 原版 UseActiveSkill 不检查 _lockControlStack，只靠客户端锁 ⇒ 必须在这里补一道。
        /// 黑方差分：黑方不受此门闩限制，黑洞（Noel）照旧可用。
        /// </summary>
        [HarmonyPatch(typeof(SkillComponent), "UseActiveSkill")]
        internal static class FrozenSkillHook
        {
            [HarmonyPrefix]
            private static bool Prefix(SkillComponent __instance)
            {
                if (ModeRuntime.Bypass || !ActiveThisRound || _phase != Phase.Search)
                    return true;

                var owner = __instance?.Owner;
                if (owner?.PublicInfo == null)
                    return true;
                if (owner.Color == EPlayerColor.Black || owner.Color == EPlayerColor.Dark)
                    return true;                 // 黑洞保留：黑方技能不受限
                if (!FrozenWhiteIds.Contains(owner.PublicInfo.PlayerId))
                    return true;

                Plugin.Log.LogInfo(
                    $"[HS] TraditionalMode：白方 #{owner.PublicInfo.PlayerId} 在冻结期尝试使用技能，已拦截。");
                return false;
            }
        }

        // ══ 第一段结束：切到第二段（重置倒计时 + 冻结白方）═══════════

        [HarmonyPatch(typeof(GameRoom), "SurvivalTick")]
        internal static class TickHook
        {
            /// <summary>
            /// 在剩余 1 秒时切换，保证第一段**永远不归 0**（房主口径：防客户端问题）。
            /// 只改 RemainTime、返回 true，让原方法继续 tick 并自续约。
            /// </summary>
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            private static void Prefix(GameRoom __instance)
            {
                if (ModeRuntime.Bypass || !ActiveThisRound)
                    return;

                var tm = TimeManager.Instance;
                if (__instance == null || tm == null)
                    return;
                if (__instance.State != EGameState.Survive || tm.Paused)
                    return;
                if (WhiteWinFeature.IsAllClear())
                    return;                      // 任务已全清，交给结局流程

                // 可选项：第二段剩余 30 秒时提前结束。
                // 在 31 秒归零，客户端根本不会收到 30 秒的 S_TIME ⇒ 不会进入最后 30 秒的
                // 项圈警报闪烁；随后 WhiteWinFeature 按正常规则裁定（不自己结算）。
                if (_phase == Phase.Search
                    && EndAtThirty != null && EndAtThirty.Value
                    && tm.RemainTime > 0f && tm.RemainTime <= 31f)
                {
                    tm.UpdateRemainTime(-tm.RemainTime);
                    return;
                }

                if (_phase != Phase.Countdown)
                    return;
                if (tm.RemainTime > 1f)
                    return;                      // 第一段还没到切换点

                EnterSearch(__instance, tm);
            }

            /// <summary>第二段归零 / 状态失效时撤销白方冻结。</summary>
            [HarmonyPostfix]
            private static void Postfix(GameRoom __instance)
            {
                if (!ActiveThisRound)
                {
                    // HS_Mode 被关掉（或本局未锁存）—— 撤销冻结，但**不移除空壳/幽灵**：
                    // 中途交还会让客户端（仍是死亡幽灵）重新控制空壳。统一等 StartLobby。
                    if (_phase != Phase.None || FrozenWhites.Count > 0 || _black != null)
                    {
                        _phase = Phase.None;
                        CleanupBuffs();
                    }
                    return;
                }

                if (__instance == null || __instance.State != EGameState.Survive)
                {
                    if (_phase != Phase.None || FrozenWhites.Count > 0
                        || _black != null || ShellLinks.Count > 0)
                    {
                        _phase = Phase.None;
                        CleanupBuffs();
                    }
                    return;
                }

                if (_phase == Phase.Countdown && (_black == null || !_black.IsAlive))
                {
                    _phase = Phase.None;
                    CleanupBuffs();
                    return;
                }

                if (_phase != Phase.Search)
                    return;

                var tm = TimeManager.Instance;
                if (tm == null)
                {
                    CleanupBuffs();
                    _phase = Phase.None;
                    return;
                }

                // 第二段结束：正常判胜负由 WhiteWinFeature / 原版处理。
                // 只在「已经裁定」或「已离开 Survive」后解冻 —— 若在归零当帧就解冻，
                // 会让人在判定前多动约 1 秒（原版要等下一个 SurvivalTick 才判 0）。
                if (tm.RemainTime <= 0f
                    && (EndingRuleFeature.Decided || __instance.State != EGameState.Survive))
                {
                    CleanupBuffs();
                    _phase = Phase.None;
                }
            }
        }

        private static void EnterSearch(GameRoom room, TimeManager tm)
        {
            ClearBlackArrow();
            _phase = Phase.Search;

            float target = _initialRemain > 1f
                ? _initialRemain
                : (tm.TotalTime > 0f ? tm.TotalTime : 120f);
            target = global::System.Math.Max(5f, target);

            // 把倒计时重置为初始限制。当前是 1 秒，所以这里通常是 +（target-1）。
            // 原方法随后会 Tick 一次（-1 秒），这是既有 1Hz 节拍的正常损耗。
            tm.UpdateRemainTime(target - tm.RemainTime);

            // 黑方的计数时停到此结束（即使 TheWorld 还剩不到 1 秒也一并清掉）。
            _black?.BuffComponent?.RemoveBuffForce(EBuffType.TheWorld);

            if (ShellSpectator != null && ShellSpectator.Value)
            {
                int shells = EnterShellSearch(room);
                Plugin.Log.LogInfo(
                    $"[HS] TraditionalMode：计数结束 ⇒ 倒计时重置为 {target:F0} 秒，"
                    + $"空壳旁观模式已处理 {shells} 名白方（黑方开始寻找）。");
            }
            else
            {
                FreezeWhites(room, target);
                Plugin.Log.LogInfo(
                    $"[HS] TraditionalMode：计数结束 ⇒ 倒计时重置为 {target:F0} 秒，"
                    + $"已冻结 {FrozenWhites.Count} 名白方至本轮结束（黑方开始寻找）。");
            }
        }

        /// <summary>
        /// 空壳旁观（纯服务端）：
        ///   · 原 ID 的 Player 变 dummy 空壳，保留位置/角色/名字/座位/分数，可被黑刀；
        ///   · 新 ID 的 spectator 幽灵只承载会话、移动与区域，客户端不知道它的存在；
        ///   · 白方原客户端收到 S_DEAD，走原版死亡幽灵视角
        ///     （死亡消息收尾会 CanControl=true + ShowUI，约 6 秒后即可移动）；
        ///   · 原客户端的 C_MOVE 由原 session 直接落到新 ID 幽灵（session.Player 已换成幽灵），
        ///     空壳不会跟着跑。
        /// 离开生存阶段/回大厅时由 ReleaseShells 把身份交还原 ID。
        /// </summary>
        private static int EnterShellSearch(GameRoom room)
        {
            if (room?.Players == null)
                return 0;

            int count = 0;
            foreach (var player in room.Players.ToList())
            {
                if (player?.PublicInfo == null || player.Session == null)
                    continue;
                if (!player.IsAlive || player.IsSpectator || player.IsDummy)
                    continue;
                if (player.Color == EPlayerColor.Black || player.Color == EPlayerColor.Dark)
                    continue;

                if (EnterOneShell(room, player))
                    count++;
            }
            return count;
        }

        private static bool EnterOneShell(GameRoom room, GamePlayer player)
        {
            int pid = player.PublicInfo.PlayerId;
            HostPeerSession live = player.Session;
            string name = player.Name;
            string account = player.AccountID ?? live.PlayerID ?? "";
            var owned = player.OwnedCharacterIds != null
                ? new List<int>(player.OwnedCharacterIds)
                : new List<int>();
            PosInfo pos = player.PublicInfo.Pos.Clone();
            int characterId = player.PublicInfo.CharacterId;
            EPlayerColor color = player.Color;
            var steamId = live.SteamId;

            GamePlayer ghost = null;
            GamePlayer visual = null;
            int visualId = 0;
            bool shellDummy = false;

            // 关键不变量：空壳的原 ID 座位必须仍被占用，否则 CreatePlayer 可能把同一个 ID
            // 再分配给幽灵；座位表失配时（迁移/误释放）新玩家也会撞到该 ID。
            MarkSeat(player);
            if (!Server.ObjectUtils.HasFreeSeat())
            {
                Plugin.Log.LogWarning(
                    $"[HS] TraditionalMode/Shell：#{pid} 没有空余座位，放弃本次空壳转换。");
                return false;
            }

            try
            {
                // 1) 原 ID 变空壳。手写 IsDummy，不走 ConvertToDummy：
                //    后者会广播 S_PLAYER_DUMMY_CHANGED（客户端名条 dummy 化 +
                //    TryRestoreLobbyMembership），也会触发 OnDamagedEvent 掉手持物。
                if (!SetIsDummy(player, true))
                {
                    Plugin.Log.LogWarning(
                        "[HS] TraditionalMode/Shell：找不到 IsDummy 字段，跳过本次空壳转换。");
                    return false;
                }
                shellDummy = true;
                ShellIds.Add(pid);

                // 2) 空壳脱离真人连接；SteamId 保留（roster 人数配对用），
                //    底层为空（被黑刀时 S_DEAD 不会误发到客户端）。
                player.DetachSession(new HostPeerSession(null)
                {
                    SteamId = steamId,
                    PlayerID = account,
                    Player = player
                });
                room.MarkRosterDirty();

                // 3) 新 ID 幽灵：session.Player 换成幽灵，
                //    客户端后续 C_MOVE 会直接落到它身上（服务端 HandleMove 用 session.Player）。
                ghost = Server.ObjectUtils.CreatePlayer(live, name);
                int ghostId = ghost.PublicInfo.PlayerId;
                bool duplicateId = false;
                foreach (var other in room.Players)
                {
                    if (other != null && other != ghost
                        && other.PublicInfo?.PlayerId == ghostId)
                    {
                        duplicateId = true;
                        break;
                    }
                }
                if (ghostId <= 0 || ghostId == pid || duplicateId)
                {
                    throw new global::System.InvalidOperationException(
                        $"幽灵 ID 非法/重复：shell={pid}, ghost={ghostId}");
                }
                GhostIds.Add(ghostId);
                ghost.IsSpectator = true;
                ghost.Color = color;
                ghost.OwnedCharacterIds = owned;
                ghost.CharacterId = characterId;
                ghost.PublicInfo.CharacterId = characterId;
                ghost.PublicInfo.HandItemId = -1;
                ghost.PublicInfo.State = EPlayerState.Idle;
                ghost.PublicInfo.LookLeft = player.PublicInfo.LookLeft;
                ghost.PublicInfo.Pos = pos.Clone();
                ghost.PublicInfo.IsGhost = true;
                room.Players.Add(ghost);
                room.MarkRosterDirty();

                ghost.MakeSpectatorGhost();
                room.AlivePlayers.Remove(ghost);
                // 刻意不加入 DeadPlayers：空壳被刀时 OnDead 的 EnterGhostVisibility 会把
                // 死者的 S_SPAWN 发给 DeadPlayers，而 ghost.Session 就是原客户端 session ⇒
                // 客户端会收到“自己的空壳”S_SPAWN，把 MyPlayer 加进 Players 并覆盖 State。
                // ghost 只用于承载 session/移动/区域，不需要参与幽灵可见性。

                // 4) 原客户端先变死亡幽灵，再发区域包：
                //    客户端 Map.ChangeArea 对 IsAlive=false 走"只换房间、不动相机"的分支，
                //    不会把相机抢到 CameraTargetId=0 上。
                live.Send(new S_DEAD());
                ghost.ChangeArea(pos, true);

                // 5) 本人客户端的视觉空壳：独立 ID + 原昵称/角色/位置。
                //    原 ID 的 MyPlayer 已经是死亡幽灵，同 ID 不可能再显示一个空壳；
                //    用一个只发给本人的“视觉 Player”来渲染自己的空壳。
                visual = CreateVisualShell(player, name, characterId, pos, color, owned, out visualId);
                live.Send(new S_ADD_PLAYER
                {
                    PlayerId = visualId,
                    Name = name,
                    AccountId = "",
                    CharacterId = characterId
                });
                live.Send(new S_SPAWN { Player = visual.PublicInfo.Clone() });

                // 6) 幽灵视角：补黑方标记与其他玩家实体。
                //    必须排除空壳自己、幽灵自己、以及任何观战者：
                //    客户端收到 S_SPAWN(空壳 ID) 会把 MyPlayer 从死亡态覆盖回空壳状态。
                foreach (var p in room.Players)
                {
                    if (p?.PublicInfo == null || p == player || p == ghost)
                        continue;
                    if (p.IsSpectator || GhostIds.Contains(p.PublicInfo.PlayerId))
                        continue;
                    if (p.Color == EPlayerColor.Black || p.Color == EPlayerColor.Dark)
                    {
                        live.Send(new S_NOTIFY_BLACK { PlayerId = p.PublicInfo.PlayerId });
                    }
                    live.Send(new S_SPAWN { Player = p.PublicInfo.Clone() });
                }

                // 7) 记录映射。
                ShellLinks.Add(new ShellLink
                {
                    ShellId = pid,
                    Shell = player,
                    Ghost = ghost,
                    LiveSession = live,
                    Account = account,
                    Visual = visual,
                    VisualId = visualId
                });

                Plugin.Log.LogInfo(
                    $"[HS] TraditionalMode/Shell：#{pid} 保留原 ID 空壳，另建幽灵 #{ghost.PublicInfo.PlayerId}；"
                    + "客户端走原版死亡幽灵视角（约 6 秒后恢复控制）。");
                return true;
            }
            catch (global::System.Exception ex)
            {
                // 半转换回滚：先撤幽灵，再把原 ID 的 Session/IsDummy 还原。
                try
                {
                    if (ghost != null)
                    {
                        int failedGhostId = ghost.PublicInfo?.PlayerId ?? 0;
                        ghost.Clear();
                        room.Players.Remove(ghost);
                        room.AlivePlayers.Remove(ghost);
                        room.DeadPlayers.Remove(ghost);
                        if (failedGhostId > 0 && failedGhostId != pid)
                            FreeGhostSeat(ghost);
                        GhostIds.Remove(failedGhostId);
                        if (live.Player == ghost)
                            live.Player = player;
                    }
                    ShellIds.Remove(pid);
                    if (shellDummy)
                        SetIsDummy(player, false);
                    player.DetachSession(live);
                    live.PlayerID = account;
                    if (live.Player == null || live.Player == ghost)
                        live.Player = player;
                    MarkSeat(player);
                    if (ghost != null)
                    {
                        // 幽灵 MakeSpectatorGhost 会把本人客户端速度设为 840；回滚也要收回。
                        player.PrivateInfo.Speed = Define.INIT_SPEED;
                        SendLobbySpeed(live);
                    }
                    room.MarkRosterDirty();
                }
                catch (global::System.Exception rollbackEx)
                {
                    Plugin.Log.LogWarning(
                        $"[HS] TraditionalMode/Shell：#{pid} 回滚失败 — {rollbackEx.Message}");
                }
                Plugin.Log.LogWarning(
                    $"[HS] TraditionalMode/Shell：#{pid} 空壳旁观转换失败 — "
                    + (ex.InnerException ?? ex).Message);
                return false;
            }
        }

        private static bool SetIsDummy(GamePlayer player, bool value)
        {
            if (IsDummyField == null || player == null)
                return false;
            IsDummyField.SetValue(player, value);
            return true;
        }

        private static bool SetIsAlive(GamePlayer player, bool value)
        {
            if (IsAliveField == null || player == null)
                return false;
            IsAliveField.SetValue(player, value);
            return true;
        }

        /// <summary>只恢复本模式空壳客户端的大厅速度（普通死亡幽灵不走这里）。</summary>
        private static void SendLobbySpeed(HostPeerSession live)
        {
            live?.Send(new S_MODIFY_MY_PLAYER
            {
                Type = EModifyMyPlayerEvent.ChangeSpeed,
                Value = Define.INIT_SPEED
            });
        }

        /// <summary>幽灵是 ObjectUtils.CreatePlayer 分配的临时座位；移除时必须归还，否则多局后座位耗尽。</summary>
        private static void FreeGhostSeat(GamePlayer ghost)
        {
            int id = ghost?.PublicInfo?.PlayerId ?? 0;
            if (id <= 0 || id > Server.ObjectUtils.PlayerSeatList.Count)
                return;
            Server.ObjectUtils.PlayerSeatList[id - 1] = false;
        }

        /// <summary>强制把玩家当前 ID 的座位标为占用；修复迁移/误释放后的座位表失配。</summary>
        private static void MarkSeat(GamePlayer player)
        {
            int id = player?.PublicInfo?.PlayerId ?? 0;
            if (id <= 0)
                return;
            Server.ObjectUtils.HasFreeSeat();   // 先 FillSeats 到 16
            if (id <= Server.ObjectUtils.PlayerSeatList.Count)
                Server.ObjectUtils.PlayerSeatList[id - 1] = true;
        }

        /// <summary>
        /// 新玩家加入前先按当前 Players 重同步座位表：如果大厅里仍有一个原 ID=1 的空壳，
        /// 而座位表被误置为 false，HandleEnterPlayer 会把它再分给新玩家，出现两个 id=1。
        /// 只把“已有玩家”的座位标 true，不释放任何座位，也不改现有玩家。
        /// </summary>
        [HarmonyPatch(typeof(GameRoom), nameof(GameRoom.HandleEnterPlayer))]
        internal static class JoinSeatResyncHook
        {
            // 与上游 Patch.EnterPlayer 的 Prefix 同点：座位表必须在原版/上游分配座位之前
            // 重同步，否则空壳占位会被再分配一次。模式关闭时本钩子只做只读同步。
            [HarmonyPriority(Priority.First)]
            [HarmonyPrefix]
            private static void Prefix(GameRoom __instance)
            {
                if (__instance?.Players == null)
                    return;
                Server.ObjectUtils.HasFreeSeat();
                var seen = new HashSet<int>();
                foreach (var player in __instance.Players)
                {
                    int id = player?.PublicInfo?.PlayerId ?? 0;
                    if (id <= 0)
                        continue;
                    MarkSeat(player);
                    if (!seen.Add(id))
                    {
                        Plugin.Log.LogWarning(
                            $"[HS] TraditionalMode/Seat：检测到重复 PlayerId={id}，"
                            + "座位表已按 Players 重同步；如果新玩家已分到重复 ID，需要重进房间。");
                    }
                }
            }
        }

        /// <summary>
        /// 只发给本人客户端的视觉空壳。ID 取保留段，不占真实座位；
        /// 昵称/角色/位置/手持物与原空壳一致，服务端不把它放进 Players/Area。
        /// </summary>
        private static GamePlayer CreateVisualShell(
            GamePlayer shell, string name, int characterId, PosInfo pos,
            EPlayerColor color, List<int> owned, out int visualId)
        {
            visualId = NextVisualId();
            var session = new HostPeerSession(null)
            {
                PlayerID = "",
                Player = null
            };
            var visual = new Server.Game.Player(visualId, session, name);
            session.Player = visual;
            SetIsAlive(visual, true);
            visual.IsSpectator = false;
            visual.Color = color;
            visual.OwnedCharacterIds = new List<int>(owned);
            visual.CharacterId = characterId;
            visual.PublicInfo.CharacterId = characterId;
            visual.PublicInfo.Pos = pos.Clone();
            visual.PublicInfo.State = shell.PublicInfo.State;
            visual.PublicInfo.LookLeft = shell.PublicInfo.LookLeft;
            visual.PublicInfo.HandItemId = shell.PublicInfo.HandItemId;
            visual.PublicInfo.IsGhost = false;
            return visual;
        }

        private static int NextVisualId()
        {
            _visualSeq = (_visualSeq + 1) % 100000;
            return VisualIdBase + _visualSeq;
        }

        /// <summary>
        /// 把真实空壳的服务端状态/手持物同步到本人客户端的视觉空壳。
        /// 伪装会使空壳 State=Hide（客户端 PlayerStealth），解除后回 Idle；
        /// 不补这一步，视觉壳会一直停在透明状态。
        /// </summary>
        internal static void SyncVisualShell(GamePlayer shell, string reason)
        {
            if (shell?.PublicInfo == null)
                return;

            ShellLink link = null;
            for (int i = 0; i < ShellLinks.Count; i++)
            {
                var item = ShellLinks[i];
                if (item.Shell == shell || item.ShellId == shell.PublicInfo.PlayerId)
                {
                    link = item;
                    break;
                }
            }
            if (link?.Visual?.PublicInfo == null || link.LiveSession == null || !link.Visual.IsAlive)
                return;

            bool changed = false;
            if (link.Visual.PublicInfo.State != shell.PublicInfo.State)
            {
                link.Visual.PublicInfo.State = shell.PublicInfo.State;
                link.LiveSession.Send(new S_MODIFY_PLAYER
                {
                    PlayerId = link.VisualId,
                    Type = EModifyPlayerEvent.ChangePlayerState,
                    Value = (int)shell.PublicInfo.State
                });
                changed = true;
            }

            if (link.Visual.PublicInfo.HandItemId != shell.PublicInfo.HandItemId)
            {
                link.Visual.PublicInfo.HandItemId = shell.PublicInfo.HandItemId;
                link.LiveSession.Send(new S_MODIFY_PLAYER
                {
                    PlayerId = link.VisualId,
                    Type = EModifyPlayerEvent.ChangeHandItem,
                    Value = shell.PublicInfo.HandItemId
                });
                changed = true;
            }

            if (changed)
            {
                Plugin.Log.LogInfo(
                    $"[HS] TraditionalMode/Shell：视觉空壳 #{link.VisualId} 同步 "
                    + $"state={shell.PublicInfo.State} hand={shell.PublicInfo.HandItemId}（{reason}）。");
            }
        }

        /// <summary>空壳状态可能由伪装/丢弃/拾取改变，tick 兜底同步视觉壳。</summary>
        [HarmonyPatch(typeof(GameRoom), "SurvivalTick")]
        internal static class ShellVisualTickHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                if (ShellLinks.Count == 0)
                    return;
                for (int i = 0; i < ShellLinks.Count; i++)
                    SyncVisualShell(ShellLinks[i].Shell, "tick");
            }
        }

        /// <summary>
        /// 离开生存阶段/回大厅：把原 ID 从空壳恢复成普通玩家，移除服务端幽灵。
        /// 不强行改 IsAlive/State：被刀的空壳保持死亡，交给原版 StartLobby 的 InitLobby 统一恢复。
        /// </summary>
        private static void ReleaseShells(GameRoom room, string why)
        {
            if (ShellLinks.Count == 0)
                return;

            foreach (var link in ShellLinks.ToList())
            {
                try
                {
                    var ghost = link.Ghost;
                    if (ghost != null)
                    {
                        ghost.Clear();
                        room?.Players?.Remove(ghost);
                        room?.AlivePlayers?.Remove(ghost);
                        room?.DeadPlayers?.Remove(ghost);
                        int ghostId = ghost.PublicInfo?.PlayerId ?? 0;
                        if (ghostId > 0 && ghostId != link.ShellId)
                            FreeGhostSeat(ghost);
                    }

                    var shell = link.Shell;
                    if (shell != null)
                    {
                        // 先让本人客户端销毁视觉空壳（独立 ID），再交还原 ID 的 session。
                        if (link.VisualId != 0 && link.LiveSession != null)
                        {
                            link.LiveSession.Send(new S_LEAVE_GAME
                            {
                                PlayerId = link.VisualId
                            });
                        }
                        SetIsDummy(shell, false);
                        shell.PublicInfo.IsGhost = false;
                        MarkSeat(shell);
                        if (link.LiveSession != null)
                        {
                            shell.DetachSession(link.LiveSession);
                            link.LiveSession.PlayerID = link.Account ?? "";
                            link.LiveSession.Player = shell;

                            // 空壳幽灵的 MakeSpectatorGhost 把本人客户端速度设成了 840；
                            // 回大厅/结算交还 session 时恢复原版大厅速度 560。
                            shell.PrivateInfo.Speed = Define.INIT_SPEED;
                            SendLobbySpeed(link.LiveSession);
                            Plugin.Log.LogInfo(
                                $"[HS] TraditionalMode/Shell：#{link.ShellId} 交还时速度恢复 "
                                + $"{Define.INIT_SPEED:F0}。");
                        }
                    }
                    room?.MarkRosterDirty();
                }
                catch (global::System.Exception ex)
                {
                    Plugin.Log.LogWarning(
                        $"[HS] TraditionalMode/Shell：释放 #{link.ShellId} 失败 — {ex.Message}");
                }
            }

            Plugin.Log.LogInfo(
                $"[HS] TraditionalMode/Shell：{why}，已把 {ShellLinks.Count} 个空壳身份交还原 ID，"
                + "并移除服务端幽灵。");
            ResetShellState();
        }

        private static void ResetShellState()
        {
            ShellLinks.Clear();
            ShellIds.Clear();
            GhostIds.Clear();
        }

        /// <summary>
        /// roster 过滤：
        ///   · 服务端幽灵（GhostIds）从所有人名单里摘掉 —— 客户端不知道它，
        ///     避免出现第二个自己/多一个玩家；
        ///   · 空壳（ShellIds）的 IsDummy 对客户端报 false —— 黑方看到的就是原玩家，不是假人。
        /// 原版 BroadcastRoster 只广播一次，无法按收件人分包；
        /// 这里整替成"过滤后的同一份包"。
        /// </summary>
        [HarmonyPatch(typeof(GameRoom), nameof(GameRoom.BroadcastRoster))]
        internal static class RosterShellHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GameRoom __instance)
            {
                if (__instance == null || (ShellIds.Count == 0 && GhostIds.Count == 0))
                    return true;
                if (__instance.IsMigrating)
                    return false;   // 原版守卫：迁移期间静默不发

                // 直接复用原版包（保留 Ping/名字/账号等全部字段），再按需过滤/改写。
                var pkt = __instance.BuildRosterPacket();
                for (int i = pkt.Entries.Count - 1; i >= 0; i--)
                {
                    int id = pkt.Entries[i].PlayerId;
                    if (GhostIds.Contains(id))
                    {
                        pkt.Entries.RemoveAt(i);
                        continue;
                    }
                    if (ShellIds.Contains(id))
                        pkt.Entries[i].IsDummy = false;   // 黑方看到的是原玩家，不是假人
                }
                // 按收件人分包：视觉空壳只出现在**本人**客户端，
                // 否则 ApplyRoster 的差集会每秒把客户端视觉壳 Despawn 掉。
                foreach (var recipient in __instance.Players)
                {
                    if (recipient?.Session == null)
                        continue;

                    var copy = pkt.Clone();
                    foreach (var link in ShellLinks)
                    {
                        if (link.Visual == null || link.VisualId == 0)
                            continue;
                        if (!ReferenceEquals(link.LiveSession, recipient.Session))
                            continue;

                        copy.Entries.Add(new RosterEntry
                        {
                            PlayerId = link.VisualId,
                            Name = link.Shell?.Name ?? "",
                            AccountId = "",
                            SteamId = 0,
                            IsDummy = false,
                            IsAlive = link.Visual.IsAlive,
                            CharacterId = link.Shell?.PublicInfo?.CharacterId ?? 0,
                            IsSpectator = false,
                            PingMs = 0
                        });
                    }
                    recipient.Session.Send(copy);
                }
                return false;
            }
        }

        /// <summary>
        /// 服务端幽灵是 IsAlive=false；原版 Player.Move / GameRoom.HandleMove 在 !IsAlive 时
        /// 不会 ChangeArea，而且会给客户端广播 S_MOVE（客户端并不知道这个幽灵 ID，
        /// 只会污染回放快照）。这里整替幽灵的移动：只更新服务端位置 + 区域包，不广播。
        /// </summary>
        [HarmonyPatch(typeof(GameRoom), nameof(GameRoom.HandleMove), new[] { typeof(GamePlayer), typeof(C_MOVE) })]
        internal static class GhostAreaHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GamePlayer player, C_MOVE pkt)
            {
                if (player?.PublicInfo == null || pkt?.Pos == null)
                    return true;
                if (!GhostIds.Contains(player.PublicInfo.PlayerId))
                    return true;

                PosInfo pos = AreaManager.Instance.ClampToMapBounds(pkt.Pos);
                player.PublicInfo.Pos = pos;
                player.PublicInfo.LookLeft = pkt.LookLeft;
                player.Velocity = pkt.Velocity;
                player.IsMove = pkt.IsMove;
                player.ChangeArea(pos, false);
                return false;
            }
        }

        /// <summary>
        /// 真实空壳（原 ID）被击杀时，把死亡表现同步给本人客户端的视觉空壳：
        /// 先用 DyingVfx 在视觉 ID 上播死亡效果，1.5 秒后再 S_DESPAWN。
        /// 尸体本身由原版 CreateCorpse 广播，本人也能看到。
        /// </summary>
        [HarmonyPatch(typeof(GamePlayer), nameof(GamePlayer.OnDead))]
        internal static class ShellVisualDeathHook
        {
            [HarmonyPostfix]
            private static void Postfix(GamePlayer __instance)
            {
                if (__instance?.PublicInfo == null)
                    return;

                ShellLink link = null;
                foreach (var item in ShellLinks)
                {
                    if (item.Shell == __instance || item.ShellId == __instance.PublicInfo.PlayerId)
                    {
                        link = item;
                        break;
                    }
                }
                if (link?.Visual == null || link.VisualId == 0 || link.LiveSession == null)
                    return;
                if (!link.Visual.IsAlive)
                    return;

                SetIsAlive(link.Visual, false);
                try
                {
                    link.LiveSession.Send(new S_PLAY_EFFECT
                    {
                        Type = EEffectType.DyingVfx,
                        DeviceId = link.VisualId,
                        Pos = __instance.PublicInfo.Pos.Clone()
                    });

                    var live = link.LiveSession;
                    int visualId = link.VisualId;
                    GameRoom.Instance?.PushAfter(1500, () =>
                    {
                        try
                        {
                            live.Send(new S_DESPAWN { PlayerId = visualId });
                        }
                        catch (global::System.Exception)
                        {
                            // 客户端已离开/回大厅时忽略
                        }
                    });
                    GameRoom.Instance?.MarkRosterDirty();
                    Plugin.Log.LogInfo(
                        $"[HS] TraditionalMode/Shell：原 ID #{link.ShellId} 被击杀，"
                        + "已把死亡表现同步到本人客户端的视觉空壳。");
                }
                catch (global::System.Exception ex)
                {
                    Plugin.Log.LogWarning(
                        $"[HS] TraditionalMode/Shell：#{link.ShellId} 视觉空壳死亡同步失败 — {ex.Message}");
                }
            }
        }

        private static void FreezeWhites(GameRoom room, float targetRemain)
        {
            FrozenWhites.Clear();
            FrozenWhiteIds.Clear();
            if (room?.Players == null)
                return;

            int durationMs = (int)(global::System.Math.Min(3600f, targetRemain + FreezeBufferSeconds) * 1000f);

            foreach (var player in room.Players)
            {
                if (player?.PublicInfo == null || player.Session == null)
                    continue;
                if (!player.IsAlive || player.IsSpectator)
                    continue;
                if (player.Color == EPlayerColor.Black || player.Color == EPlayerColor.Dark)
                    continue;

                try
                {
                    // ⚠ 必须先取消已经起手的黑洞传送：原版 UseTeleport 会先给自己挂 Stop、
                    // 2 秒后 Job 里 RemoveBuffForce(Stop) + Move(dest)。不取消的话，白方在
                    // 冻结前起手的传送会在冻结期间完成，并把我们的 Stop 一起删掉。
                    player.SkillComponent?.CancelTeleport();

                    // 再清同类型残留，保证我们这次的长时长真的生效。
                    player.BuffComponent?.RemoveBuffForce(EBuffType.Stop);
                    player.BuffComponent?.AddBuff(EBuffType.Stop, durationMs);
                    FrozenWhites.Add(player);
                    FrozenWhiteIds.Add(player.PublicInfo.PlayerId);
                }
                catch (global::System.Exception ex)
                {
                    Plugin.Log.LogWarning(
                        $"[HS] TraditionalMode：冻结 #{player.PublicInfo.PlayerId} 失败 — {ex.Message}");
                }
            }
        }

        private static void CleanupBuffs()
        {
            ClearBlackArrow();

            for (int i = 0; i < FrozenWhites.Count; i++)
            {
                try { FrozenWhites[i]?.BuffComponent?.RemoveBuffForce(EBuffType.Stop); }
                catch { /* 撤销失败不能影响换局 */ }
            }
            FrozenWhites.Clear();
            FrozenWhiteIds.Clear();

            try { _black?.BuffComponent?.RemoveBuffForce(EBuffType.TheWorld); }
            catch { /* 同上 */ }

            _black = null;
        }

        // ══ 任务 / 击杀不再改变倒计时 ═════════════════════════════════

        /// <summary>
        /// 包住 MissionManager.ClearMission：进入时记深度，返回后复位。
        /// MissionManager 在本程序集外是 internal，只能反射定位。
        /// </summary>
        [HarmonyPatch]
        internal static class MissionClearHook
        {
            [HarmonyTargetMethod]
            private static MethodBase Target()
            {
                var type = AccessTools.TypeByName("Server.Game.MissionManager");
                return type == null ? null : AccessTools.Method(type, "ClearMission");
            }

            [HarmonyPrefix]
            private static void Prefix()
            {
                if (SuppressTimeChanges)
                    _missionDepth++;
            }

            [HarmonyPostfix]
            private static void Postfix()
            {
                if (_missionDepth > 0)
                    _missionDepth--;
            }
        }

        /// <summary>
        /// 任务完成时原版会 UpdateRemainTime(+N)。把这一次的增量清零。
        /// 钉 Priority.First：必须在 MissionTimePenaltyFeature 的捕获钩子之前，
        /// 否则它会先捕获原值、再在 Postfix 里补扣。
        /// </summary>
        [HarmonyPatch(typeof(TimeManager), nameof(TimeManager.UpdateRemainTime))]
        internal static class RemainTimeFreezeHook
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.First)]
            private static void Prefix(ref float delta)
            {
                if (!SuppressTimeChanges || _missionDepth <= 0)
                    return;

                delta = 0f;
            }
        }

        /// <summary>
        /// 客户端会按 S_MISSION_CLEAR.AddTime 显示「+N SEC」浮字；
        /// 时间已不改，包里的 AddTime 也一并清零，避免界面与真实倒计时不一致。
        /// </summary>
        [HarmonyPatch(typeof(GameRoom), "Broadcast", new[] { typeof(IMessage), typeof(int) })]
        internal static class MissionClearPacketHook
        {
            [HarmonyPrefix]
            private static void Prefix(IMessage packet)
            {
                if (!SuppressTimeChanges || !(packet is S_MISSION_CLEAR clear))
                    return;

                clear.AddTime = 0;
            }
        }
    }
}
