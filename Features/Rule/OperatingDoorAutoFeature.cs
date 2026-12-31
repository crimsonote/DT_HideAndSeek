using BepInEx.Configuration;
using HarmonyLib;
using HideAndSeek.Core;
using Protocol;
using Server.Game;
using GameDeviceManager = Server.Game.DeviceManager;
using GameDoor = Server.Game.Door;
using GameLever = Server.Game.Lever;
using GamePlayer = Server.Game.Player;

namespace HideAndSeek.Features.Rule
{
    /// <summary>
    /// 手术室门自动开启：活着的黑方靠近 OperatingDoor 时，由服务端自动拉一次手术室拉杆。
    ///
    /// 原版手术室门不是普通门：客户端 <c>Door.GetInteractMessage</c> 对
    /// <c>EDoorType.OperatingDoor</c> 返回空，不能直接按 E；必须由
    /// <c>LeverOperating</c> 的 <c>InteractOperating</c> 打开（开门 5 秒后 LockDoor 并复位）。
    /// 黑方在断电/黑灯下看不到拉杆，所以这里只负责按距离触发同一个原版流程。
    /// </summary>
    [PatchFeature(
        "OperatingDoorAuto",
        "手术室门自动开启：活着的黑方靠近手术室门时自动拉一次手术室拉杆（原版 5 秒后锁回）。",
        defaultEnabled: true,
        side: FeatureSide.Host)]
    internal static class OperatingDoorAutoFeature
    {
        [ConfigField(224f, "触发距离（游戏单位）：黑方到手术室门碰撞矩形（DoorData.Collider）的最短距离不超过该值时自动开门；在矩形内距离为 0。",
            Min = 20f, Max = 1000f)]
        public static ConfigEntry<float> Radius;

        private const int LockDelaySeconds = 5;

        private static bool Enabled()
            => !ModeRuntime.Bypass && Radius != null;

        [HarmonyPatch(typeof(GameRoom), "SurvivalTick")]
        internal static class SurvivalTickHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                if (!Enabled())
                    return;

                var room = GameRoom.Instance;
                if (room == null || room.State != EGameState.Survive)
                    return;

                var dm = GameDeviceManager.Instance;
                if (dm?.OperatingDoorList == null || dm.OperatingDoorList.Count == 0)
                    return;

                bool anyClosed = false;
                for (int i = 0; i < dm.OperatingDoorList.Count; i++)
                {
                    var d = dm.OperatingDoorList[i];
                    if (d != null && d.State != 0)
                    {
                        anyClosed = true;
                        break;
                    }
                }
                if (!anyClosed)
                    return;

                GameLever lever = FindReadyLever(dm);
                if (lever == null)
                    return;

                float radius = Radius?.Value ?? 224f;
                if (radius <= 0f)
                    return;
                float r2 = radius * radius;

                for (int i = 0; i < room.AlivePlayers.Count; i++)
                {
                    GamePlayer player = room.AlivePlayers[i];
                    if (player?.PublicInfo == null || !player.IsAlive)
                        continue;
                    if (player.Color != EPlayerColor.Black)
                        continue;
                    if (player.State == EPlayerState.Hide)
                        continue;

                    var pos = player.PublicInfo.Pos;
                    if (pos == null)
                        continue;

                    for (int j = 0; j < dm.OperatingDoorList.Count; j++)
                    {
                        GameDoor door = dm.OperatingDoorList[j];
                        if (!IsNearDoor(door, pos, r2))
                            continue;

                        Trigger(dm, lever, player, door);
                        return;
                    }
                }
            }
        }

        /// <summary>
        /// 优先按门的碰撞矩形（DoorData.Collider）做点到 AABB 的最短距离判定；矩形内距离为 0。
        /// 没有碰撞矩形时退回 DoorData.Positions / DeviceInfo.Pos。
        /// DoorMachine（上面的手术室门）的 DeviceInfo.Pos 与实际交互点相差约 365 单位，
        /// 只看中心点会让默认 224 半径漏掉它；矩形判定按整个门体算距离。
        /// </summary>
        private static bool IsNearDoor(GameDoor door, PosInfo pos, float r2)
        {
            if (door == null || pos == null)
                return false;

            var data = door.DoorData;
            if (data != null)
            {
                var collider = data.Collider;
                if (collider?.Pos != null && collider.Size != null
                    && collider.Size.X > 0f && collider.Size.Y > 0f && data.Pos != null)
                {
                    RectInfo worldRect = Util.CalcRectInfo(data.Pos, collider);
                    float halfW = worldRect.Size.X * 0.5f;
                    float halfH = worldRect.Size.Y * 0.5f;
                    float rdx = global::System.Math.Abs(pos.X - worldRect.Pos.X) - halfW;
                    float rdy = global::System.Math.Abs(pos.Y - worldRect.Pos.Y) - halfH;
                    if (rdx < 0f) rdx = 0f;
                    if (rdy < 0f) rdy = 0f;
                    if (rdx * rdx + rdy * rdy <= r2)
                        return true;
                }

                var points = data.Positions;
                if (points != null)
                {
                    for (int i = 0; i < points.Count; i++)
                    {
                        if (Within(pos, points[i], r2))
                            return true;
                    }
                }

                if (Within(pos, data.Pos, r2))
                    return true;
            }

            return Within(pos, door.DeviceInfo?.Pos, r2);
        }

        private static bool Within(PosInfo a, PosInfo b, float r2)
        {
            if (a == null || b == null)
                return false;

            float dx = a.X - b.X;
            float dy = a.Y - b.Y;
            return dx * dx + dy * dy <= r2;
        }

        private static GameLever FindReadyLever(GameDeviceManager dm)
        {
            var levers = dm?.OperatingLevers;
            if (levers == null)
                return null;

            for (int i = 0; i < levers.Count; i++)
            {
                var lever = levers[i];
                if (lever != null && lever.LeverType == ELeverType.LeverOperating && lever.State == 0)
                    return lever;
            }
            return null;
        }

        private static void Trigger(GameDeviceManager dm, GameLever lever, GamePlayer player, GameDoor door)
        {
            try
            {
                // 与 Lever.InteractOperating 同序：开所有手术室门、拉杆置 1，5 秒后锁门并复位。
                for (int i = 0; i < dm.OperatingDoorList.Count; i++)
                    dm.OperatingDoorList[i]?.OpenDoor();

                lever.State = 1;
                dm.SetOperatingLeverState(1);

                TimeManager.Instance.PushSurvivalJob(LockDelaySeconds, delegate
                {
                    if (lever.State != 1)
                        return;
                    if (GameRoom.Instance?.State != EGameState.Survive)
                        return;

                    for (int i = 0; i < dm.OperatingDoorList.Count; i++)
                        dm.OperatingDoorList[i]?.LockDoor();

                    lever.State = 0;
                    dm.SetOperatingLeverState(0);
                });

                Plugin.Log.LogInfo(
                    $"[HS] OperatingDoorAuto：黑方 #{player.PublicInfo?.PlayerId} 靠近手术室门 #{door?.ID}，自动拉杆开门（{LockDelaySeconds}s 后锁回）。");
            }
            catch (global::System.Exception ex)
            {
                Plugin.Log.LogWarning($"[HS] OperatingDoorAuto：自动开门失败 — {ex.Message}");
            }
        }
    }
}
