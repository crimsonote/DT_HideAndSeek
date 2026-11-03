using Protocol;
using GamePlayer = Server.Game.Player;

namespace HideAndSeek.Core
{
    /// <summary>
    /// 各功能共用的游戏状态判定。放在 Core 下，避免功能之间横向引用。
    /// </summary>
    internal static class GameRefs
    {
        /// <summary>
        /// 是否属于"露娜系"：**只看当前技能**是否为 Catastrophe。
        /// 对应客户端 MyPlayer.HasLunaShield（:14414）里除黑灯判断外的两条。
        ///
        /// ★ 不能先按角色返回 true：露娜的角色 ID 不代表当前仍拥有露娜技能。
        /// 技能被偷/被换掉后，原角色不该继续有护盾，也不该继续被算作"露娜系"
        /// （否则最后只剩一个没有 Catastrophe 的露娜时，会误触发黑胜/自爆）。
        /// 反过来，拿到 Catastrophe 的非露娜角色应该算露娜系。
        /// </summary>
        public static bool IsLunaSide(GamePlayer player)
        {
            return player?.SkillComponent?.Data?.Type == ESkillType.Catastrophe;
        }

        /// <summary>
        /// 服务端视角的"真的黑灯"：以区域真实光照为准。
        /// 这一点很关键 —— 给黑方单发的假黑灯（BlackVisionFeature）不会改变服务端 Area.IsLight，
        /// 因此"假黑灯"与"真停电"在此可以严格区分。
        /// </summary>
        public static bool IsRealBlackout(GamePlayer attacker)
            => attacker?.CurrentArea != null && !attacker.CurrentArea.IsLight;
    }
}
