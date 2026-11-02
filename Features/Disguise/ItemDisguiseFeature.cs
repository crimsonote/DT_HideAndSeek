using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using Protocol;
using Server.Game;
using HideAndSeek.Core;
using HideAndSeek.Features.Rule;
using GamePlayer = Server.Game.Player;
using GameItem = Server.Game.Item;
using GameDeviceManager = Server.Game.DeviceManager;

namespace HideAndSeek.Features.Disguise
{
    /// <summary>
    /// 物品伪装（实验）。
    ///
    /// 目标行为：
    ///   ① 白方从地面捡起物品后，**原地静止 N 秒**（默认 3）⇒ 伪装成该物品；
    ///   ② 手持物**不掉**；自己客户端仍按正常状态显示、可以移动；
    ///   ③ 其他玩家收到的是「隐藏」：看不到人，只看到一个 `ItemHolder` 假物品；
    ///   ④ 假物品跟随玩家位置（纯服务端通过 remove/spawn 跳步跟随）；
    ///   ⑤ 黑方/其他玩家靠近按 E ⇒ 假物品消失、玩家现形；
    ///   ⑥ 移动**不解除**（本版口径）；玩家可继续移动，假物品跟随；
    ///   ⑦ 伪装期间禁止捡别的物品、用物品、丢物品、用技能、操作设备。
    ///
    /// 关键实现：
    ///   · 服务端 `State = Hide` 用于目标判定（刀/DT 选不中）与观察者 despawn；
    ///   · 单独给**本人**发 `S_MODIFY_PLAYER(Idle)`，让本人客户端以为自己是正常态，
    ///     这样客户端会真实移动并发送带新坐标的 `C_MOVE`（真 Hide 时客户端速度被归零）；
    ///   · `GameRoom.HandleMove` 的 Prefix 在 Hide 状态下自行处理移动，并同步假物品；
    ///   · `Player.ModifyPlayer` 忽略伪装者自己的状态变更，避免原版「当前 Hide 拒绝离开」
    ///     把 Hide 回发给本人，破坏客户端本地 Idle；
    ///   · 假物品只是 `DeviceInfo`（`EDeviceType.ItemHolder`），不加入 `ItemManager.ItemHolders`，
    ///     因此正常拾取不会真的拿走它；E 请求由 `AcquireItem` Prefix 拦截。
    /// </summary>
    [PatchFeature(
        section: "ItemDisguise",
        description: "物品伪装：生者捡起物品后原地静止 N 秒，伪装成该物品；TeamMode 控制白/黑方；手持物不掉，自己可移动，其他人按 E 翻出。实验功能，默认关闭，可热切换。",
        defaultEnabled: false,
        side: FeatureSide.Host,
        AlwaysMounted = true)]
    internal static class ItemDisguiseFeature
    {
        // AlwaysMounted 模式：PatchLoader 注入段级 Enabled，Active 每帧读它，
        // 因此 [ItemDisguise].Enabled 可以在局内热切换，不需要重启。
        internal static ConfigEntry<bool> SectionEnabled;

        // ══ 配置 ══════════════════════════════════════════════════════

        [ConfigField(3,
            "持有物品并原地静止多少秒才会伪装（不是“捡起后”才开始计时，而是任意时刻持有物品并静止都算）。",
            Min = 1f, Max = 10f)]
        public static ConfigEntry<int> StandSeconds;

        [ConfigField("All",
            "启用范围（段开关 Enabled 仍是总开关）：\n" +
            "All = 经典局与非经典局都启用\n" +
            "ClassicOnly = 只在经典/传统模式局启用（非经典局关闭）\n" +
            "NonClassicOnly = 只在非经典局启用（经典局关闭）")]
        public static ConfigEntry<string> EnableRounds;

        [ConfigField(450f,
            "黑方/其他玩家按 E 翻出伪装的最大距离。",
            Min = 100f, Max = 1000f)]
        public static ConfigEntry<float> RevealDistance;

        [ConfigField(0.3f,
            "假物品跟随玩家的刷新间隔（秒）。纯服务端只能 remove/spawn，越小越跟手但越闪。",
            Min = 0.1f, Max = 2f)]
        public static ConfigEntry<float> FollowInterval;

        [ConfigField(48f,
            "假物品跟随的位移阈值（像素）：超过这个距离会立刻同步一次。",
            Min = 8f, Max = 256f)]
        public static ConfigEntry<float> FollowDistance;

        [ConfigField(1.8f,
            "伪装期间给自己刷虚影的间隔（秒）。0 表示不刷。",
            Min = 0.5f, Max = 5f)]
        public static ConfigEntry<float> GhostInterval;

        [ConfigField(5f,
            "解除伪装后的重伪装冷却（秒），防止刚被翻出又立刻蹲下。",
            Min = 0f, Max = 30f)]
        public static ConfigEntry<float> ReDisguiseCooldown;

        [ConfigField(true,
            "是否允许黑方以外的人（包括伪装者自己）按 E 翻出。")]
        public static ConfigEntry<bool> AllowOthersReveal;

        [ConfigField("WhiteOnly",
            "伪装阵营（三选一，大小写不敏感）：\n"
            + "WhiteOnly = 只允许白方；\n"
            + "Both      = 黑白双方都可；\n"
            + "BlackOnly = 只允许黑/暗方。\n"
            + "旧配置 AllowBlackDisguise/OnlyBlackDisguise 会由迁移自动折算。")]
        public static ConfigEntry<string> TeamMode;

        [ConfigField(false,
            "翻出伪装时把被伪装者手里的真实物品交给翻出者（正常拾取）；"
            + "关闭则只让伪装者现形，物品仍留在其手上。黑方/允许翻出的人均可触发。")]
        public static ConfigEntry<bool> PickUpOnReveal;

        [ConfigField(false,
            "移动后解除伪装。默认关闭：移动时假物品跟随、不解除；打开后位置变化超过阈值才现形。")]
        public static ConfigEntry<bool> RevealOnMove;

        [ConfigField(64f,
            "大位移兜底阈值（像素）：即使 IsMove=false，位置突变超过这个值也解除（防传送/外力）；"
            + "静止 C_MOVE 的小抖动远小于它。",
            Min = 8f, Max = 256f)]
        public static ConfigEntry<float> MoveRevealDistance;

        [ConfigField(0.3f,
            "伪装完成后忽略移动包的宽限（秒）：防止客户端位置校正/首包立即解除伪装。",
            Min = 0f, Max = 2f)]
        public static ConfigEntry<float> MoveRevealGrace;

        [ConfigField(0.3f,
            "伪装状态的额外速度乘区（0.3 = 最终速度 ×0.3）。0.1~1.0，1.0 表示不限制；"
            + "与 Slow/Exhausted、黑方速度升级等乘区叠加；解除伪装/死亡/回大厅时恢复。",
            Min = 0.1f, Max = 1f)]
        public static ConfigEntry<float> MaxMoveSpeedFactor;

        // ══ 状态 ══════════════════════════════════════════════════════

        private const int FakeIdBase = -1000000;
        private const float PositionEpsilon = 0.25f;

        private sealed class DisguiseState
        {
            public GamePlayer Player;
            public int PlayerId;
            public int FakeId;
            public int ItemDataId;
            public int MissionType;
            public DeviceInfo FakeInfo;
            public bool HasFake;
            public PosInfo LastPos;
            /// <summary>最近一个“尸体偏移 ±100 后仍在地图内、且 Area 存在”的位置。</summary>
            public PosInfo SafePos;
            public float StableSince;
            public float NextFollow;
            public float NextGhost;
            public float MoveCheckAfter;
            public bool PrevKeepItemOnHide;
            public float PrevSpeed;
        }

        private static readonly Dictionary<int, DisguiseState> ByPlayer =
            new Dictionary<int, DisguiseState>();

        private static readonly Dictionary<int, DisguiseState> ByFakeId =
            new Dictionary<int, DisguiseState>();

        /// <summary>
        /// 已进入「空壳旁观」转换流程、但还没有 HasFake 的玩家。
        /// 这些人的 ConvertToDummy() 会触发 OnDamagedEvent → DropItem；
        /// 必须在 DropItemHook 里拦住，否则 Arming 的手持物被丢掉，
        /// StartDisguise 会在空壳上直接 RemoveState。
        /// </summary>
        private static readonly HashSet<int> ShellArmingIds = new HashSet<int>();

        /// <summary>
        /// 传统模式「空壳旁观」把原 Player 继承成 dummy 空壳前的准备：
        ///   · 已完成的伪装保留：假物品/KeepItemOnHide/State=Hide 全部留给原空壳；
        ///   · 未完成的 Arming 也保留：切阶段前刚开始蹲的白方继续计时，完成后假物品挂到 dummy；
        ///   · 只给 Arming 打一个“转换期间别掉手持物”的标记。
        /// </summary>
        internal static void PrepareForShell(GamePlayer player)
        {
            if (player?.PublicInfo == null)
                return;

            int pid = player.PublicInfo.PlayerId;
            if (!ByPlayer.TryGetValue(pid, out DisguiseState st))
                return;

            if (st.HasFake)
                return;

            ShellArmingIds.Add(pid);
        }

        private static readonly Dictionary<int, float> CooldownUntil =
            new Dictionary<int, float>();

        private static bool Active =>
            !ModeRuntime.Bypass
            && (SectionEnabled?.Value ?? false)
            && GameRoom.Instance != null
            && GameRoom.Instance.State == EGameState.Survive;

        /// <summary>
        /// 本局是否允许物品伪装。
        /// 经典局判定复用 TraditionalModeFeature.ActiveThisRound（开局锁存）。
        /// </summary>
        private static bool EnabledThisRound
        {
            get
            {
                if (!Active)
                    return false;

                string mode = EnableRounds?.Value?.Trim();
                bool classic = TraditionalModeFeature.ActiveThisRound;
                if (string.Equals(mode, "ClassicOnly", global::System.StringComparison.OrdinalIgnoreCase))
                    return classic;
                if (string.Equals(mode, "NonClassicOnly", global::System.StringComparison.OrdinalIgnoreCase))
                    return !classic;
                return true;
            }
        }

        // ══ 生命周期 ══════════════════════════════════════════════════

        /// <summary>地面物品进背包后开始计时。只处理白方、存活、非 Hide/Sit。</summary>
        private static void BeginArming(GamePlayer player)
        {
            if (!EnabledThisRound || player == null || player.PublicInfo == null)
                return;
            if (!player.IsAlive || player.IsSpectator || player.IsDummy)
                return;
            if (!CanDisguiseByTeam(player))
                return;

            // 传统模式第二段会 Stop 冻结全体白方。冻结开始后不再“新开”Arming；
            // 但冻结前已经在 Arming 的白方会继续计时并完成伪装（Tick/StartDisguise 不拦）。
            if (TraditionalModeFeature.IsFrozenPhase && !IsBlack(player))
                return;

            if (player.State == EPlayerState.Hide || player.State == EPlayerState.Sit)
                return;
            if (player.Hand == null)
                return;

            int pid = player.PublicInfo.PlayerId;
            if (CooldownUntil.TryGetValue(pid, out float until) && UnityEngine.Time.time < until)
                return;

            int dataId = player.Hand.Info.DataId;
            if (Managers.Data?.ItemDic == null || !Managers.Data.ItemDic.ContainsKey(dataId))
                return;

            if (!ByPlayer.TryGetValue(pid, out DisguiseState st))
            {
                st = new DisguiseState { PlayerId = pid };
                ByPlayer[pid] = st;
            }

            // 已经伪装的人不会再进入 Arming（AcquireItem 的 Prefix 会拦掉别的拾取）。
            if (st.HasFake)
                return;

            st.Player = player;
            st.ItemDataId = dataId;
            st.MissionType = player.Hand.IsMissionItem ? player.Hand.MissionType : 0;
            st.LastPos = player.PublicInfo.Pos.Clone();
            st.StableSince = UnityEngine.Time.time;
            Plugin.Log.LogInfo(
                $"[HS] ItemDisguise：#{pid} 持有物品 data={dataId}，开始 {StandSeconds.Value} 秒静止计时。");
        }

        /// <summary>静止足够久 ⇒ 进入伪装。</summary>
        private static void StartDisguise(DisguiseState st)
        {
            GamePlayer player = st.Player;
            if (player == null || !player.IsAlive || player.Hand == null)
            {
                RemoveState(st);
                return;
            }
            if (!CanDisguiseByTeam(player))
            {
                RemoveState(st);
                return;
            }
            st.ItemDataId = player.Hand.Info.DataId;
            st.MissionType = player.Hand.IsMissionItem ? player.Hand.MissionType : 0;
            if (player.State != EPlayerState.Idle && player.State != EPlayerState.Run)
            {
                RemoveState(st);
                return;
            }
            // 冻结开始时仍在 Arming 的白方允许完成伪装（房主 2026-10-26 口径）。
            // 只有“冻结后新开 Arming”由 BeginArming 拦。
            if (Managers.Data?.ItemDic == null || !Managers.Data.ItemDic.ContainsKey(st.ItemDataId))
            {
                RemoveState(st);
                return;
            }

            PosInfo safePos = CorpseSafeClamp(player.PublicInfo.Pos);
            if (safePos == null || !IsCorpseSafePosition(safePos))
            {
                Plugin.Log.LogWarning(
                    $"[HS] ItemDisguise：#{st.PlayerId} 当前位置无法安全创建尸体，取消本次伪装。");
                RemoveState(st);
                return;
            }
            st.SafePos = safePos;

            st.PrevKeepItemOnHide = player.KeepItemOnHide;
            st.PrevSpeed = player.PrivateInfo?.Speed ?? 0f;
            st.FakeId = FakeIdBase - st.PlayerId;
            st.HasFake = true;
            ShellArmingIds.Remove(st.PlayerId);

            // 服务端逻辑状态：Hide。StartState(Hide) 会锁技能、从观察者列表移除；
            // KeepItemOnHide 必须提前置 true，否则手持物会被 DropItem。
            player.KeepItemOnHide = true;
            player.State = EPlayerState.Hide;

            // 骗本人客户端：让它以为自己是 Idle，这样它会真实移动并发送 C_MOVE。
            SendLocalNormal(player);
            ApplyDisguiseSpeed(st);
            TraditionalModeFeature.SyncVisualShell(player, "disguise");

            CreateFakeDevice(st);
            ByFakeId[st.FakeId] = st;
            st.NextFollow = UnityEngine.Time.time + 0.1f;
            st.NextGhost = UnityEngine.Time.time;
            st.MoveCheckAfter = UnityEngine.Time.time + MoveRevealGrace.Value;

            Plugin.Log.LogInfo(
                $"[HS] ItemDisguise：#{st.PlayerId} 伪装成物品 data={st.ItemDataId}，假 DeviceId={st.FakeId}。");
        }

        /// <summary>创建假 ItemHolder。只加 DeviceInfo，不加入 ItemManager.ItemHolders。</summary>
        private static void CreateFakeDevice(DisguiseState st)
        {
            GamePlayer player = st.Player;
            if (player == null)
                return;

            var info = new DeviceInfo
            {
                Type = EDeviceType.ItemHolder,
                DeviceId = st.FakeId,
                Pos = player.PublicInfo.Pos.Clone(),
                MissionType = st.MissionType,
                IsInfected = st.MissionType > 0 && player.Hand != null && player.Hand.IsInfected
            };
            info.StateList.Add(st.ItemDataId);
            st.FakeInfo = info;

            Area area = AreaManager.Instance?.GetArea(info.Pos);
            area?.Info.DeviceInfos.Add(info);
            GameRoom.Instance.Broadcast(new S_SPAWN_DEVICE { Device = info });
        }

        /// <summary>移除假物品（如果有）。</summary>
        private static void RemoveFake(DisguiseState st)
        {
            if (st == null || !st.HasFake || st.FakeInfo == null)
                return;

            st.HasFake = false;
            DeviceInfo info = st.FakeInfo;
            st.FakeInfo = null;
            ByFakeId.Remove(st.FakeId);

            Area area = AreaManager.Instance?.GetArea(info.Pos);
            area?.Info.DeviceInfos.Remove(info);
            if (GameRoom.Instance != null)
                GameRoom.Instance.Broadcast(new S_REMOVE_DEVICE { DeviceId = info.DeviceId });
        }

        /// <summary>同步假物品位置。纯服务端只能 remove + spawn，按间隔/距离节流。</summary>
        private static void SyncFake(DisguiseState st, bool force)
        {
            if (st == null || !st.HasFake || st.FakeInfo == null || st.Player == null)
                return;

            PosInfo playerPos = st.Player.PublicInfo.Pos;
            float dx = st.FakeInfo.Pos.X - playerPos.X;
            float dy = st.FakeInfo.Pos.Y - playerPos.Y;
            float threshold = FollowDistance.Value;
            bool farEnough = dx * dx + dy * dy >= threshold * threshold;
            if (!force && !farEnough && UnityEngine.Time.time < st.NextFollow)
                return;

            Area oldArea = AreaManager.Instance?.GetArea(st.FakeInfo.Pos);
            oldArea?.Info.DeviceInfos.Remove(st.FakeInfo);
            GameRoom.Instance.Broadcast(new S_REMOVE_DEVICE { DeviceId = st.FakeId });

            st.FakeInfo.Pos = playerPos.Clone();
            Area newArea = AreaManager.Instance?.GetArea(st.FakeInfo.Pos);
            newArea?.Info.DeviceInfos.Add(st.FakeInfo);
            GameRoom.Instance.Broadcast(new S_SPAWN_DEVICE { Device = st.FakeInfo });

            st.NextFollow = UnityEngine.Time.time + FollowInterval.Value;
        }

        /// <summary>解除伪装：移除假物品、恢复服务端 Idle、保持手持物、重新 spawn。</summary>
        private static void Reveal(DisguiseState st, string reason)
        {
            if (st == null)
                return;

            int pid = st.PlayerId;
            ByPlayer.Remove(pid);
            ShellArmingIds.Remove(pid);
            RemoveFake(st);

            GamePlayer player = st.Player;
            if (player != null)
            {
                // 翻出后先落到“尸体偏移也安全”的位置，避免随后刀杀时
                // Corpse.CheckDownDirection 越界/Area=null 中断 OnDead。
                if (player.IsAlive && st.SafePos != null
                    && IsCorpseSafePosition(st.SafePos))
                {
                    player.PublicInfo.Pos = st.SafePos;
                }

                // 服务端状态必须恢复，即使空壳的 Session 已置空（黑方 E 翻出时）。
                // 只有 Move（需要真实 session 发包）受 session 限制。
                if (player.IsAlive && player.State == EPlayerState.Hide)
                    player.State = EPlayerState.Idle;

                player.KeepItemOnHide = st.PrevKeepItemOnHide;
                RestoreSpeed(st);

                if (player.IsAlive && player.Session != null)
                    player.Move(player.PublicInfo.Pos);

                TraditionalModeFeature.SyncVisualShell(player, "reveal");
            }

            CooldownUntil[pid] = UnityEngine.Time.time + ReDisguiseCooldown.Value;

            Plugin.Log.LogInfo(
                $"[HS] ItemDisguise：#{pid} 解除伪装（{reason}）。");
        }

        /// <summary>只清理状态，不恢复玩家逻辑状态（用于死亡/离开）。</summary>
        private static void RemoveState(DisguiseState st)
        {
            if (st == null)
                return;

            ByPlayer.Remove(st.PlayerId);
            ShellArmingIds.Remove(st.PlayerId);
            RemoveFake(st);
            if (st.Player != null)
            {
                st.Player.KeepItemOnHide = st.PrevKeepItemOnHide;
                RestoreSpeed(st);
                TraditionalModeFeature.SyncVisualShell(st.Player, "remove-state");
            }
        }

        private static void ClearAll()
        {
            ShellArmingIds.Clear();
            if (ByPlayer.Count == 0)
                return;

            foreach (DisguiseState st in ByPlayer.Values.ToList())
            {
                RemoveFake(st);
                GamePlayer player = st.Player;
                if (player != null)
                {
                    if (player.IsAlive && player.State == EPlayerState.Hide)
                        player.State = EPlayerState.Idle;
                    player.KeepItemOnHide = st.PrevKeepItemOnHide;
                }
                RestoreSpeed(st);
            }

            ByPlayer.Clear();
            ByFakeId.Clear();
            CooldownUntil.Clear();
        }

        private static void SendLocalNormal(GamePlayer player)
        {
            player.Session.Send(new S_MODIFY_PLAYER
            {
                PlayerId = player.PublicInfo.PlayerId,
                Type = EModifyPlayerEvent.ChangePlayerState,
                Value = (int)EPlayerState.Idle
            });
        }

        /// <summary>
        /// 伪装期间降速：不要在这里直接乘一次。
        /// 真正的乘区挂在 <see cref="BuffComponent.RefreshSpeed"/> 的 Postfix，
        /// 这样黑方 /cre s、Slow/Exhausted 等任何重算都会重新经过伪装乘区。
        /// </summary>
        private static void ApplyDisguiseSpeed(DisguiseState st)
        {
            if (st?.Player == null)
                return;
            st.Player.BuffComponent?.RefreshSpeed();
        }

        /// <summary>解除伪装/死亡/回大厅时恢复：优先按当前 Buff/升级重新计算，避免旧值吃掉中途升级。</summary>
        private static void RestoreSpeed(DisguiseState st)
        {
            if (st?.Player == null)
                return;

            if (st.Player.IsAlive && st.Player.State != EPlayerState.Hide)
                st.Player.BuffComponent?.RefreshSpeed();
            else if (st.PrevSpeed > 0f)
                SetSpeed(st.Player, st.PrevSpeed);
        }

        /// <summary>
        /// 伪装限速是**额外乘区**：排在所有速度 Postfix 之后，
        /// 对最终速度再乘 <see cref="MaxMoveSpeedFactor"/>。
        /// Slow/Exhausted 已经在 SpeedDelta 里；黑方升级由 SpeedBoost 的 Postfix 先乘。
        /// </summary>
        [HarmonyPatch(typeof(BuffComponent), nameof(BuffComponent.RefreshSpeed))]
        internal static class RefreshSpeedHook
        {
            [HarmonyPriority(Priority.Last)]
            [HarmonyPostfix]
            private static void Postfix(BuffComponent __instance)
            {
                if (!Active)
                    return;

                var player = __instance?.Owner;
                if (!IsDisguised(player))
                    return;

                float factor = MaxMoveSpeedFactor?.Value ?? 1f;
                if (factor >= 0.999f)
                    return;

                SetSpeed(player, player.PrivateInfo.Speed * factor);
            }
        }

        private static void SetSpeed(GamePlayer player, float speed)
        {
            if (player?.PublicInfo == null || player.PrivateInfo == null)
                return;
            player.PrivateInfo.Speed = speed;
            if (player.Session != null && player.IsAlive)
            {
                player.Session.Send(new S_MODIFY_MY_PLAYER
                {
                    Type = EModifyMyPlayerEvent.ChangeSpeed,
                    Value = speed
                });
            }
        }

        /// <summary>自嗨虚影：只发给本人，客户端会把它挂到 MyPlayer 身上。</summary>
        private static void PulseGhost(DisguiseState st)
        {
            GamePlayer player = st.Player;
            if (player?.Session == null)
                return;

            player.Session.Send(new S_PLAY_EFFECT
            {
                Type = EEffectType.ShadowPartnetVfx,
                DeviceId = player.PublicInfo.PlayerId,
                Pos = player.PublicInfo.Pos.Clone()
            });
            st.NextGhost = UnityEngine.Time.time + GhostInterval.Value;
        }

        private const float CorpseSafeMargin = 100f;

        /// <summary>
        /// 尸体位置会以死亡点为中心再偏移 ±100（Corpse.CheckDownDirection / Construct），
        /// 因此伪装移动必须保证“偏移后的点”仍在地图数组内且能取到 Area；
        /// 否则 CreateCorpse 会抛异常，OnDead 会在 S_DEAD 之后中断。
        /// </summary>
        private static bool IsCorpseSafePosition(PosInfo pos)
        {
            if (pos == null || Managers.Data?.MapData == null || AreaManager.Instance == null)
                return false;

            var map = Managers.Data.MapData;
            float minX = map.MapOffset.X * 224f + CorpseSafeMargin;
            float maxX = (map.MapOffset.X + map.MapSize.X) * 224f - CorpseSafeMargin;
            float minY = map.MapOffset.Y * 224f + CorpseSafeMargin;
            float maxY = (map.MapOffset.Y + map.MapSize.Y) * 224f - CorpseSafeMargin;
            if (pos.X < minX || pos.X > maxX || pos.Y < minY || pos.Y > maxY)
                return false;

            return AreaManager.Instance.ValidPosition(pos)
                && AreaManager.Instance.GetArea(pos) != null;
        }

        private static PosInfo CorpseSafeClamp(PosInfo pos)
        {
            if (pos == null || Managers.Data?.MapData == null)
                return null;

            var map = Managers.Data.MapData;
            float minX = map.MapOffset.X * 224f + CorpseSafeMargin;
            float maxX = (map.MapOffset.X + map.MapSize.X) * 224f - CorpseSafeMargin;
            float minY = map.MapOffset.Y * 224f + CorpseSafeMargin;
            float maxY = (map.MapOffset.Y + map.MapSize.Y) * 224f - CorpseSafeMargin;
            return new PosInfo
            {
                X = UnityEngine.Mathf.Clamp(pos.X, minX, maxX),
                Y = UnityEngine.Mathf.Clamp(pos.Y, minY, maxY)
            };
        }

        private static bool IsBlack(GamePlayer player)
        {
            return player != null
                && (player.Color == EPlayerColor.Black || player.Color == EPlayerColor.Dark);
        }

        /// <summary>
        /// 伪装阵营口径（TeamMode 三态）：
        /// - WhiteOnly：只允许白方（非黑/暗）；
        /// - Both：双方都可；
        /// - BlackOnly：只允许黑/暗方。
        /// 未识别值按 WhiteOnly 处理，避免旧 .cfg 手改成拼写错误时放开黑方。
        /// </summary>
        private static bool CanDisguiseByTeam(GamePlayer player)
        {
            bool black = IsBlack(player);
            string mode = (TeamMode?.Value ?? "WhiteOnly").Trim();
            if (string.Equals(mode, "Both", global::System.StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(mode, "BlackOnly", global::System.StringComparison.OrdinalIgnoreCase))
                return black;
            return !black;
        }

        /// <summary>只判断“已经伪装”；Arming 阶段不锁用物品/技能/设备。</summary>
        private static bool IsDisguised(GamePlayer player)
        {
            return player != null
                && player.PublicInfo != null
                && ByPlayer.TryGetValue(player.PublicInfo.PlayerId, out DisguiseState st)
                && st.HasFake;
        }

        private static float DistanceSquared(GamePlayer player, PosInfo pos)
        {
            float dx = player.PublicInfo.Pos.X - pos.X;
            float dy = player.PublicInfo.Pos.Y - pos.Y;
            return dx * dx + dy * dy;
        }

        /// <summary>
        /// 翻出伪装，并在 PickUpOnReveal 开启时把被伪装者手里的真实物品交给翻出者。
        /// 顺序必须是先 Reveal（恢复 Idle、移除假物品），再 DropItem → AcquireItem，
        /// 否则原版 DropItem 会被 Hide/KeepItemOnHide 的状态干扰。
        /// </summary>
        private static void RevealAndMaybePickUp(DisguiseState st, GamePlayer actor)
        {
            bool transfer = PickUpOnReveal.Value
                && actor?.PublicInfo != null
                && actor.PublicInfo.PlayerId != st.PlayerId;
            GameItem held = transfer ? st.Player?.Hand : null;
            int objectId = held?.Info?.ObjectId ?? 0;
            int actorId = actor?.PublicInfo?.PlayerId ?? 0;

            Reveal(st, "interact");

            if (!transfer || held == null || objectId == 0)
                return;

            try
            {
                // 走原版 DropItem：会生成真实 ItemHolder、写入 MissionType/IsInfected，
                // 然后 AcquireItem 才能按 ObjectId 正常捡起（而不是只翻出人）。
                if (st.Player != null)
                    ItemManager.Instance.DropItem(st.Player);

                if (ItemManager.Instance.ItemHolders.Any(x => x.DeviceId == objectId))
                {
                    ItemManager.Instance.AcquireItem(actor, objectId);
                    Plugin.Log.LogInfo(
                        $"[HS] ItemDisguise：#{actorId} 翻出并拾取 #{st.PlayerId} 的物品 object={objectId}。");
                }
                else
                {
                    Plugin.Log.LogWarning(
                        $"[HS] ItemDisguise：#{actorId} 翻出 #{st.PlayerId} 后未找到真实 ItemHolder object={objectId}。");
                }
            }
            catch (global::System.Exception ex)
            {
                Plugin.Log.LogWarning(
                    $"[HS] ItemDisguise：翻出后拾取失败 — {(ex.InnerException ?? ex).Message}");
            }
        }

        // ══ 补丁 ══════════════════════════════════════════════════════

        /// <summary>拾取后开始计时；伪装者捡别的物品直接拒绝；假物品 E 由 Prefix 翻出。</summary>
        [HarmonyPatch(typeof(ItemManager), nameof(ItemManager.AcquireItem))]
        internal static class AcquireHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GamePlayer player, int itemId)
            {
                if (player == null)
                    return true;
                if (!EnabledThisRound)
                    return true;

                if (ByFakeId.TryGetValue(itemId, out DisguiseState st))
                {
                    if (st.HasFake && st.FakeInfo != null
                        && DistanceSquared(player, st.FakeInfo.Pos)
                        <= RevealDistance.Value * RevealDistance.Value)
                    {
                        bool allowed = IsBlack(player)
                            || player.PublicInfo.PlayerId == st.PlayerId
                            || AllowOthersReveal.Value;
                        if (allowed)
                        {
                            RevealAndMaybePickUp(st, player);
                            return false;
                        }
                    }
                    return false;
                }

                if (IsDisguised(player))
                {
                    // 真实地面物品：先解除伪装，再让原版正常拾取。
                    // 不能继续 return false —— 客户端会先预测拾取，服务端拒绝后无法回滚。
                    if (ByPlayer.TryGetValue(player.PublicInfo.PlayerId, out DisguiseState acqSt))
                        Reveal(acqSt, "acquire");
                    return true;
                }

                return true;
            }
        }

        /// <summary>伪装者不能使用/丢弃手持物，避免假物品图标和真实手部脱节。</summary>
        [HarmonyPatch(typeof(GamePlayer), nameof(GamePlayer.UseItem), new[] { typeof(GameItem), typeof(int) })]
        internal static class UseItemHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GamePlayer __instance)
            {
                return __instance == null
                    || !IsDisguised(__instance);
            }
        }

        [HarmonyPatch(typeof(ItemManager), nameof(ItemManager.DropItem))]
        internal static class DropItemHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GamePlayer player)
            {
                if (player?.PublicInfo == null)
                    return true;
                if (IsDisguised(player))
                {
                    // 伪装是“持有物品并静止”换来的；丢弃手持物必须真正结束伪装，
                    // 否则客户端已经本地丢掉、服务端还保留 Hand/伪装 ⇒ 状态不同步。
                    if (ByPlayer.TryGetValue(player.PublicInfo.PlayerId, out DisguiseState dropSt))
                        Reveal(dropSt, "drop");
                    return true;   // 解除后让原版真正把 Hand 丢到地上
                }

                return !ShellArmingIds.Contains(player.PublicInfo.PlayerId);
            }
        }

        /// <summary>伪装者不能操作设备。</summary>
        [HarmonyPatch(typeof(GameDeviceManager), nameof(GameDeviceManager.Interact))]
        internal static class DeviceInteractHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GamePlayer player)
            {
                return player == null
                    || !IsDisguised(player);
            }
        }

        [HarmonyPatch(typeof(GameDeviceManager), nameof(GameDeviceManager.HandleEvent))]
        internal static class DeviceEventHook
        {
            // 与 DT_Tools 的 Fusebox 同点 Prefix：伪装者必须先被本模块挡下，
            // 否则上游先处理设备事件时可能已经触发交互。显式钉住，不依赖挂载顺序。
            [HarmonyPriority(Priority.First)]
            [HarmonyPrefix]
            private static bool Prefix(GamePlayer player)
            {
                return player == null
                    || !IsDisguised(player);
            }
        }

        /// <summary>伪装者不能使用主动技能。</summary>
        [HarmonyPatch(typeof(GameRoom), nameof(GameRoom.UseSkill))]
        internal static class UseSkillHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GamePlayer player)
            {
                return player == null
                    || !IsDisguised(player);
            }
        }

        /// <summary>忽略本人客户端的状态切换，避免原版把 Hide 回发、破坏本地 Idle。</summary>
        [HarmonyPatch(typeof(GamePlayer), nameof(GamePlayer.ModifyPlayer))]
        internal static class ModifyPlayerHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GamePlayer __instance, C_MODIFY_PLAYER pkt)
            {
                if (__instance == null || pkt == null)
                    return true;
                if (pkt.Type != EModifyPlayerEvent.ChangePlayerState)
                    return true;
                return !IsDisguised(__instance);
            }
        }

        /// <summary>伪装者可以移动；服务端自行更新位置并同步假物品，不解除伪装。</summary>
        [HarmonyPatch(typeof(GameRoom), nameof(GameRoom.HandleMove))]
        internal static class MoveHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GamePlayer player, C_MOVE pkt)
            {
                if (!EnabledThisRound || player == null || pkt == null)
                    return true;
                if (!ByPlayer.TryGetValue(player.PublicInfo.PlayerId, out DisguiseState st))
                    return true;
                if (!st.HasFake || !player.IsAlive || player.State != EPlayerState.Hide)
                    return true;
                if (!IsCorpseSafePosition(pkt.Pos))
                    return false;

                float dx = player.PublicInfo.Pos.X - pkt.Pos.X;
                float dy = player.PublicInfo.Pos.Y - pkt.Pos.Y;
                float dist2 = dx * dx + dy * dy;

                // 不能用 PosInfo 的精确 !=：静止客户端每 0.1s 也会发 C_MOVE，
                // 浮点位置/插值小抖动会被误判成“移动”，导致刚伪装就立即解除。
                // 只有“确实在移动”（IsMove=true 且位置有变化）或位移超过阈值才解除。
                bool moving = pkt.IsMove && dist2 > PositionEpsilon * PositionEpsilon;
                bool displaced = dist2 >= MoveRevealDistance.Value * MoveRevealDistance.Value;
                bool shouldReveal = UnityEngine.Time.time >= st.MoveCheckAfter
                    && (moving || displaced);

                if (RevealOnMove.Value && shouldReveal)
                {
                    Plugin.Log.LogInfo(
                        $"[HS] ItemDisguise：#{player.PublicInfo.PlayerId} 移动解除判定 "
                        + $"isMove={pkt.IsMove} dist2={dist2:F2}");
                    Reveal(st, "move");
                    // Reveal 会把位置落回 SafePos；这一包也必须用安全位置，
                    // 否则原版 HandleMove 会把人又送回尸体偏移越界的边缘。
                    if (st.SafePos != null)
                        pkt.Pos = st.SafePos;
                    // 让原版 HandleMove 继续用 Idle 状态处理这一包移动。
                    return true;
                }

                if (player.MoveLock)
                    return false;

                if (dist2 > PositionEpsilon * PositionEpsilon)
                {
                    player.DirectionAngle = Util.GetZRotation(
                        pkt.Pos.X - player.PublicInfo.Pos.X,
                        pkt.Pos.Y - player.PublicInfo.Pos.Y);
                }
                player.PublicInfo.LookLeft = pkt.LookLeft;
                player.Velocity = pkt.Velocity;
                player.IsMove = pkt.IsMove;
                player.Move(pkt.Pos);
                st.SafePos = pkt.Pos.Clone();
                SyncFake(st, false);
                return false;
            }
        }

        /// <summary>每秒检查静止计时、假物品跟随、虚影刷新。</summary>
        [HarmonyPatch(typeof(GameRoom), "SurvivalTick")]
        internal static class TickHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                if (!EnabledThisRound)
                {
                    ClearAll();
                    return;
                }

                // 获得条件不是“刚捡起”，而是“持有物品并静止”。所以每 tick 扫一遍
                // 场上还没有进入状态机的玩家；已在 Arming/Disguised 的不会重复初始化。
                if (GameRoom.Instance?.Players != null)
                {
                    foreach (GamePlayer player in GameRoom.Instance.Players.ToList())
                    {
                        if (player?.PublicInfo == null)
                            continue;
                        if (!ByPlayer.ContainsKey(player.PublicInfo.PlayerId))
                            BeginArming(player);
                    }
                }

                foreach (DisguiseState st in ByPlayer.Values.ToList())
                {
                    GamePlayer player = st.Player;
                    if (player == null || player.Session == null || !player.IsAlive || player.IsSpectator)
                    {
                        RemoveState(st);
                        continue;
                    }

                    if (st.HasFake)
                    {
                        if (player.State != EPlayerState.Hide)
                        {
                            RemoveState(st);
                            continue;
                        }
                        SyncFake(st, false);
                        if (GhostInterval.Value > 0f && UnityEngine.Time.time >= st.NextGhost)
                            PulseGhost(st);
                        continue;
                    }

                    // 冻结期间不取消已经开始的 Arming：让它继续计时并完成伪装。
                    // 暂停/取消只由下面的状态/手持物检查决定。
                    if (player.State == EPlayerState.Hide || player.State == EPlayerState.Sit)
                    {
                        RemoveState(st);
                        continue;
                    }

                    // 捡起物品时可能短暂处于 Interact/Attack 等状态；先等回到
                    // Idle/Run 再开始/继续 3 秒计时，别因为拾取动作直接丢掉 Arming。
                    if (player.State != EPlayerState.Idle && player.State != EPlayerState.Run)
                    {
                        st.LastPos = player.PublicInfo.Pos.Clone();
                        st.StableSince = UnityEngine.Time.time;
                        continue;
                    }

                    if (player.Hand == null || player.Hand.Info.DataId != st.ItemDataId)
                    {
                        RemoveState(st);
                        continue;
                    }

                    PosInfo pos = player.PublicInfo.Pos;
                    if (st.LastPos == null
                        || UnityEngine.Mathf.Abs(pos.X - st.LastPos.X) > PositionEpsilon
                        || UnityEngine.Mathf.Abs(pos.Y - st.LastPos.Y) > PositionEpsilon)
                    {
                        st.LastPos = pos.Clone();
                        st.StableSince = UnityEngine.Time.time;
                    }
                    else if (UnityEngine.Time.time - st.StableSince >= StandSeconds.Value)
                    {
                        StartDisguise(st);
                    }
                }
            }
        }

        /// <summary>死亡时清掉假物品，避免客户端残留。</summary>
        [HarmonyPatch(typeof(GamePlayer), "OnDead")]
        internal static class DeadHook
        {
            [HarmonyPostfix]
            private static void Postfix(GamePlayer __instance)
            {
                if (__instance == null)
                    return;
                if (ByPlayer.TryGetValue(__instance.PublicInfo.PlayerId, out DisguiseState st))
                    RemoveState(st);
            }
        }

        [HarmonyPatch(typeof(GameRoom), "StartLobby")]
        internal static class LobbyHook
        {
            [HarmonyPostfix]
            private static void Postfix() => ClearAll();
        }

        [HarmonyPatch(typeof(GameRoom), nameof(GameRoom.ChangeGameState), new[] { typeof(EGameState) })]
        internal static class StateHook
        {
            [HarmonyPostfix]
            private static void Postfix(EGameState state)
            {
                if (state != EGameState.Survive)
                    ClearAll();
            }
        }
    }
}
