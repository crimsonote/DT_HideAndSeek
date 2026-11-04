using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using Protocol;
using Server.Game;
using HideAndSeek.Core;
using GamePlayer = Server.Game.Player;

namespace HideAndSeek.Features.Vision
{
    /// <summary>
    /// 黑方接近预警（心跳）。
    ///
    /// 语义：黑方离某位白方足够近时，**只给那位白方**放一组"心跳"——
    /// 主拍（咚）+ 短促回声（哒），节奏随距离变快。白方据此判断"有人在这片区域"，
    /// 而且因为用的是**世界音**，他会听出**大致方向**（左右耳强弱）。
    ///
    /// ★ 提醒范围 = **这条音效实际能被听到的范围**，而不是"我们打算把包发给谁"。
    ///
    ///   旧实现：判据是「白方到黑方的距离 ≤ 视野 × RangeMul」（默认 900 × 1.4 = 1260），
    ///   而发给客户端的包里 `MaxDistance` 只有「视野」（默认 900）—— 于是 900~1260 之间的白方
    ///   **收到了"这里有个音源"的包，却什么也听不到**：把"通知了客户端"当成了"提醒"。
    ///
    ///   现在：先算出本次心跳的**音效可听范围**（= 会写进 `S_PLAY_WORLD_SFX.MaxDistance` 的那个值），
    ///   再按 `提醒范围 = min(音效范围, MaxRange)` 决定发给谁，并把这个范围**原样写进包** ——
    ///   收到包的白方必然在音效可听范围内，"提醒"因此才成立（范围与可听范围是同一个数）。
    ///
    ///   原版证据（`Assembly-CSharp.decompiled.cs`）：
    ///     :172111  `SendWorldSFX(Player, ESoundType, PosInfo, float distance = 896f)`
    ///              → :172116 `_play_world_sfx_pkt.MaxDistance = distance` ⇒ **音效可听范围就是这个值**
    ///     :36459/:36480 客户端 `Managers.Sound.PlayWorld(key, pos, maxDistance)` → `audioSource.maxDistance = maxDistance`
    ///     :43248/:43254 `Handle_S_PLAY_WORLD_SFX` 用包里的 `MaxDistance` 播 —— 超出该距离音量归零（听不见）
    ///     :130908/:130961 `S_PLAY_WORLD_SFX` 的第 4 个字段就是 `MaxDistance`
    ///
    ///   区分两类"音源"包（都是 1115 号 `S_PLAY_WORLD_SFX`，差别只在**收件人怎么选**）：
    ///     :172111 `SendWorldSFX(Player, …)`          定向给一个人 —— **本功能用它**（只给范围内的白方）
    ///     :172137 `BroadcastWorldSFX(…, PosInfo, distance)` 按 `distance` 过滤收件人（:172143-172146）
    ///              ⇒ 它"谁收到"与"谁听得见"天然一致；而定向发送把两者拆开了，
    ///                所以我们必须自己按**音效可听范围**过滤，不能用别的距离。
    ///
    /// 三条约束（需求明确）：
    ///   1. **不发给黑方自己** —— 用 `SendWorldSFX(Player, …)` 定向，而不是广播
    ///   2. **听不到的人不发** —— 超出提醒范围就完全不管（包里的 `MaxDistance` 与它同值）
    ///   3. **站着不动也要响** —— 节拍由**服务端每帧扫描**驱动，不依赖任何人的移动
    ///
    /// ★ 触发时机（2026-11 修改）：
    ///   旧实现把整段逻辑挂在 1 Hz 的 `GameRoom.SurvivalTick` 上。白方走进范围的时刻与
    ///   下一次 tick 之间最多差约 1 秒；外圈"每 2 tick 一拍"时最多要等到约 2 秒 ——
    ///   表现就是"已经贴到黑方身边了，却要过一会儿才响第一声"。
    ///
    ///   现在改为挂 `JobSerializer.PumpTimers`：
    ///     `DummyClient.HostRuntime.Update` 每帧调用 `GameRoom.Instance.PumpTimers()`，
    ///     而 `PumpTimers` 只把到期的计时任务推进 `Flush`，不改变游戏状态。
    ///   本功能在它的 Postfix 里做一次轻量扫描（**50ms 节流**），用
    ///   `Time.realtimeSinceStartup` 给每个白方单独排下一拍：
    ///     · 白方**第一次进入**提醒范围 → 当次扫描立即发主拍；
    ///     · 之后按距离档位继续：外围 0.5 Hz / 内圈 1 Hz / 贴近 2 Hz；
    ///     · 离开可听范围连续超过 0.25 秒才清除该白方的状态，下次进入仍立即响。
    ///   这样"进圈即响"不再受 1 Hz tick 的相位影响，最坏延迟只有约 50ms
    ///   （再加上一帧的时间）。
    ///
    ///   ⚠ 不能继续用 `SurvivalTick` 做节拍：它每秒才执行一次，本身就是延迟来源；
    ///   也不能用 `TimeManager.SurviveTime` 做节拍时钟 —— 它是 **int、每秒 +1**，
    ///   而且每局被 `ResetSurvival()` 设回 420（见 `docs/事实索引.md`）。
    ///
    /// 节拍怎么表达"缓急"（按最近黑方的距离分档，与旧实现同一组阈值）：
    ///   外围（远）：2 秒一拍 ⇒ 0.5 Hz
    ///   内圈（中）：1 秒一拍 ⇒ 1 Hz
    ///   贴近（近）：0.5 秒一拍 ⇒ 2 Hz
    ///
    /// 客户端那一侧（`Managers.Sound.PlayWorld` :36459）还会据距离决定 `spatialBlend`
    /// （≤448 时变 2D ⇒ 方位感消失；>448 时 3D ⇒ 能听出左右）。
    /// </summary>
    [PatchFeature("ProximityAlert",
        "黑方接近时给白方播放心跳式预警（进圈当帧立即响，之后节奏随距离变快；只发给音效实际覆盖得到的白方，黑方自己不受影响）。",
        defaultEnabled: true, side: FeatureSide.Host)]
    internal static class ProximityAlertFeature
    {
        /// <summary>
        /// 原版 `S_PLAY_WORLD_SFX` 的 `MaxDistance` 缺省值 = 原版默认的世界音效可听范围。
        /// 出处：服务端 `GameRoom.SendWorldSFX`(:172111) / `BroadcastWorldSFX`(:172137) 的
        /// `distance = 896f`；客户端 `Managers.Sound.PlayWorld`(:36459) 的 `maxDistance = 896f`。
        /// 用途：算不出音效范围时退回它（"拿不到就按原版默认算"）。
        /// </summary>
        private const float VanillaSfxRange = 896f;

        /// <summary>
        /// 提醒范围硬上限的**默认值** = 黑方升到 2 级视野后的地图视野范围（世界单位，固定值）。
        ///
        /// 出处（全是**默认值**链，逐行可查；单位 = 世界单位，224 = 一格）：
        ///   · `Features/Vision/AoiCullingFeature.cs:54`  ExitRange 默认 **900**（黑方地图视野基准）
        ///   · `Features/Combat/KillUpgradeFeature.cs:50` VisionBonusPerLevel 默认 **0.5**（"+50% / 级"）
        ///   · `Features/Combat/KillUpgradeFeature.cs:321-323`  `k = 1 + 0.5 × 等级`，直接乘在 ExitRange 上
        ///   ⇒ 2 级 = 900 × (1 + 0.5×2) = 900 × 2 = **1800**
        ///
        /// 各档（同一基准 900）：未升级 900（4.0 格）/ 1 级 1350（6.0 格）/
        /// 2 级 **1800**（8.0 格）/ 3 级 2250（10.0 格）。
        /// ⚠ 若房主改过 `AoiCulling.ExitRange` 或 `KillUpgrade.VisionBonusPerLevel`，
        ///   本默认值**不跟着变**（需求要的就是"固定值"）—— 需要时请直接改 MaxRange。
        /// </summary>
        private const float BlackVisionLevel2Range = 1800f;

        /// <summary>
        /// 高频扫描间隔（秒）。20 Hz：最坏 50ms 发现"刚刚进圈"，对心跳来说已经是"立即"。
        /// 再高没有意义 —— 服务端收到的移动位置本身也有网络间隔，而且徒增每帧开销。
        /// </summary>
        private const float ScanIntervalSeconds = 0.05f;

        /// <summary>
        /// 离开可听范围后的**时间回差**（秒）。
        ///
        /// 为什么不用"退出半径"：如果按距离做回差，退出半径必须比进入半径**更大**
        /// （例如 105%），否则白方在 95%~100% 之间会反复"出圈→进圈"并反复触发立即拍；
        /// 但退出半径一旦大于 `alertRange`，又会在 (alertRange, 105%] 这段**听不到声音**的
        /// 区域里继续发包，违反"听不到的人不发"。
        ///
        /// 所以这里保留"只在 `alertRange` 内发拍"的硬判据，另用 0.25 秒的离圈宽限做去抖：
        /// 离开后 0.25 秒内回来，不算重新进圈；超过 0.25 秒才清状态，下次进圈立即响。
        /// </summary>
        private const float ExitGraceSeconds = 0.25f;

        [ConfigField(true, "启用接近预警。")]
        public static ConfigEntry<bool> AlertEnabled;

        [ConfigField(1.4f, "预警外圈倍率：以 AoiCulling.ExitRange（黑方地图视野）为基准，乘这个倍数就是最外层的感知范围"
            + "（它同时就是心跳音效的可听范围，再受 MaxRange 上限封顶）。",
            Min = 1f, Max = 3f)]
        public static ConfigEntry<float> RangeMul;

        /// <summary>
        /// 提醒范围的**硬上限**：提醒范围 = min(音效可听范围, 本上限)，音效也按这个范围发。
        /// 默认取「黑方 2 级视野」是有意的 —— 既覆盖"能看见黑方走过来"的距离，
        /// 又不会随视野升到 3 级（2250）把心跳铺得整个地图都是。
        /// </summary>
        [ConfigField(BlackVisionLevel2Range,
            "提醒范围硬上限（世界单位）。提醒范围 = min(音效可听范围, 本上限)；"
            + "默认 1800 = 黑方升到 2 级视野后的地图视野范围（AoiCulling.ExitRange 默认 900 × (1 + 0.5×2)）。"
            + "0 = 静音（不发心跳，等于关掉预警）；负数 = 不设上限（跟随 视野 × RangeMul）。",
            Min = -1f, Max = 5000f)]
        public static ConfigEntry<float> MaxRange;

        [ConfigField("IgniteSfx", "主拍音效（咚）。ESoundType 名。")]
        public static ConfigEntry<string> SignalSfx;

        [ConfigField("PurpleCandleSfx", "回声音效（哒）；留空则不发声。ESoundType 名。")]
        public static ConfigEntry<string> EchoSfx;

        [ConfigField(180f, "回声相对主拍的延迟（毫秒）。", Min = 40f, Max = 500f)]
        public static ConfigEntry<float> EchoDelayMs;

        [ConfigField("ScanningSfx", "背景音（每 N 拍垫一次，营造氛围）；留空则不放。ESoundType 名。")]
        public static ConfigEntry<string> BgSfx;

        [ConfigField(4, "背景音每隔几拍放一次（0 = 关闭背景）。", Min = 0f, Max = 16f)]
        public static ConfigEntry<int> BgEveryBeats;

        /// <summary>
        /// 每个白方的心跳状态。key = `PublicInfo.PlayerId`。
        /// `NextBeatAt` = 下一拍时刻；`OutsideSince` = 开始离开可听范围的时刻
        /// （-1 表示当前在范围内）。时刻都用 `Time.realtimeSinceStartup`（单调浮点秒）。
        /// </summary>
        private sealed class BeatState
        {
            public float NextBeatAt;
            public float OutsideSince = -1f;
        }

        private static readonly Dictionary<int, BeatState> States = new Dictionary<int, BeatState>();

        /// <summary>上一轮扫描复用的黑方位置列表，避免每个扫描周期都 new 一个 List。</summary>
        private static readonly List<PosInfo> Blacks = new List<PosInfo>(4);

        /// <summary>上次扫描时刻（`Time.realtimeSinceStartup`），用于 50ms 节流。</summary>
        private static float _lastScanAt = float.NegativeInfinity;

        /// <summary>累计发过多少拍，用来决定背景音什么时候垫一次。</summary>
        private static int _beats;

        /// <summary>上次扫描实际用的提醒范围，仅用于"范围变了就写一条日志"（配置热改时才有变化）。</summary>
        private static float _lastRange = float.NaN;

        /// <summary>上一次写过的说明，用来给每次扫描都会算出来的日志去重（同一条只写一次）。</summary>
        private static string _lastNote;

        /// <summary>
        /// 每帧驱动：`DummyClient.HostRuntime.Update` → `GameRoom.Instance.PumpTimers()`。
        /// 只在房主侧执行；本钩子只做只读扫描 + 发包，不改变任何游戏状态。
        /// </summary>
        [HarmonyPatch(typeof(Server.Game.JobSerializer), "PumpTimers")]
        internal static class FastTickHook
        {
            [HarmonyPostfix]
            private static void Postfix(Server.Game.JobSerializer __instance)
            {
                if (ModeRuntime.Bypass)
                {
                    ResetStates();
                    return;
                }
                if (AlertEnabled == null || !AlertEnabled.Value)
                {
                    ResetStates();
                    return;
                }

                var room = __instance as GameRoom;
                if (room == null || room.State != EGameState.Survive || room.Players == null)
                {
                    ResetStates();
                    return;
                }

                // 50ms 节流：每帧都算没必要，但又要远快于旧的 1 Hz。
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (now - _lastScanAt < ScanIntervalSeconds)
                    return;
                _lastScanAt = now;

                // ① 不会播放声音 ⇒ 不产生提醒（旧版在这里仍会继续走判据、发回声/背景音、记账）
                if (IsSilent(SignalSfx?.Value))
                {
                    Note("主拍音效为空或 none ⇒ 不会播放声音，不产生提醒。");
                    ResetStates();
                    return;
                }

                // 基准范围 = 黑方地图视野（热更新：每次扫描现读）
                float sight = AoiCullingFeature.ExitRange?.Value ?? 900f;
                if (!(sight > 0f))
                {
                    // 视野配置非正数时"音效范围"无从谈起 —— 退回原版默认，别把预警静默搞死
                    Note($"黑方视野为 {sight:F0}（≤0），音效范围退回原版默认 {VanillaSfxRange:F0}。");
                    sight = VanillaSfxRange;
                }

                // ② 音效可听范围（会原样写进包的 MaxDistance）；拿不到就退回原版默认 896
                float sfxRange = sight * (RangeMul?.Value ?? 1.4f);
                if (!(sfxRange > 0f) || float.IsNaN(sfxRange) || float.IsInfinity(sfxRange))
                {
                    Note($"音效范围算不出来（视野 {sight:F0} × 外圈倍率）⇒ 退回原版默认 {VanillaSfxRange:F0}。");
                    sfxRange = VanillaSfxRange;
                }

                // ③ 提醒范围 = min(音效可听范围, 上限)。0 = 静音；负数 = 不设上限。
                float cap = MaxRange?.Value ?? BlackVisionLevel2Range;
                float alertRange = cap == 0f
                    ? 0f
                    : (cap < 0f ? sfxRange : global::System.Math.Min(sfxRange, cap));

                if (!(alertRange > 0f))
                {
                    Note("提醒范围上限为 0 ⇒ 范围为 0，不产生提醒。");
                    ResetStates();
                    return;
                }
                if (cap > 0f && cap < sfxRange)
                {
                    Note($"音效范围 {sfxRange:F0} 超过上限 {cap:F0}，已封顶为 {alertRange:F0}"
                        + "（包里的 MaxDistance 同步收窄，收包者一定听得见）。");
                }
                if (float.IsNaN(_lastRange) || global::System.Math.Abs(alertRange - _lastRange) > 0.5f)
                {
                    _lastRange = alertRange;
                    Plugin.Log.LogInfo(
                        $"[HS] ProximityAlert：提醒范围 = {alertRange:F0}（音效可听范围 {sfxRange:F0}，"
                        + $"上限 {(cap < 0f ? "不限" : cap.ToString("F0"))}，黑方视野 {sight:F0}）。");
                }

                float enter2 = alertRange * alertRange;

                // 先收集黑方位置（可能有多个黑方）。站着不动也要响，所以每帧扫描，不依赖移动事件。
                Blacks.Clear();
                for (int i = 0; i < room.Players.Count; i++)
                {
                    var b = room.Players[i];
                    if (b?.PublicInfo == null || !b.IsAlive)
                        continue;
                    if (b.Color != EPlayerColor.Black && b.Color != EPlayerColor.Dark)
                        continue;
                    var bp = b.PublicInfo.Pos;
                    if (bp != null)
                        Blacks.Add(bp);
                }
                if (Blacks.Count == 0)
                {
                    // 场上没黑方 ⇒ 不需要预警；清掉状态，下一局/下一个黑方出现时重新"进圈即响"。
                    ResetStates();
                    return;
                }

                for (int i = 0; i < room.Players.Count; i++)
                {
                    var p = room.Players[i];
                    if (p?.PublicInfo == null)
                        continue;

                    int pid = p.PublicInfo.PlayerId;

                    // 约束 1：**不发给黑方自己**（只给白方）。非白/死亡/离线的状态一并清掉，
                    // 这样复活或重新入场时会重新走"第一次进圈立即响"。
                    if (p.Session == null || !p.IsAlive || p.Color != EPlayerColor.White)
                    {
                        States.Remove(pid);
                        continue;
                    }

                    var pp = p.PublicInfo.Pos;
                    if (pp == null)
                    {
                        States.Remove(pid);
                        continue;
                    }

                    // 找最近的黑方
                    float best = float.MaxValue;
                    PosInfo bestPos = null;
                    for (int k = 0; k < Blacks.Count; k++)
                    {
                        var bp = Blacks[k];
                        float dx = bp.X - pp.X, dy = bp.Y - pp.Y;
                        float d2 = dx * dx + dy * dy;
                        if (d2 < best)
                        {
                            best = d2;
                            bestPos = bp;
                        }
                    }
                    if (bestPos == null)
                    {
                        States.Remove(pid);
                        continue;
                    }

                    States.TryGetValue(pid, out BeatState st);

                    // 约束 2：**音效听不到的地方不发** —— 判据就是这个音效的可听范围
                    //（不是"我们打算把包发给谁"：定向发送时两者本来可以不一致）。
                    // 超出后先保留状态一小段时间做去抖，但这段时间内**不发拍**，
                    // 因此不会在听不到的 95%~105% 带里发包。
                    if (best > enter2)
                    {
                        if (st == null)
                            continue;
                        if (st.OutsideSince < 0f)
                            st.OutsideSince = now;
                        if (now - st.OutsideSince >= ExitGraceSeconds)
                            States.Remove(pid);
                        continue;
                    }

                    float dist = (float)global::System.Math.Sqrt(best);
                    float interval = IntervalFor(dist, sight);

                    // ★ 核心：第一次进入范围的那次扫描立即发拍，不再等下一个 1 Hz tick。
                    if (st == null)
                    {
                        States[pid] = new BeatState
                        {
                            NextBeatAt = now + interval,
                            OutsideSince = -1f,
                        };
                        Beat(room, p, bestPos, alertRange);
                        continue;
                    }

                    st.OutsideSince = -1f;

                    if (now >= st.NextBeatAt)
                    {
                        Beat(room, p, bestPos, alertRange);
                        st.NextBeatAt = now + interval;
                    }
                    else
                    {
                        // 距离档位变近时，把下一拍提前到"最多一个新间隔之后"；
                        // 不额外补拍，避免在档位边界上多响一下。
                        float earlier = now + interval;
                        if (earlier < st.NextBeatAt)
                            st.NextBeatAt = earlier;
                    }
                }
            }
        }

        /// <summary>
        /// 距离 → 下一拍间隔（秒）。阈值与旧实现一致：外圈 2s / 内圈 1s / 贴近 0.5s。
        /// 注意这里用的是**黑方地图视野** `sight` 分档，不是提醒范围 `alertRange`。
        /// </summary>
        private static float IntervalFor(float dist, float sight)
        {
            if (dist > sight)
                return 2f;                 // 外围：0.5 Hz
            if (dist > sight * 0.4f)
                return 1f;                 // 内圈：1 Hz
            return 0.5f;                   // 贴近：2 Hz
        }

        /// <summary>清掉所有白方的心跳状态；不重置 `_beats`（背景音节拍继续累计）。</summary>
        private static void ResetStates()
        {
            if (States.Count > 0)
                States.Clear();
        }

        /// <summary>整局重置：状态、累计拍数、日志去重、扫描节流全部清空。</summary>
        private static void ResetAll()
        {
            States.Clear();
            Blacks.Clear();
            _beats = 0;
            _lastScanAt = float.NegativeInfinity;
            _lastRange = float.NaN;
            _lastNote = null;
        }

        /// <summary>名字为空或 `none` = 这一发不会播放声音（`SendOne` 里用的是同一个判据）。</summary>
        private static bool IsSilent(string sfxName)
            => string.IsNullOrEmpty(sfxName)
               || sfxName.Equals("none", global::System.StringComparison.OrdinalIgnoreCase);

        /// <summary>关键节点日志：同一条只写一次（本方法在每帧路径上，不能无条件写）。</summary>
        private static void Note(string message)
        {
            if (message == _lastNote)
                return;
            _lastNote = message;
            Plugin.Log.LogInfo("[HS] ProximityAlert：" + message);
        }

        /// <summary>
        /// 发一次心跳（主拍 + 延迟回声 + 偶尔背景音），全部只发给该白方。
        /// <paramref name="maxDistance"/> 既是"谁能听到"的判据，也是写进包的 `MaxDistance`。
        /// </summary>
        private static void Beat(GameRoom room, GamePlayer target, PosInfo sourcePos, float maxDistance)
        {
            if (target?.Session == null || sourcePos == null)
                return;

            _beats++;

            SendOne(target, SignalSfx?.Value, sourcePos, maxDistance);

            string echo = EchoSfx?.Value;
            if (!IsSilent(echo))
            {
                var who = target;
                var at = sourcePos;
                float d = maxDistance;
                float delay = EchoDelayMs?.Value ?? 180f;
                // 回声推迟一点，形成"咚…哒"的双拍
                room.PushAfter((int)delay, delegate { SendOne(who, echo, at, d); });
            }

            int every = BgEveryBeats?.Value ?? 0;
            string bg = BgSfx?.Value;
            if (every > 0 && !IsSilent(bg) && _beats % every == 0)
            {
                SendOne(target, bg, sourcePos, maxDistance);
            }
        }

        /// <summary>
        /// 把某个音效**只**发给一个人（带位置 ⇒ 客户端会算左右方位与距离衰减）。
        /// <paramref name="maxDistance"/> 写进包 ⇒ 客户端 `AudioSource.maxDistance` ⇒ 就是可听范围。
        /// </summary>
        private static void SendOne(GamePlayer target, string sfxName, PosInfo pos, float maxDistance)
        {
            if (IsSilent(sfxName) || target?.Session == null)
                return;
            if (!global::System.Enum.TryParse(sfxName, true, out ESoundType sfx))
            {
                Plugin.Log.LogWarning($"[HS] ProximityAlert：未知音效名 {sfxName}");
                return;
            }
            try
            {
                GameRoom.Instance.SendWorldSFX(target, sfx, pos, maxDistance);
            }
            catch (global::System.Exception ex)
            {
                Plugin.Log.LogWarning($"[HS] ProximityAlert：发包失败 — {ex.Message}");
            }
        }

        // ── 跨局清理 ──
        [HarmonyPatch(typeof(GameRoom), "StartSurvive")]
        internal static class StartHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                ResetAll();
            }
        }

        [HarmonyPatch(typeof(GameRoom), "StartLobby")]
        internal static class LobbyHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                ResetAll();
            }
        }
    }
}
