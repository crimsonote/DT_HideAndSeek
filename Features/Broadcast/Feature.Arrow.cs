using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using Protocol;
using Server.Game;
using HideAndSeek.Core;
using GamePlayer = Server.Game.Player;

namespace HideAndSeek.Features.Broadcast
{
    /// <summary>
    /// 「公开黑方身份」时的箭头：红毛同款角色箭头 + 骷髅箭头，两个都指向黑方。
    ///
    /// 需求口径（2026-12-19）：公开黑方身份时（有黑方收到刀），除文字外再给箭头，
    /// 默认持续 10 秒、可调；骷髅箭头可以单独关掉。用户原话是「算是挪用箭头」，
    /// 所以复用现有两条通道，不新造包：
    ///
    /// · 红毛箭头 = `Player.SendTraceTarget` → `S_PIN_MOVE{Type = 黑方 PlayerId}`
    ///   客户端走 ComplyRules pin，按真实 PlayerId 加载 `{角色}_Map_Black` 贴图，自动跟随。
    ///   细节与副作用（平板多一个标记）见 `LuisAbilityFeature.SendTraceArrow` 的注释。
    /// · 骷髅箭头 = `S_NOTIFY_ARROW{Type = CorpseArrow, Pos}` → 客户端 `UI_Arrow`。
    ///   ⚠ 它每次调用都**新建**一个箭头对象、没有去重（Assembly-CSharp:13765），
    ///   位置又是发那一刻的快照，所以每次更新必须先按**原坐标**发 `S_REMOVE_ARROW`
    ///   （删除是 `(Type, Pos.x, Pos.y)` 精确匹配，:13774）再发新的。
    ///   这也是 `LianAltarFeature` 踩过的「骷髅头一直不消失」的根因，此处照它的做法规避。
    ///
    /// 生命周期：`StartRevealArrows` 在身份公开处启动，`SurvivalTick` 每秒补发/跟随，
    /// 到期或黑方死亡时主动撤销；回大厅/进侦探阶段直接清表（原版换阶段会自行清箭头）。
    /// </summary>
    internal static partial class BroadcastFeature
    {
        [ConfigField(true, "公开黑方身份时，额外显示指向黑方的箭头（红毛同款角色箭头）。")]
        public static ConfigEntry<bool> RevealArrowEnabled;

        [ConfigField(10f, "指向黑方箭头的持续秒数。", Min = 1f, Max = 60f)]
        public static ConfigEntry<float> RevealArrowSeconds;

        [ConfigField(true, "除红毛角色箭头外，再发一个指向黑方的骷髅箭头（可单独关闭）。")]
        public static ConfigEntry<bool> RevealSkullArrow;

        /// <summary>一轮正在显示的箭头。按黑方 PlayerId 区分，重复公开同一黑方只刷新时长。</summary>
        private sealed class RevealArrow
        {
            public GamePlayer Black;

            /// <summary>到期时刻（SurviveTime 秒）。</summary>
            public float Until;

            /// <summary>骷髅箭头最后一次发出的坐标。删除必须用这一发的原值，不能用会变的 Pos 引用。</summary>
            public PosInfo SkullPos;

            /// <summary>骷髅箭头当前是否在屏幕上（在才需要撤）。</summary>
            public bool SkullSent;
        }

        private static readonly List<RevealArrow> RevealArrows = new List<RevealArrow>();

        private static float ArrowNow => TimeManager.Instance?.SurviveTime ?? 0f;

        /// <summary>
        /// 黑方出现（身份公开）时启动箭头。对每个黑方各发一轮；同一黑方再次公开只刷新到期时刻。
        /// 总开关关、时长为 0、或不在生存阶段时什么都不做。
        /// </summary>
        private static void StartRevealArrows(GameRoom room)
        {
            if (RevealArrowEnabled == null || !RevealArrowEnabled.Value)
                return;
            if (room?.Players == null || room.State != EGameState.Survive)
                return;

            float secs = RevealArrowSeconds?.Value ?? 10f;
            if (secs <= 0f)
                return;

            float until = ArrowNow + secs;
            bool any = false;

            for (int i = 0; i < room.Players.Count; i++)
            {
                var black = room.Players[i];
                if (black?.PublicInfo == null || !black.IsAlive)
                    continue;
                if (black.Color != EPlayerColor.Black && black.Color != EPlayerColor.Dark)
                    continue;

                int pid = black.PublicInfo.PlayerId;
                RevealArrow entry = null;
                for (int k = 0; k < RevealArrows.Count; k++)
                {
                    if (RevealArrows[k].Black?.PublicInfo?.PlayerId == pid)
                    {
                        entry = RevealArrows[k];
                        break;
                    }
                }

                if (entry == null)
                {
                    entry = new RevealArrow { Black = black };
                    RevealArrows.Add(entry);
                }

                entry.Black = black;
                entry.Until = until;
                SendRevealArrow(room, entry, remove: false);
                any = true;
            }

            if (any)
                Plugin.Log.LogInfo(
                    $"[HS] Broadcast：黑方身份公开，已显示指向黑方的箭头 {secs:F0} 秒"
                    + (RevealSkullArrow == null || RevealSkullArrow.Value ? "（红毛 + 骷髅）。" : "（仅红毛）。"));
        }

        /// <summary>
        /// 发/撤一轮箭头。remove=true 时按记录的原值撤掉两条通道。
        ///
        /// 收件人 = 除黑方本人以外的所有玩家（与 LuisAbility 的黑刀箭头口径一致；
        /// 给黑方看「指向自己」的箭头没有意义）。
        /// </summary>
        private static void SendRevealArrow(GameRoom room, RevealArrow entry, bool remove)
        {
            var black = entry?.Black;
            if (room?.Players == null || black?.PublicInfo == null)
                return;

            int blackPid = black.PublicInfo.PlayerId;
            var pos = black.PublicInfo.Pos;
            bool wantSkull = !remove && (RevealSkullArrow == null || RevealSkullArrow.Value);

            for (int i = 0; i < room.Players.Count; i++)
            {
                var watcher = room.Players[i];
                if (watcher?.Session == null || watcher.PublicInfo == null)
                    continue;
                if (watcher.PublicInfo.PlayerId == blackPid)
                    continue;

                try
                {
                    // 红毛角色箭头：isForce 只在首包/删除时有意义；
                    // 重复发同一个 (Type, Pos) 是幂等的（客户端 Find 复用同一个 UI_Arrow）。
                    watcher.SendTraceTarget(black, isForce: !remove, isRemove: remove);

                    // 骷髅箭头：先撤上一发（按原坐标精确匹配），再决定要不要发新的。
                    if (entry.SkullSent && entry.SkullPos != null)
                    {
                        watcher.Session.Send(new S_REMOVE_ARROW
                        {
                            Type = EArrowType.CorpseArrow,
                            Pos = entry.SkullPos
                        });
                    }

                    if (wantSkull && pos != null)
                    {
                        watcher.Session.Send(new S_NOTIFY_ARROW
                        {
                            Type = EArrowType.CorpseArrow,
                            Pos = pos
                        });
                    }
                }
                catch (global::System.Exception ex)
                {
                    Plugin.Log.LogWarning(
                        $"[HS] Broadcast：箭头发给 #{watcher.PublicInfo.PlayerId} 失败 — {ex.Message}");
                }
            }

            if (remove || !wantSkull || pos == null)
            {
                entry.SkullSent = false;
                entry.SkullPos = null;
            }
            else
            {
                // 坐标必须值拷贝：PublicInfo.Pos 会随移动被原地改写，存引用就删不掉旧箭头。
                entry.SkullPos = new PosInfo { X = pos.X, Y = pos.Y };
                entry.SkullSent = true;
            }
        }

        /// <summary>每秒补发红毛、更新骷髅位置（先撤旧再发新）、到期主动撤销。</summary>
        [HarmonyPatch(typeof(GameRoom), "SurvivalTick")]
        internal static class RevealArrowTickHook
        {
            [HarmonyPostfix]
            private static void Postfix(GameRoom __instance)
            {
                if (RevealArrows.Count == 0)
                    return;
                if (__instance?.Players == null || __instance.State != EGameState.Survive)
                    return;

                float now = ArrowNow;
                for (int i = RevealArrows.Count - 1; i >= 0; i--)
                {
                    var entry = RevealArrows[i];
                    bool expired = now >= entry.Until
                        || entry.Black?.PublicInfo == null
                        || !entry.Black.IsAlive;

                    if (!expired)
                    {
                        SendRevealArrow(__instance, entry, remove: false);
                        continue;
                    }

                    RevealArrows.RemoveAt(i);
                    SendRevealArrow(__instance, entry, remove: true);
                    Plugin.Log.LogInfo(
                        $"[HS] Broadcast：指向黑方 #{entry.Black?.PublicInfo?.PlayerId ?? 0} 的箭头已结束。");
                }
            }
        }

        /// <summary>换局清表。原版在重开/换阶段时会自行清掉客户端箭头，这里不需要再发包。</summary>
        [HarmonyPatch(typeof(GameRoom), "StartLobby")]
        internal static class RevealArrowLobbyResetHook
        {
            [HarmonyPostfix]
            private static void Postfix() => RevealArrows.Clear();
        }

        [HarmonyPatch(typeof(GameRoom), "StartDetective")]
        internal static class RevealArrowDetectiveResetHook
        {
            [HarmonyPostfix]
            private static void Postfix() => RevealArrows.Clear();
        }
    }
}
