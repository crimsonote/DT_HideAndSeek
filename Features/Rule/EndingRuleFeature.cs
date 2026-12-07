using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Protocol;
using Server.Game;
using HideAndSeek.Core;
using GamePlayer = Server.Game.Player;

namespace HideAndSeek.Features.Rule
{
    /// <summary>
    /// 【结局裁定】—— 一局之内，结局**只裁定一次**。
    ///
    /// 为什么需要它（实机 bug）：胜负判定散在好几处，各自"判完就执行"——
    ///   · `BlackWinFeature.TryTrigger`（挂 `OnDead` / `RuleBreaker` / 每秒 `SurvivalTick`）
    ///   · `WhiteWinFeature.Prefix`（每秒 `SurvivalTick`：倒计时归零 ⇒ 白胜 / 进度不足 ⇒ 黑胜）
    ///   · `CorpseReportFeature`（尸体报告 ⇒ 走 `WhiteWinFeature.TriggerWhiteWin`）
    /// 于是**多个条件可以同时成立**，而每一次成立都会**立刻执行一遍副作用**
    /// （`ResultType` / `ApplyTeamResults` / `S_ENDING_CAMERA` / `AlertMessage`）。
    /// 实测后果（房主口径）：全敲之后原版要等 7.5 秒才进结算，**若这 7.5 秒内倒计时归零**，
    /// 白胜那条会当场执行 ⇒ 覆盖结果类型、并广播 `S_ENDING_CAMERA{IsEnd=true}` ⇒ **卡掉黑方回放**。
    ///
    /// 做法：**判定与执行分离**。
    ///   · 判定照旧每秒跑（很便宜），但每个"执行入口"先 <see cref="Claim"/> 一次；
    ///   · 只有第一个认领者继续执行，其余**什么都不做**（记一条日志）；
    ///   · 每局 `StartSurvive` 复位。
    ///
    /// 【暂缓项】黑胜的"等待时长"优化（原版 `GameOver` 无条件等 7.5 秒）**本轮不做**：
    ///   2026-10-03 曾试过"黑胜且无人可处决时立即推进"，**结果末幕（最后一次作案）缺画面** ✗ ——
    ///   原因：幕的窗口右端在事件之后（「杀人」幕 = 命中 + `KillAfterSec` 2.2s），
    ///   立刻取带时客户端还没录到"事件之后"那段。⇒ 先回退成**与原版/自爆同一条路**（都等 7.5 秒）。
    ///   将来要改，请走**缝②**：`JobSerializer.PushAfter<T1>(int, Action<T1>, T1)` 的 Prefix，
    ///   判据 `ChangeGameState` + `EGameState.TotalResult`（全程序集唯一命中 `GameOver`），
    ///   **只改 `tickAfter` 数字**，等待值 = "本局所有幕窗口都关闭所需" ⇒ **原版方法体一行不动** ✓
    /// </summary>
    [PatchFeature(
        section: "EndingRule",
        description: "结局裁定：一局只裁定一次（倒计时/通杀/任务多条件同时成立时不再重复结算）。",
        defaultEnabled: true,
        side: FeatureSide.Host)]
    internal static class EndingRuleFeature
    {
        // ── 裁定状态（一局一份，`StartSurvive` 复位）────────────────────────

        private static bool _decided;
        private static string _kind = "";
        private static float _at;

        /// <summary>本局是否已裁定过结局。</summary>
        internal static bool Decided => _decided;

        /// <summary>已裁定的结局（日志/诊断用）。</summary>
        internal static string Kind => _kind;

        /// <summary>
        /// 认领"由我执行这次结局"。
        /// 返回 <c>true</c> = 本次认领成功（调用方继续执行结算）；
        /// 返回 <c>false</c> = 本局已由别的条件裁定（**调用方必须什么都不做**）。
        /// </summary>
        internal static bool Claim(string kind, string reason)
        {
            if (_decided)
            {
                Plugin.Log.LogInfo($"[HS] 结局已由「{_kind}」裁定（{_at:F1}s）⇒ 忽略「{kind}」（{reason}）。");
                return false;
            }

            _decided = true;
            _kind = kind;
            _at = UnityEngine.Time.realtimeSinceStartup;
            Plugin.Log.LogInfo($"[HS] 结局裁定：**{kind}**（{reason}）。");
            return true;
        }

        /// <summary>
        /// 黑方胜利结算 —— **禁止复用 0.2.2 的 `GameRoom.GameOver()`**。
        ///
        /// 0.2.2 的 `GameOver()` 内部调用
        /// `ApplyTeamResults(mastermindVotedOut: false, timeOver: true)`，而
        /// `timeOver == true` 会把 `EPlayerColor.Black` 强制判成 `Dead`；它的项圈自爆循环
        /// 也只跳过 `EPlayerColor.Dark`。本模式默认不开黑幕（NoMasterMind）⇒ 黑方就是唯一的
        /// `Black`：黑刀杀光白方后既被判输、又被炸死，全场没有赢家（实机 bug）。
        ///
        /// 这里按 0.1.x 的原版 GameOver 语义复刻演出：
        ///   EndClass 提示 → `ResultType = BlackWin` → `ApplyTeamResults(false, false)` →
        ///   对存活白方停控制 + 项圈自爆 → 7.5 秒后进总结算。
        /// 与 0.2.2 GameOver 的区别只有两处：
        ///   · 不传 `timeOver`，让 Black / Dark 都保持 Winner；
        ///   · 自爆只针对白方，跳过 Black / Dark。
        /// 刻意不发 `S_ENDING_CAMERA` —— 原版 GameOver 本来就没有这个包。
        /// </summary>
        internal static void SettleBlackWin(GameRoom room, string reason)
        {
            if (room == null)
                return;
            if (!Claim("黑胜", reason))
                return;

            // 顺序与原版 GameOver 一致：先提示，再改结果、再结算。
            room.AlertMessageAllPlayers(ESystemMessageType.EndClass);
            room.ResultType = EResultType.BlackWin;
            room.PrimaryWinnerId = room.MasterMind?.PublicInfo?.PlayerId ?? 0;
            room.ApplyTeamResults(false, false);   // timeOver 必须 false，见上方注释

            // ToList：自爆会在 6 秒后触发 OnDead，不能边遍历边改集合。
            foreach (GamePlayer player in room.AlivePlayers.ToList())
            {
                if (player?.PublicInfo == null)
                    continue;
                if (player.Color == EPlayerColor.Black || player.Color == EPlayerColor.Dark)
                    continue;                      // 黑方是赢家，不自爆

                player.Session?.Send(new S_STOP_CONTROL());
                player.OnDeadCollarBomb(null);
            }

            if (room.State == EGameState.Survive)
            {
                room.PushAfter(7500, delegate
                {
                    // JobSerializer 的挂起任务不会被退房清理，必须复检。
                    if (room.State != EGameState.Survive)
                        return;
                    room.ChangeGameState(EGameState.TotalResult);
                });
            }
        }

        /// <summary>每局开始复位裁定状态。</summary>
        [HarmonyPatch(typeof(GameRoom), "StartSurvive")]
        internal static class RoundResetHook
        {
            [HarmonyPostfix]
            private static void Postfix()
            {
                _decided = false;
                _kind = "";
                _at = 0f;
            }
        }
    }
}
