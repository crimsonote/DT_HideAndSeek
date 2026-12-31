using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using HideAndSeek.Core;
using Protocol;
using Server.Game;
using GamePlayer = Server.Game.Player;
using GameItem = Server.Game.Item;

namespace HideAndSeek.Features.Combat
{
    /// <summary>
    /// 开局给黑方一盏可发光的提灯（默认 4004 白提灯）。
    ///
    /// 武器槽（Player.Weapon）与手部槽（Player.Hand）在服务端是分开的：黑方拿到刀后，
    /// 这里把提灯放进 Hand 槽，不会挤掉 Weapon 槽的刀；客户端的 ItemLight 按
    /// PublicInfo.HandItemId 判断提灯，所以原版光照对所有客户端生效，不需要客户端补丁。
    ///
    /// 可选的 BindToBlack（发放的提灯是否绑定黑方）：只对这里发出的“特殊提灯”按物品 objectId 追踪——
    ///   1) 黑方丢下后，其他人 AcquireItem 被拒绝，只有所有者能捡回；
    ///   2) 掉落期间提灯的 ItemHolder 位置跟随黑刀（黑方当前 Weapon；刀被丢下/被捡走时
    ///      按刀自身的掉落物或持有者位置）。其他人自己的普通提灯不在追踪表里，完全不受影响。
    /// </summary>
    [PatchFeature(
        "BlackLantern",
        "开局给黑方一盏提灯（默认 4004），放在手部槽；可选让黑方丢下的特殊提灯仅本人可拾取并跟随黑刀位置。",
        defaultEnabled: true,
        side: FeatureSide.Host)]
    internal static class BlackLanternFeature
    {
        [ConfigField(4004, "给黑方的提灯物品 ID。默认 4004 白提灯；也可填 4005 红提灯 / 4006 蓝提灯。不要填武器 ID。",
            Min = 1f, Max = 9999f)]
        public static ConfigEntry<int> ItemId;

        [ConfigField(true,
            "发放的提灯是否绑定黑方。开启：黑方丢下的特殊提灯仅本人可拾取，且掉落物位置跟随黑刀" +
            "（刀在手里跟随黑方，刀掉落则跟随刀的掉落物）。关闭：丢弃后为普通掉落物，任何人可拾取，也不跟随。" +
            "只影响本功能发出的特殊提灯，不影响其他人的普通提灯。")]
        public static ConfigEntry<bool> BindToBlack;

        private sealed class LanternState
        {
            internal int OwnerId;
            internal int KnifeObjectId;
            internal float NextFollowAt;
        }

        private static readonly Dictionary<int, LanternState> Lanterns = new Dictionary<int, LanternState>();
        private static readonly Dictionary<int, int> LanternOfOwner = new Dictionary<int, int>();

        private const float FollowInterval = 0.15f;
        private const float FollowSnapDistance = 4f;

        private static bool Enabled()
            => !ModeRuntime.Bypass && ItemId != null;

        private static bool Bound => BindToBlack == null || BindToBlack.Value;

        [HarmonyPatch(typeof(GameRoom), "StartSurvive")]
        internal static class RoundResetHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                Lanterns.Clear();
                LanternOfOwner.Clear();
            }
        }

        [HarmonyPatch(typeof(ItemManager), nameof(ItemManager.InsertWeapon))]
        internal static class InsertWeaponHook
        {
            [HarmonyPostfix]
            private static void Postfix(GamePlayer player, GameItem item)
            {
                if (!Enabled() || player?.PublicInfo == null || !player.IsAlive)
                    return;
                if (GameRoom.Instance?.State != EGameState.Survive)
                    return;
                if (player.Color != EPlayerColor.Black)
                    return;

                int pid = player.PublicInfo.PlayerId;
                int knifeObjectId = item?.Info?.ObjectId ?? player.Weapon?.Info?.ObjectId ?? 0;

                if (LanternOfOwner.TryGetValue(pid, out int existingLantern))
                {
                    if (Lanterns.TryGetValue(existingLantern, out var existingState) && existingState != null)
                        existingState.KnifeObjectId = knifeObjectId;
                    return;
                }

                int dataId = ItemId?.Value ?? 4004;
                if (dataId >= 2000 && dataId <= 2999)
                {
                    Plugin.Log.LogWarning($"[HS] BlackLantern：ItemId={dataId} 是武器 ID，拒绝发放提灯。");
                    return;
                }

                try
                {
                    var manager = ItemManager.Instance;
                    if (manager == null)
                    {
                        Plugin.Log.LogWarning($"[HS] BlackLantern：ItemManager 不可用，无法给黑方 #{pid} 发放提灯。");
                        return;
                    }

                    // 方案 1：手空 → 正常拿到手里；手上有别的物品 → 提灯掉在脚下，不抢原物品。
                    // Weapon 槽里的刀始终不动。
                    GameItem lantern;
                    bool dropped = false;
                    if (player.HandItemObjectId != -1)
                    {
                        int before = manager.Items.Count;
                        manager.CreateAndDropItem(dataId, player.PublicInfo.Pos.Clone());
                        lantern = manager.Items.Count > before ? manager.Items[before] : null;
                        dropped = true;
                    }
                    else
                    {
                        lantern = manager.CreateAndInsertInven(player, dataId);
                    }

                    if (lantern?.Info == null)
                    {
                        Plugin.Log.LogWarning($"[HS] BlackLantern：给黑方 #{pid} 发放提灯失败。");
                        return;
                    }

                    int objectId = lantern.Info.ObjectId;
                    Lanterns[objectId] = new LanternState
                    {
                        OwnerId = pid,
                        KnifeObjectId = knifeObjectId,
                    };
                    LanternOfOwner[pid] = objectId;
                    Plugin.Log.LogInfo(
                        $"[HS] BlackLantern：黑方 #{pid} 获得特殊提灯 item={dataId} object={objectId}（黑刀 object={knifeObjectId}）" +
                        (dropped ? "；手上有物品，提灯已掉在脚下。" : "。"));
                }
                catch (global::System.Exception ex)
                {
                    Plugin.Log.LogWarning($"[HS] BlackLantern：发放提灯失败 — {ex.Message}");
                }
            }
        }

        [HarmonyPatch(typeof(ItemManager), nameof(ItemManager.AcquireItem))]
        internal static class AcquireHook
        {
            [HarmonyPrefix]
            private static bool Prefix(GamePlayer player, int itemId)
            {
                if (!Enabled() || !Bound)
                    return true;
                if (!Lanterns.TryGetValue(itemId, out var state) || state == null)
                    return true;

                int pid = player?.PublicInfo?.PlayerId ?? 0;
                if (pid == state.OwnerId)
                    return true;

                Plugin.Log.LogInfo(
                    $"[HS] BlackLantern：拒绝玩家 #{pid} 拾取黑方 #{state.OwnerId} 的特殊提灯 object={itemId}。");
                return false;
            }

            [HarmonyPostfix]
            private static void Postfix()
            {
                FollowLanterns(force: true);
            }
        }

        [HarmonyPatch(typeof(ItemManager), nameof(ItemManager.DropItem))]
        internal static class DropHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                // 刚丢下的特殊提灯立即贴到黑刀位置；普通提灯没有追踪记录，不会被触碰。
                FollowLanterns(force: true);
            }
        }

        [HarmonyPatch(typeof(GamePlayer), nameof(GamePlayer.Move))]
        internal static class MoveHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                FollowLanterns(force: false);
            }
        }

        [HarmonyPatch(typeof(GameRoom), "SurvivalTick")]
        internal static class TickHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                FollowLanterns(force: false);
            }
        }

        private static void FollowLanterns(bool force)
        {
            if (!Enabled() || !Bound || Lanterns.Count == 0)
                return;

            var room = GameRoom.Instance;
            var im = ItemManager.Instance;
            if (room == null || im?.ItemHolders == null || room.State != EGameState.Survive)
                return;

            float now = UnityEngine.Time.realtimeSinceStartup;
            foreach (var kv in Lanterns)
            {
                var state = kv.Value;
                if (state == null)
                    continue;

                DeviceInfo holder = null;
                for (int i = 0; i < im.ItemHolders.Count; i++)
                {
                    var h = im.ItemHolders[i];
                    if (h != null && h.DeviceId == kv.Key)
                    {
                        holder = h;
                        break;
                    }
                }
                if (holder?.Pos == null)
                    continue;

                if (!force && now < state.NextFollowAt)
                    continue;

                PosInfo target = ResolveKnifePosition(room, im, state);
                if (target == null)
                    continue;

                float dx = holder.Pos.X - target.X;
                float dy = holder.Pos.Y - target.Y;
                if (dx * dx + dy * dy > FollowSnapDistance * FollowSnapDistance)
                    MoveHolder(holder, target);

                state.NextFollowAt = now + FollowInterval;
            }
        }

        private static PosInfo ResolveKnifePosition(GameRoom room, ItemManager im, LanternState state)
        {
            GamePlayer owner = room.Players.FirstOrDefault(
                p => p?.PublicInfo?.PlayerId == state.OwnerId);

            // 黑刀在主人手里：刀的位置就是黑方当前位置。
            if (owner?.Weapon != null && owner.PublicInfo?.Pos != null)
                return owner.PublicInfo.Pos;

            // 刀被丢下/被别人捡走：跟随刀这个物品自身的位置。
            if (state.KnifeObjectId != 0)
            {
                GameItem knife = im.GetItem(state.KnifeObjectId);
                if (knife != null)
                {
                    if (knife.State == Define.EItemState.Drop)
                    {
                        for (int i = 0; i < im.ItemHolders.Count; i++)
                        {
                            var h = im.ItemHolders[i];
                            if (h != null && h.DeviceId == state.KnifeObjectId && h.Pos != null)
                                return h.Pos;
                        }
                    }
                    else if (knife.State == Define.EItemState.Hand)
                    {
                        GamePlayer holder = room.Players.FirstOrDefault(
                            p => p?.PublicInfo?.PlayerId == knife.OwnerID);
                        if (holder?.PublicInfo?.Pos != null)
                            return holder.PublicInfo.Pos;
                    }
                }
            }

            // 没有刀可跟时退回主人位置，避免提灯被留在原地。
            return owner?.PublicInfo?.Pos;
        }

        private static void MoveHolder(DeviceInfo holder, PosInfo target)
        {
            var areaManager = AreaManager.Instance;
            var oldArea = areaManager?.GetArea(holder.Pos);
            oldArea?.Info?.DeviceInfos?.Remove(holder);

            holder.Pos = target.Clone();

            var newArea = areaManager?.GetArea(holder.Pos);
            newArea?.Info?.DeviceInfos?.Add(holder);

            var room = GameRoom.Instance;
            room?.Broadcast(new S_REMOVE_DEVICE { DeviceId = holder.DeviceId });
            room?.Broadcast(new S_SPAWN_DEVICE { Device = holder });
        }
    }
}
