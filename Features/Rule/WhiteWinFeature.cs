using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using HarmonyLib;
using Protocol;
using Server.Game;
using HideAndSeek.Core;
using GamePlayer = Server.Game.Player;

namespace HideAndSeek.Features.Rule
{
    /// <summary>
    /// 限制时间归零 → 白方胜利（原版为黑方胜利）。
    ///
    /// 原版 GameRoom.SurvivalTick（:171245）：
    ///     if (TimeManager.Instance.RemainTime == 0f)
    ///     {
    ///         Corpse corpse = FindOldestUndiscoveredCorpse();
    ///         if (corpse != null) corpse.DiscoverByTimeOver();   // 进调查
    ///         else GameOver();                                   // 黑方胜
    ///         return;
    ///     }
    /// 「撑到时间结束」是捉迷藏里白方的胜利条件，因此在该分支改为白方结算。
    /// 结算流程等价于 MissionManager.ClearAllMission（:166889），全部使用公开 API 复刻，
    /// 避免依赖 internal 类型。
    ///
    /// MinMissionProgress 是白胜的门槛：任务进度不达标时**直接判黑方胜**。
    /// 之所以不回退原版（进 Detective 审判），是因为本玩法禁止尸体报告 ——
    /// 一味回退会得到一个没人能推进的审判阶段。
    /// </summary>
    [HarmonyPatch(typeof(GameRoom), "SurvivalTick")]
    [PatchFeature(
        section: "WhiteWinOnTimeout",
        description: "限制时间归零时判白方胜利（原版为黑方胜利）；可要求最低任务进度。",
        defaultEnabled: true,
        side: FeatureSide.Host)]
    internal static class WhiteWinFeature
    {
        // 字段名不能叫 Enabled —— 会与 PatchLoader 生成的段级 Enabled 配置键冲突
        [ConfigField(true, "限制时间归零时判白方胜利。")]
        public static ConfigEntry<bool> OnTimeout;

        [ConfigField(0, "白方获胜所需的最低任务进度（百分比，0 = 不限制）。" +
            "未达标时时间归零直接判黑方胜 —— 本玩法不报告尸体，故不回退到审判阶段。",
            Min = 0f, Max = 100f)]
        public static ConfigEntry<int> MinMissionProgress;

        /// <summary>
        /// **局内**的任务进度加成（由 `KillUpgradeFeature` 按黑方击杀等级临时抬高门槛），单位百分点。
        ///
        /// ⚠ 必须是**纯内存字段**：它以前是直接写 `MinMissionProgress.Value`，而 `ConfigEntry.Value`
        /// 赋值在 `SaveOnConfigSet = true` 下**立刻落盘** ⇒ 局内关游戏 / 崩溃 / 回大厅中断了还原回调时，
        /// 抬高的门槛就**永久留在 `.cfg`**。实测后果：`.cfg` 里被写成 10，于是每一局
        /// 「时间归零：任务进度 0% &lt; 10% → 判黑方胜利」⇒ 白方**永远赢不了**，一局都不剩，
        /// 而黑方即使一个不杀也会赢并触发项圈自爆。
        ///
        /// 真正的门槛 = `MinMissionProgress`（用户自己设的基准，仍可随时改）**＋** 本字段（仅本局）。
        /// 回退：把 `KillUpgrade` 段关掉，本字段恒为 0，一切回到纯配置行为。
        /// </summary>
        internal static int MatchTaskBonus;

        // MissionManager 在发行程序集中是 internal，相关字段只能反射读取
        // 注意 AccessTools.PropertyGetter 返回的是 getter 的 MethodInfo
        private static MethodInfo _allClearGetter;
        private static MethodInfo _currentPointGetter;
        private static MethodInfo _goalPointGetter;
        private static MethodInfo _instanceGetter;
        private static bool _reflectFailed;

        [HarmonyPrefix]
        private static bool Prefix(GameRoom __instance)
        {
            Diagnostics.Hit("WhiteWinOnTimeout");
            if (ModeRuntime.Bypass)
                return true;
            if (OnTimeout == null || !OnTimeout.Value)
                return true;

            // 与原版一致的前置条件
            if (__instance.State != EGameState.Survive || IsAllClear())
                return true;
            if (TimeManager.Instance.Paused)
                return true;                      // 交给原版重排 tick
            if (TimeManager.Instance.RemainTime != 0f)
                return true;                      // 未归零 → 原版正常 tick

            // 任务进度门槛：不达标就判黑方胜（本玩法无报告，回退原版会进一个推不动的审判）
            // 门槛 = 用户配置的基准 + 本局由击杀升级临时抬高的部分（后者纯内存，不落盘）
            int need = global::System.Math.Max(0, (MinMissionProgress?.Value ?? 0) + MatchTaskBonus);
            if (need > 0)
            {
                int progress = GetMissionProgress();
                if (progress < need)
                {
                    Plugin.Log.LogInfo($"[HS] 时间归零：任务进度 {progress}% < 要求 {need}%"
                        + $"（基准 {MinMissionProgress?.Value ?? 0}% + 局内加成 {MatchTaskBonus}%）→ 判黑方胜利。");
                    TriggerBlackWin(__instance);
                    return false;
                }
            }

            Plugin.Log.LogInfo("[HS] 限制时间归零 → 判白方胜利。");
            TriggerWhiteWin(__instance);
            return false;
        }

        /// <summary>初始化反射句柄；失败则熔断，避免每 tick 抛异常。</summary>
        private static bool EnsureReflect()
        {
            if (_reflectFailed)
                return false;
            if (_instanceGetter != null)
                return true;

            var type = AccessTools.TypeByName("Server.Game.MissionManager");
            if (type == null)
            {
                _reflectFailed = true;
                Plugin.Log.LogWarning("[HS] 找不到 Server.Game.MissionManager，任务进度相关判断将跳过。");
                return false;
            }

            _instanceGetter = AccessTools.PropertyGetter(type, "Instance");
            _allClearGetter = AccessTools.PropertyGetter(type, "AllClear");
            _currentPointGetter = AccessTools.PropertyGetter(type, "CurrentPoint");
            _goalPointGetter = AccessTools.PropertyGetter(type, "GoalPoint");
            return true;
        }

        internal static bool IsAllClear()
        {
            try
            {
                if (!EnsureReflect())
                    return false;

                object instance = _instanceGetter?.Invoke(null, null);
                return instance != null && (bool)(_allClearGetter?.Invoke(instance, null) ?? false);
            }
            catch (global::System.Exception ex)
            {
                _reflectFailed = true;
                Plugin.Log.LogWarning($"[HS] 读取 MissionManager.AllClear 失败：{ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 当前任务完成度百分比。
        /// 口径与官方一致（:166385）：CurrentPoint / GoalPoint * 100。
        /// 注意 GoalPoint = 人数 × 15 是**加权点数预算**，所以 50% 不等于「完成一半任务」。
        /// </summary>
        private static int GetMissionProgress()
        {
            try
            {
                if (!EnsureReflect())
                    return 0;

                object instance = _instanceGetter?.Invoke(null, null);
                if (instance == null)
                    return 0;

                float current = (float)(_currentPointGetter?.Invoke(instance, null) ?? 0f);
                float goal = (float)(_goalPointGetter?.Invoke(instance, null) ?? 0f);
                return goal > 0f ? (int)(current / goal * 100f) : 0;
            }
            catch (global::System.Exception ex)
            {
                _reflectFailed = true;
                Plugin.Log.LogWarning($"[HS] 读取任务进度失败：{ex.Message}");
                return 0;
            }
        }

        /// <summary>
        /// 白方胜利结算。内容与 MissionManager.ClearAllMission(:166889) 逐行等价，
        /// 因此也被 CorpseReportFeature 复用 —— 任务进度顶满 100%（路径 ③）时，
        /// 它拦掉原版取尸进审判的那一步之后，走的就是这里。
        ///
        /// 刻意不在这里打日志：触发原因有两个（限时归零 / 任务全清），
        /// 由调用方各自记录，免得日志把原因说错。
        /// </summary>
        internal static void TriggerWhiteWin(GameRoom room)
        {
            // 【结局裁定】一局只执行一次 —— 倒计时每秒判定、尸体报告、任务全清都会走到这里。
            if (!EndingRuleFeature.Claim("白胜", "触发白方胜利结算"))
                return;

            room.ResultType = EResultType.WhiteWin;
            room.ApplyTeamResults(false, false);   // 0.2.2 两参：(mastermindVotedOut, timeOver)；均 false 保持原版胜负语义

            foreach (GamePlayer player in room.Players)
                player.Session.Send(new S_STOP_CONTROL());

            room.AlertMessageAllPlayers(ESystemMessageType.CompleteClass);
            room.Broadcast(BuildEndingCamera(room, isEnd: true));

            room.PushAfter(13700, delegate
            {
                // 复检：这 13.7 秒里可能已经退房。JobSerializer 的挂起任务不会被退房清理，
                // 不复检就会把新一局也推进结算界面。
                if (room.State != EGameState.Survive)
                    return;

                room.ChangeGameState(EGameState.TotalResult);
                room.Broadcast(BuildEndingCamera(room, isEnd: false));
            });
        }

        /// <summary>
        /// 0.2.6 起 S_ENDING_CAMERA 多了 BlackIds / MastermindId 两个字段，客户端收到
        /// IsEnd=true 后会交给 SchoolElevator.PlayGraduation(BlackIds, MastermindId)。
        /// 这里按原版 MissionManager.ClearAllMission 的口径填充：存活黑方按 PlayerId 升序加入
        /// BlackIds，存活暗方 id 写入 MastermindId；IsEnd=false 不需要这些字段。
        /// </summary>
        private static S_ENDING_CAMERA BuildEndingCamera(GameRoom room, bool isEnd)
        {
            S_ENDING_CAMERA pkt = new S_ENDING_CAMERA { IsEnd = isEnd };
            if (!isEnd || room?.Players == null)
                return pkt;

            foreach (GamePlayer player in room.Players
                         .Where(p => p != null && !p.IsSpectator)
                         .OrderBy(p => p.PublicInfo?.PlayerId ?? 0))
            {
                if (player.PublicInfo == null || !player.IsAlive)
                    continue;

                if (player.Color == EPlayerColor.Black)
                    pkt.BlackIds.Add(player.PublicInfo.PlayerId);
                else if (player.Color == EPlayerColor.Dark)
                    pkt.MastermindId = player.PublicInfo.PlayerId;
            }
            return pkt;
        }

        /// <summary>
        /// 判黑方胜。**不要复用 0.2.2 的原版 GameOver**：它内部传
        /// `ApplyTeamResults(false, timeOver: true)`，timeOver=true 会把 `EPlayerColor.Black`
        /// 判成 Dead 并一起自爆（详见 <see cref="EndingRuleFeature.SettleBlackWin"/>）。
        /// </summary>
        private static void TriggerBlackWin(GameRoom room)
        {
            // 【结局裁定】在 SettleBlackWin 内部 Claim；这里不要再 Claim 一次。
            EndingRuleFeature.SettleBlackWin(room, "倒计时归零但任务进度不足");
        }
    }
}
