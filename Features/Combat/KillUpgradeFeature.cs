using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using Protocol;
using Server.Game;
using HideAndSeek.Core;
using HideAndSeek.Features.Vision;
using HideAndSeek.Features.Rule;
using GamePlayer = Server.Game.Player;

namespace HideAndSeek.Features.Combat
{
    /// <summary>
    /// 黑学分：黑方每杀一名白方获得学分，累积后可换取三项永久强化。
    ///
    /// 发放规则（可配）：
    ///   每股学分 = 池子总量 ÷ **白方人数**（分母去掉黑方自己）
    ///   即 3 人 2 白时每杀一人得 1/2 池子；7 人 6 白时得 1/6 池子。
    ///   池子总量固定，因此**杀光全部白方恰好发完整个池子**。
    ///
    /// 花费规则：
    ///   3 个方向 × 每项 3 级 = 9 级硬上限；每级固定成本 ≈ 池子的 17%
    ///   （基准：8 人 7 白、杀掉 6 人 → 6/7 池子 ≈ 够点 5 级）。
    ///   "5 级"是预算结果而非上限 —— 杀得少就点得少。
    ///
    /// 三项效果都通过**改写既有功能的配置项**生效，因此天然可热调：
    ///   vision → AoiCullingFeature.EnterRange / ExitRange（× 1.5 每级）
    ///   speed  → SpeedBoostFeature.BlackSpeedMul（+ 0.1 每级）
    ///   task   → WhiteWinFeature.MinMissionProgress（+ 10 每级）
    ///
    /// 每次升级都会：系统告示（全房可见）+ 写入发信机聊天记录（任何人可回溯）。
    /// </summary>
    [PatchFeature(
        section: "KillUpgrade",
        description: "黑学分：击杀获得学分，可换取视野/移速/任务门槛三项强化（每项最多 3 级）。",
        defaultEnabled: true,
        side: FeatureSide.Host)]
    internal static class KillUpgradeFeature
    {
        [ConfigField(100f, "学分池总量。杀光全部白方恰好发完。", Min = 10f, Max = 10000f)]
        public static ConfigEntry<float> PoolTotal;

        [ConfigField(18f, "每级消耗（池子的百分比）。默认 18% → 6/7 池子约够点 5 级。",
            Min = 1f, Max = 100f)]
        public static ConfigEntry<float> CostPercentPerLevel;

        [ConfigField(3, "每个方向的最大等级。", Min = 0f, Max = 9f)]
        public static ConfigEntry<int> MaxLevelPerItem;

        [ConfigField(0.5f, "【视野】每级扩大比例。0.5 = 每级 +50%（连升三级 = 2.5 倍）。",
            Min = 0f, Max = 5f)]
        public static ConfigEntry<float> VisionBonusPerLevel;

        [ConfigField(0.0667f, "【移速】每级增加量（加到 SpeedBoost.BlackSpeedMul）。0.0667 × 3 级 ≈ 0.2 → 满级移速 1.2。",
            Min = 0f, Max = 2f)]
        public static ConfigEntry<float> SpeedBonusPerLevel;

        [ConfigField(10f, "【任务门槛】每级增加的任务进度要求（加到 WhiteWinOnTimeout.MinMissionProgress）。",
            Min = 0f, Max = 200f)]
        public static ConfigEntry<float> TaskBonusPerLevel;

        [ConfigField(false, "允许 /cre t（任务门槛）升级方向。默认关闭：黑方不能抬高白方获胜所需的最低任务进度。")]
        public static ConfigEntry<bool> AllowTaskUpgrade;

        [ConfigField(true, "每次升级向全场发系统告示（同时进入发信机记录）。")]
        public static ConfigEntry<bool> AnnounceUpgrade;

        /// <summary>方向索引：0=视野 1=移速 2=任务门槛。</summary>
        internal const int DirVision = 0;
        internal const int DirSpeed = 1;
        internal const int DirTask = 2;
        internal const int DirCount = 3;

        private static float _credits;
        private static readonly int[] Levels = new int[DirCount];

        /// <summary>已被我们改写过的基础值快照，用于"先还原再套用"避免叠加。</summary>
        /// <summary>开局时的白方总数（学分分母基准，整局固定）。0 = 尚未记录。</summary>
        private static int _totalWhitesAtStart;
        /// <summary>上一次套用后的黑方移速，用于判断是否需要推给客户端（避免每秒空推）。</summary>
        private static float _lastAppliedSpeed = float.NaN;
        private static float _baseEnter = -1f;


        private static float _baseExit = -1f;
        private static float _baseSpeed = -1f;

        internal static float Credits => _credits;

        internal static int LevelOf(int dir)
            => dir >= 0 && dir < DirCount ? Levels[dir] : 0;

        // ── 击杀发放 ────────────────────────────────────────────────
        [HarmonyPatch(typeof(GamePlayer), "OnDeadMurder")]
        internal static class KillHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                Diagnostics.Hit("KillUpgrade");
                if (ModeRuntime.Bypass)
                    return;

                var room = GameRoom.Instance;
                if (room == null || room.State != EGameState.Survive)
                    return;

                int whites = 0;
                foreach (var p in room.Players)
                {
                    if (p?.PublicInfo == null || !p.IsAlive)
                        continue;
                    if (p.Color == EPlayerColor.White)
                        whites++;
                }

                // 刚被杀的那个可能已被置为 Hide，所以白方分母取"当前存活白方数 + 1"，
                // 这样在 2 白局面下每杀一人得 1/2、6 白局面下得 1/6，与开局口径一致。
                // 分母必须用**开局白方总数**（整局固定）。用当前存活数会越杀越小、
            // 每次所得越来越大，总发放量远超 PoolTotal —— 8 人房实测 6 杀能拿 159
            // 而非 100，于是能升 8 级而不是 4 级。
            // 分母 = **可击杀人数** = 开局白方总数 - 1。
            // 最后一名白方是黑方的胜利条件（杀了就结束），不会被计入击杀收益，
            // 所以按白方总数算会低估每股：7 白时 100/7=14.3、杀满 6 人仅 85.7，
            // 差 4.3 就能点到第 5 级。改成 -1 后每股 100/6=16.7，杀满正好 100，可升 5 级。
            // 露娜计入分母（她确实占一个白方名额），不单独扣除。
            int total = _totalWhitesAtStart > 0 ? _totalWhitesAtStart : (whites + 1);
            int divisor = total > 1 ? (total - 1) : 1;
                if (divisor <= 0)
                    divisor = 1;

                float share = (PoolTotal?.Value ?? 100f) / divisor;
                _credits += share;

                Plugin.Log.LogInfo(
                    $"[HS] KillUpgrade：击杀获得 {share:F1} 学分（池子 {PoolTotal?.Value:F0} ÷ {divisor}），当前 {_credits:F1}。");

                // 击杀本身不播报：死亡信息已由 BroadcastFeature.DeathAnnounce 负责，
                // 这里再播一次会重复刷屏。
            }
        }

        // ── 升级 ────────────────────────────────────────────────────
        internal static bool TryUpgrade(GameRoom room, int dir, out string message)
        {
            message = null;

            int maxLevel = MaxLevelPerItem?.Value ?? 3;
            if (dir < 0 || dir >= DirCount)
            {
                message = "未知升级方向（vision / speed / task）";
                return false;
            }
            // 任务门槛方向默认禁用：它直接抬高白方获胜所需的最低任务进度，
            // 属于"黑方最低任务上限升级方向"。保留配置，需要时可在 .cfg 里打开。
            if (dir == DirTask && !(AllowTaskUpgrade?.Value ?? false))
            {
                message = "任务门槛升级方向已禁用（[KillUpgrade].AllowTaskUpgrade = false）";
                return false;
            }
            if (Levels[dir] >= maxLevel)
            {
                message = $"{DirName(dir)} 已达到上限 {maxLevel} 级";
                return false;
            }

            float cost = (PoolTotal?.Value ?? 100f) * (CostPercentPerLevel?.Value ?? 18f) / 100f;
            if (_credits < cost)
            {
                message = $"学分不足（需要 {cost:F1}，现有 {_credits:F1}）";
                return false;
            }

            _credits -= cost;
            Levels[dir]++;
            ApplyUpgrades();

            // 播报口径：只说"提升到哪里"，不透露剩余积分（黑方自己 /cre 能看）。
            // 任务门槛那项刻意回避"白方"二字。
            message = UpgradeText(dir, Levels[dir]);
            if (AnnounceUpgrade == null || AnnounceUpgrade.Value)
                // 移速是直接改配置项，客户端不会自行重算 —— 必须推一次，
            // 否则升级后要等下一次 RefreshSpeed（状态切换等）才生效。
            RefreshBlackSpeed(room);

            Announce(room, message);
            Plugin.Log.LogInfo($"[HS] KillUpgrade：{message}");
            return true;
        }

        /// <summary>
        /// 升级后的对外文本。三项各自表述"提升到多少"，不谈剩余积分，也不提"白方"。
        /// 视野显示倍率、移速显示加成、任务门槛显示提升后的数值。
        /// </summary>
        /// <summary>
        /// 帮助文本：逐级列出**实际数值**而不是等级。
        /// "任务升了 2 级"没有信息量；玩家要知道的是"最低任务量提高到了 10、15、20"。
        /// </summary>
        internal static string HelpText()
        {
            int max = MaxLevelPerItem?.Value ?? 3;
            float cost = (PoolTotal?.Value ?? 100f) * (CostPercentPerLevel?.Value ?? 18f) / 100f;
            float vB = VisionBonusPerLevel?.Value ?? 0.5f;
            float sB = SpeedBonusPerLevel?.Value ?? 0.1f;
            float tB = TaskBonusPerLevel?.Value ?? 10f;

            var v = new global::System.Text.StringBuilder();
            var s = new global::System.Text.StringBuilder();
            var k = new global::System.Text.StringBuilder();
            for (int i = 1; i <= max; i++)
            {
                if (i > 1) { v.Append('/'); s.Append('/'); k.Append('/'); }
                v.Append((1f + vB * i).ToString("F1"));
                s.Append((1f + sB * i).ToString("F2"));   // 显示最终移速（含基础 1.0）
                k.Append((tB * i).ToString("F0"));
            }

            bool taskOn = AllowTaskUpgrade?.Value ?? false;
            return $"学分 {_credits:F0} 每级{cost:F0}\n" +
                   $"视野x {v}  速度 {s}\n" +
                   (taskOn ? $"任务量 {k}\n" : "任务量 已禁用\n") +
                   (taskOn ? "用法 /cre v|s|t" : "用法 /cre v|s");
        }
        /// <summary>升级后让所有黑方立刻按新倍率重算移速（否则客户端不更新）。</summary>
        private static void RefreshBlackSpeed(GameRoom room)
        {
            try
            {
                if (room == null)
                    return;
                foreach (var p in room.Players)
                {
                    if (p?.PublicInfo == null || p.Color == EPlayerColor.White)
                        continue;
                    p.BuffComponent?.RefreshSpeed();
                }
            }
            catch (global::System.Exception ex)
            {
                Plugin.Log.LogWarning($"[HS] KillUpgrade：刷新黑方移速失败 — {ex.Message}");
            }
        }
        internal static string UpgradeText(int dir, int level)
        {
            switch (dir)
            {
                case DirVision:
                    return $"黑方地图视野提升 {((VisionBonusPerLevel?.Value ?? 0.5f) * level * 100f):F0}%" + VisionSuffix(level);
                case DirSpeed:
                    return $"黑方速度提升 {((SpeedBonusPerLevel?.Value ?? 0.1f) * level * 100f):F0}%";
                case DirTask:
                    return $"最低任务完成需求提高至 {(TaskBonusPerLevel?.Value ?? 10f) * level:F0}%";
                default:
                    return "强化完成";
            }
        }
        /// <summary>
        /// 视野升级提示的后缀。**只在升到 1 级那一次**返回内容 ——
        /// 那一次正是"隔墙限制被解除"的时刻；2/3 级再重复同一句话，
        /// 能力早已在那儿，不提供新信息（三条告示会拖着同一条尾巴），算冗余。
        ///
        /// 另外，只在 AOI 的隔墙裁剪（BlockByWalls）与它的"视野 1 级解除"（WallsUnlockByVision）
        /// **都开着**时才加 —— 否则那句话是假的，会误导黑方。
        /// </summary>
        private static string VisionSuffix(int level)
        {
            if (level != 1) return "";

            // ⚠️ null 必须当作"**没开**"，与 AoiCullingFeature 内部的判据保持一致：
            //   WallBlocks 里是 `BlockByWalls == null || !Value ⇒ 不裁`，
            //   也就是配置项未绑定（AOI 段没启用）时，隔墙裁剪**根本不生效**
            //   ⇒ 提示也必须跟着不出现，否则就是假提示。
            //   （这两个判据一开始被我写反了：`== null ||` 会把 null 当成开着。）
            bool wallsOn = AoiCullingFeature.BlockByWalls != null && AoiCullingFeature.BlockByWalls.Value;
            bool unlockOn = AoiCullingFeature.WallsUnlockByVision != null && AoiCullingFeature.WallsUnlockByVision.Value;
            return wallsOn && unlockOn ? "（且可隔墙捕获/探测）" : "";
        }

        internal static string DirName(int dir)
        {
            switch (dir)
            {
                case DirVision: return "视野追踪范围";
                case DirSpeed: return "移动速度";
                case DirTask: return "白方任务门槛";
                default: return "?";
            }
        }

        /// <summary>当前额度与三项加成概览。</summary>
        internal static string Status()
        {
            float cost = (PoolTotal?.Value ?? 100f) * (CostPercentPerLevel?.Value ?? 18f) / 100f;
            int max = MaxLevelPerItem?.Value ?? 3;

            float vK = 1f + (VisionBonusPerLevel?.Value ?? 0.5f) * Levels[DirVision];
            float sB = (SpeedBonusPerLevel?.Value ?? 0.1f) * Levels[DirSpeed];
            float tB = (TaskBonusPerLevel?.Value ?? 10f) * Levels[DirTask];

            var sb = new global::System.Text.StringBuilder();
            sb.Append("学分 ").Append(_credits.ToString("F1"))
              .Append(" 每级").Append(cost.ToString("F0"));
            sb.Append('\n').Append("视野v ").Append(Levels[DirVision]).Append('/').Append(max)
              .Append(" x").Append(vK.ToString("F1"));
            sb.Append(" 移速s ").Append(Levels[DirSpeed]).Append('/').Append(max)
              .Append(" +").Append(sB.ToString("F1"));
            sb.Append('\n');
            if (AllowTaskUpgrade?.Value ?? false)
                sb.Append("任务t ").Append(Levels[DirTask]).Append('/').Append(max)
                  .Append(" +").Append(tB.ToString("F0"))
                  .Append("  用法 /cre v|s|t");
            else
                sb.Append("任务t 已禁用  用法 /cre v|s");
            return sb.ToString();
        }

        /// <summary>调试用：直接增减学分（不参与游戏逻辑，仅测试）。</summary>
        internal static void AddCredits(float amount)
        {
            _credits += amount;
            if (_credits < 0f)
                _credits = 0f;
        }

        /// <summary>把三项等级套用到既有功能的配置项上（先还原基础值，避免叠加）。</summary>
        private static void ApplyUpgrades()
        {
            // 视野：扩大 AOI 的进入/退出半径
            if (AoiCullingFeature.EnterRange != null && AoiCullingFeature.ExitRange != null)
            {
                if (_baseEnter < 0f)
                {
                    _baseEnter = AoiCullingFeature.EnterRange.Value;
                    _baseExit = AoiCullingFeature.ExitRange.Value;
                }
                float k = 1f + (VisionBonusPerLevel?.Value ?? 0.5f) * Levels[DirVision];
                AoiCullingFeature.EnterRange.Value = _baseEnter * k;
                AoiCullingFeature.ExitRange.Value = _baseExit * k;
            }

            // 移速：直接加到黑方移速倍率
            if (SpeedBoostFeature.BlackSpeedMul != null)
            {
                if (_baseSpeed < 0f)
                    _baseSpeed = SpeedBoostFeature.BlackSpeedMul.Value;
                SpeedBoostFeature.BlackSpeedMul.Value =
                    _baseSpeed + (SpeedBonusPerLevel?.Value ?? 0.1f) * Levels[DirSpeed];
            }

            // 任务门槛：抬高白方获胜所需进度。
            // ★ 只写**纯内存**的 `MatchTaskBonus`，不再写 `MinMissionProgress.Value` ——
            //   `ConfigEntry.Value` 赋值在 `SaveOnConfigSet = true` 下立刻落盘，局内关游戏/崩溃时
            //   还原回调跑不到，抬高的门槛就永久留在 `.cfg` 里（实测被写成 10 ⇒ 白方永远赢不了）。
            if (TaskBonusPerLevel?.Value > 0f)
            {
                WhiteWinFeature.MatchTaskBonus =
                    (int)(TaskBonusPerLevel.Value * Levels[DirTask]);
            }
        }

        /// <summary>系统告示：全员场聊气泡 + 发信机记录供随时回溯。</summary>
        internal static void Announce(GameRoom room, string text)
        {
            try
            {
                string body = text;   // 不带前缀：文案本身已含「黑方…」，前缀属冗余

                // 0.2.6：全员各自头顶的场聊气泡（收件人自己 id 的 NormalChat）+ 发信机副本。
                ChatOut.SendSelfNoticeToAll(room, body);
                room?.Broadcast(ChatOut.Broadcast(body, EChatType.DeviceChat));
            }
            catch (global::System.Exception ex)
            {
                Plugin.Log.LogWarning($"[HS] KillUpgrade：告示失败 — {ex.Message}");
            }
        }

        /// <summary>
        /// 周期性重算三项加成。ApplyUpgrades 本身幂等（基础值只快照一次），
        /// 所以可以放心反复调用 —— 这样房主改 .cfg 里的每级加成后，
        /// 已经升过级的黑方也会立即跟上，而不用重开一局。
        /// </summary>
        [HarmonyPatch(typeof(GameRoom), "SurvivalTick")]
        internal static class ReapplyHook
        {
            [HarmonyPostfix]
            private static void Postfix(GameRoom __instance)
            {
                if (ModeRuntime.Bypass || __instance == null)
                    return;
                if (__instance.State != EGameState.Survive)
                    return;
                if (Levels[DirVision] == 0 && Levels[DirSpeed] == 0 && Levels[DirTask] == 0)
                    return;                        // 没升过级，无需重算

                ApplyUpgrades();

                // 移速变了才推给客户端 —— 每 tick 都推会让客户端反复重算
                float cur = SpeedBoostFeature.BlackSpeedMul?.Value ?? 1f;
                if (!float.IsNaN(_lastAppliedSpeed)
                    && global::System.Math.Abs(cur - _lastAppliedSpeed) > 0.001f)
                {
                    RefreshBlackSpeed(__instance);
                }
                _lastAppliedSpeed = cur;
            }
        }
        /// <summary>开局时记录白方总数，作为学分分母基准（整局固定）。</summary>
        [HarmonyPatch(typeof(GameRoom), "StartSurvive")]
        internal static class CountWhitesHook
        {
            [HarmonyPostfix]
            private static void Postfix(GameRoom __instance)
            {
                int whites = 0;
                foreach (var p in __instance.Players)
                {
                    if (p?.PublicInfo == null)
                        continue;
                    if (p.Color == EPlayerColor.White)
                        whites++;
                }

                _totalWhitesAtStart = whites;
                float per = (PoolTotal?.Value ?? 100f) / (whites > 0 ? whites : 1);
                Plugin.Log.LogInfo($"[HS] KillUpgrade：开局白方 {whites} 人，每股学分 {per:F1}（池子 {PoolTotal?.Value:F0}）。");
            }
        }
        // ── 生命周期 ────────────────────────────────────────────────

        [HarmonyPatch(typeof(GameRoom), "StartLobby")]
        internal static class LobbyHook
        {
            [HarmonyPostfix]
            private static void Postfix() => ResetAll();
        }

        [HarmonyPatch(typeof(GameRoom), "StartDetective")]
        internal static class DetectiveHook
        {
            [HarmonyPostfix]
            private static void Postfix() => ResetAll();
        }

        private static void ResetAll()
        {
            _credits = 0f;
            for (int i = 0; i < DirCount; i++)
                Levels[i] = 0;

            // 还原被我们改写过的配置，避免跨局继续生效
            if (_baseEnter >= 0f && AoiCullingFeature.EnterRange != null)
            {
                AoiCullingFeature.EnterRange.Value = _baseEnter;
                AoiCullingFeature.ExitRange.Value = _baseExit;
            }
            if (_baseSpeed >= 0f && SpeedBoostFeature.BlackSpeedMul != null)
                SpeedBoostFeature.BlackSpeedMul.Value = _baseSpeed;

            // 任务门槛加成是纯内存的，回合重置直接清零（配置项本身从一开始就没被我们写过）
            WhiteWinFeature.MatchTaskBonus = 0;

            _baseEnter = _baseExit = _baseSpeed = -1f;
            _totalWhitesAtStart = 0;
            _lastAppliedSpeed = float.NaN;
        }
    }
}
