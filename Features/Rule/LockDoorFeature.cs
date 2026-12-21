using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using Protocol;
using Server.Game;
using HideAndSeek.Core;
using GameDeviceManager = Server.Game.DeviceManager;
using GameDoor = Server.Game.Door;
using GamePlayer = Server.Game.Player;

namespace HideAndSeek.Features.Rule
{
    /// <summary>
    /// 锁门：锁住半径内所有门。白方看到的是**原生锁定**（音效/进度条/按 E 无反应），
    /// 黑方看到的是**只是关着的门**，于是他能正常按 E —— 服务端收到包后替他秒解并开门。
    ///
    /// 为什么要伪造状态：
    ///   客户端 Door.Interact（:6275-6286）在 StateList[0] == 2 时只播 LockedDoorSfx 就 return，
    ///   **不下发任何包**。所以真实锁定态下黑方根本无法"按 E 秒解"。
    ///   而 Device.BroadcastState（:163469）发的是完整 DeviceInfo，客户端 Modify 会覆盖本地状态 ——
    ///   于是可以对该门**逐人**发送不同状态：白方收真实的 2，黑方收伪造的 1。
    ///
    /// 计时与自动解锁由本功能自己维护：0.2.x 删掉了原版 Door.TickDoor（它是旧版倒计时与
    ///   自续 PushSurvivalJob 的唯一驱动），所以上锁时登记到期时刻，每秒 Tick 检查一次。
    ///
    /// 原版锁门的操作者是 Dark（Door.HandleEvent :162567 硬性要求），而本模块的 NoMasterMind
    /// 取消了黑幕分配 —— 这个命令正好补上缺口，故判定用 Black。
    /// </summary>
    [PatchFeature(
        section: "LockDoor",
        description: "锁门命令：白方看到原生锁定，黑方看到只是关着（按 E 可秒解）。",
        defaultEnabled: true,
        side: FeatureSide.Host)]
    internal static class LockDoorFeature
    {
        [ConfigField(0.3f, "锁定半径 = 地图短边 × 此比例。0.25 ≈ 1/4 地图，0.33 ≈ 1/3。", Min = 0.05f, Max = 1f)]
        public static ConfigEntry<float> RadiusRatio;

        [ConfigField(10, "锁定持续秒数（自管倒计时的时长；0.2.x 起不再依赖原版 TickDoor）。", Min = 1f, Max = 300f)]
        public static ConfigEntry<int> LockSeconds;

        private const string Section = "LockDoor";

        /// <summary>当前处于锁定的门 ID。仅用于判断"要不要给黑方伪造状态"。</summary>
        private static readonly HashSet<int> LockedDoors = new HashSet<int>();

        /// <summary>本功能自己上的锁的到期时刻（SurviveTime 秒，门 ID → 到期时刻）。</summary>
        private static readonly Dictionary<int, int> UnlockAt = new Dictionary<int, int>();

        /// <summary>每秒 Tick 的任务。同一时刻只排一个。</summary>
        private static JobElem _tickJob;

        internal static int LockedCount => LockedDoors.Count;

        /// <summary>
        /// 锁门段是否生效。命令门禁（CommandFeature）与自管倒计时共用这一个判据，
        /// 避免出现"命令可用但倒计时关"或反过来的组合。
        ///
        /// 两层判断：
        ///   ① <see cref="Diagnostics.IsLoaded"/>：段开关只在启动时决定补丁挂不挂（AGENTS：段开关不热更新），
        ///      所以"没挂载"就是彻底不可用，运行期打开配置也不能让命令生效。
        ///   ② 配置的实时值：运行期把段关掉时 Tick 要能清理任务；开着但没挂载仍不可用（①先否决）。
        /// </summary>
        internal static bool Enabled
        {
            get
            {
                if (!Diagnostics.IsLoaded(Section))
                    return false;
                var entry = SectionEnabled;
                return entry == null || entry.Value;
            }
        }

        /// <summary>
        /// 段级 Enabled 项。它由 PatchLoader 框架创建，不是本功能声明的配置字段，
        /// 所以只能经 ConfigFile 反查（与 CommandFeature 的小工具同一做法）。
        /// </summary>
        private static ConfigEntry<bool> SectionEnabled
        {
            get
            {
                var any = RadiusRatio;
                var file = any?.ConfigFile;
                if (file == null)
                    return null;

                string section = any.Definition.Section;
                foreach (var key in file.Keys)
                {
                    if (key.Section == section && key.Key == "Enabled")
                        return file[key] as ConfigEntry<bool>;
                }
                return null;
            }
        }

        /// <summary>
        /// 这扇门是否处于本功能登记的锁定中。
        /// 供 KeyLockFeature 判断"提灯锁 + 广域锁叠加"——按需求那种情况谁都开不了。
        /// </summary>
        internal static bool IsLockingDoor(int doorId) => LockedDoors.Contains(doorId);

        /// <summary>锁定半径（地图短边 × 比例）。取不到地图数据时退化为 1000。</summary>
        internal static float GetRadius()
        {
            var map = Managers.Data?.MapData;
            if (map?.MapSize == null)
                return 1000f;

            float w = map.MapSize.X * 224f;          // 网格边长 224（AreaManager 同款常量）
            float h = map.MapSize.Y * 224f;
            float shortSide = w < h ? w : h;

            return shortSide * (RadiusRatio?.Value ?? 0.3f);
        }

        /// <summary>锁住以 center 为圆心、radius 内的所有门，返回锁住的数量。</summary>
        internal static int LockAround(PosInfo center, float radius, GamePlayer byPlayer)
        {
            if (!Enabled)
                return 0;

            if (center == null)
                return 0;

            var manager = GameDeviceManager.Instance;
            if (manager?.Objects == null)
                return 0;

            int seconds = LockSeconds?.Value ?? 10;
            int now = Now;
            float r2 = radius * radius;
            int count = 0;

            foreach (var device in manager.Objects)
            {
                if (!(device is GameDoor door))
                    continue;

                var info = door.DeviceInfo;
                if (info?.StateList == null || info.StateList.Count < 3)
                    continue;

                var pos = info.Pos;
                if (pos == null)
                    continue;

                float dx = pos.X - center.X;
                float dy = pos.Y - center.Y;
                if (dx * dx + dy * dy > r2)
                    continue;

                // 先登记再 LockDoor：LockDoor 会触发 BroadcastState，
                // 我们的 Postfix 靠 LockedDoors 判断是否要给黑方伪造状态
                LockedDoors.Add(door.ID);

                // 同门已有更长的锁时不要缩短它 —— 需求：同一扇门上的锁，剩余时间取较长者。
                // 提灯锁（KeyLockFeature）的剩余由它报过来；两把锁叠加导致"谁都开不了"
                // 由下面的 DoorInteractHook / BroadcastStateHook 判断，与本段无关。
                int existing = info.StateList[0] == 2 ? info.StateList[1] - info.StateList[2] : 0;
                if (UnlockAt.TryGetValue(door.ID, out int mine) && mine - now > existing)
                    existing = mine - now;
                int lanternLeft = KeyLockFeature.RemainingSeconds(door.ID);
                if (lanternLeft > existing)
                    existing = lanternLeft;

                if (existing < seconds)
                {
                    info.StateList[1] = seconds;         // 锁定总时长
                    info.StateList[2] = 0;               // 已锁定进度归零
                    door.LockDoor();                     // State = 2（白方看到原生锁定）

                    // 0.2.x 删掉了原版 Door.TickDoor（倒计时 + 自续 PushSurvivalJob），
                    // 反射目标已不存在，所以计时改由本功能自己做：登记到期时刻，每秒 Tick。
                    UnlockAt[door.ID] = now + seconds;
                    EnsureTick();
                }
                else
                {
                    // 不接管不属于我们的锁；只有本门本来就有我们的登记时，才把到期时刻对齐到较长者。
                    if (UnlockAt.ContainsKey(door.ID))
                    {
                        int until = now + existing;
                        if (UnlockAt[door.ID] < until)
                        {
                            UnlockAt[door.ID] = until;
                            EnsureTick();
                        }
                    }

                    Plugin.Log.LogInfo(
                        $"[HS] LockDoor：门 #{door.ID} 已有更长的锁（剩 {existing} 秒 ≥ 本次 {seconds} 秒），不覆盖。");
                }

                count++;
            }

            if (count == 0)
                return 0;

            Plugin.Log.LogInfo(
                $"[HS] LockDoor：黑方 #{byPlayer?.PublicInfo?.PlayerId} 锁住 {count} 扇门（半径 {radius:F0}，{seconds} 秒）。");
            return count;
        }

        private static int Now => TimeManager.Instance?.SurviveTime ?? 0;

        /// <summary>排下一次 Tick。已有有效任务时不重复排。</summary>
        private static void EnsureTick()
        {
            if (!Enabled)
                return;
            if (_tickJob != null && _tickJob.IsValid())
                return;

            var time = TimeManager.Instance;
            if (time == null)
                return;

            _tickJob = time.PushSurvivalJob(1, Tick);
        }

        /// <summary>
        /// 每秒检查本功能上的锁。第一行自校验阶段与门状态：
        /// 非生存阶段只丢登记、不主动解锁（审判/大厅有自己的门重置）；
        /// 门已不是锁定态时同样只丢登记，绝不重复解锁。
        /// </summary>
        private static void Tick()
        {
            _tickJob = null;

            if (!Enabled)
            {
                // 段被关闭：Kill 任务 + 清登记，门保持当前状态，不做额外解锁。
                ClearAll();
                return;
            }

            var room = GameRoom.Instance;
            if (room == null || room.State != EGameState.Survive)
            {
                ClearAll();
                return;
            }

            int now = Now;
            if (UnlockAt.Count > 0)
            {
                // 复制一份 key：解锁会触发 UnlockHook，它也会改这两个字典。
                var ids = new List<int>(UnlockAt.Keys);
                foreach (int id in ids)
                {
                    if (!UnlockAt.TryGetValue(id, out int until))
                        continue;

                    var door = FindDoor(id);
                    if (door?.DeviceInfo?.StateList == null || door.DeviceInfo.StateList.Count == 0
                        || door.DeviceInfo.StateList[0] != 2)
                    {
                        UnlockAt.Remove(id);
                        LockedDoors.Remove(id);
                        continue;
                    }

                    if (now < until)
                    {
                        SyncSlots(door, until - now);
                        continue;
                    }

                    UnlockAt.Remove(id);
                    LockedDoors.Remove(id);
                    door.UnlockDoor();
                    door.BroadcastState();
                    Plugin.Log.LogInfo($"[HS] LockDoor：门 #{id} 的锁定到期，已自动解锁。");
                }
            }

            if (UnlockAt.Count > 0)
                EnsureTick();
        }

        /// <summary>把剩余秒数写回门的进度槽位（0.2.x 客户端已不显示它，只为兼容旧客户端与同门其它逻辑）。</summary>
        private static void SyncSlots(GameDoor door, int left)
        {
            var list = door?.DeviceInfo?.StateList;
            if (list == null || list.Count < 3 || list[1] <= 0)
                return;
            list[2] = left < list[1] ? list[1] - left : list[1];
        }

        /// <summary>按 ID 找门。迁移/销毁后旧引用可能失效，所以每秒按 ID 重查。</summary>
        private static GameDoor FindDoor(int doorId)
        {
            var manager = GameDeviceManager.Instance;
            if (manager?.Objects == null)
                return null;
            foreach (var device in manager.Objects)
            {
                if (device is GameDoor door && door.ID == doorId)
                    return door;
            }
            return null;
        }

        /// <summary>Kill 计时任务并清到期登记。不动门的状态。</summary>
        private static void ClearTimers()
        {
            if (_tickJob != null)
            {
                _tickJob.Kill();
                _tickJob = null;
            }
            UnlockAt.Clear();
        }

        /// <summary>
        /// 清空锁定登记与计时任务。开局、回大厅、进入侦探阶段调用；
        /// Tick 发现段关闭或不在生存阶段时也调用。门自身的 State 由本功能 Tick 或阶段切换收尾。
        /// </summary>
        internal static void ClearAll()
        {
            ClearTimers();
            if (LockedDoors.Count > 0)
                LockedDoors.Clear();
        }

        /// <summary>给所有黑方补发一份"只是关着"的 DeviceInfo，覆盖掉他们刚收到的真实锁定态。</summary>
        private static void SendFakeStateToBlack(GameDoor door)
        {
            var room = GameRoom.Instance;
            if (room?.Players == null || door?.DeviceInfo == null)
                return;

            S_MODIFY_DEVICE packet = null;

            foreach (var player in room.Players)
            {
                if (player?.Session == null || player.Color != EPlayerColor.Black)
                    continue;

                // 每人一份副本：StateList 是共享引用，直接改会污染白方与世界状态
                var fake = door.DeviceInfo.Clone();
                fake.StateList[0] = 1;               // 对黑方而言：门只是关着

                packet = new S_MODIFY_DEVICE { Info = fake };
                player.Session.Send(packet);
            }
        }

        // ── ① 每次门状态广播后，向黑方补一份伪造状态 ──────────────────
        [HarmonyPatch(typeof(Device), nameof(Device.BroadcastState))]
        internal static class BroadcastStateHook
        {
            [HarmonyPostfix]
            private static void Postfix(Device __instance)
            {
                if (ModeRuntime.Bypass)
                    return;
                if (!(__instance is GameDoor door) || !LockedDoors.Contains(door.ID))
                    return;

                // 提灯锁与广域锁叠加 = 两把锁咬死 → 不给任何人伪造，让所有人看到真实的锁定态，
                // 这样谁都发不出交互包（需求：谁都开不了）。
                if (KeyLockFeature.IsSealed(door.ID))
                    return;

                SendFakeStateToBlack(door);
            }
        }

        // ── ② 门真解锁时同步撤登记，免得继续伪造"关着" ────────────────
        [HarmonyPatch(typeof(GameDoor), nameof(GameDoor.UnlockDoor))]
        internal static class UnlockHook
        {
            [HarmonyPostfix]
            private static void Postfix(GameDoor __instance)
            {
                if (__instance == null)
                    return;

                LockedDoors.Remove(__instance.ID);
                UnlockAt.Remove(__instance.ID);
                if (UnlockAt.Count == 0 && _tickJob != null)
                {
                    _tickJob.Kill();
                    _tickJob = null;
                }
            }
        }

        // ── ③ 黑方按 E：解锁并开门（真实状态是 2，原版 Interact 会什么都不做）──
        [HarmonyPatch(typeof(GameDoor), "Interact")]
        internal static class DoorInteractHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GameDoor __instance, GamePlayer player)
            {
                Diagnostics.Hit("LockDoor");
                if (ModeRuntime.Bypass)
                    return true;
                if (__instance?.DeviceInfo?.StateList == null
                    || __instance.DeviceInfo.StateList.Count == 0)
                    return true;
                if (__instance.DeviceInfo.StateList[0] != 2)
                    return true;                          // 不是锁定态 → 原版开关门
                if (player == null || player.Color != EPlayerColor.Black)
                    return true;                          // 白方根本发不出这个包，走到这也不会是白方

                // 提灯锁与广域锁叠加 = 两把锁咬死 → 黑方也不放行（需求：谁都开不了）。
                // 注意这里**不能**把 door.ID 从 LockedDoors 移除：门仍然是锁着的。
                if (KeyLockFeature.IsSealed(__instance.ID))
                {
                    Plugin.Log.LogInfo(
                        $"[HS] LockDoor：门 #{__instance.ID} 同时有提灯锁与广域锁，拒绝黑方 #{player.PublicInfo?.PlayerId} 秒解。");
                    return false;
                }

                LockedDoors.Remove(__instance.ID);
                __instance.UnlockDoor();                  // State 2 → 1（同时广播，黑方此时可见真实状态也无妨）
                __instance.OpenDoor();                    // State 1 → 0：门开了

                Plugin.Log.LogInfo(
                    $"[HS] LockDoor：黑方 #{player.PublicInfo?.PlayerId} 秒解并打开了门 #{__instance.ID}。");
                return false;
            }
        }

        // ── ④ 生命周期 ────────────────────────────────────────────────
        [HarmonyPatch(typeof(GameRoom), "StartSurvive")]
        internal static class StartHook
        {
            [HarmonyPostfix]
            private static void Postfix() => ClearAll();
        }

        [HarmonyPatch(typeof(GameRoom), "StartLobby")]
        internal static class LobbyHook
        {
            [HarmonyPostfix]
            private static void Postfix() => ClearAll();
        }

        [HarmonyPatch(typeof(GameRoom), "StartDetective")]
        internal static class DetectiveHook
        {
            [HarmonyPostfix]
            private static void Postfix() => ClearAll();
        }
    }
}
