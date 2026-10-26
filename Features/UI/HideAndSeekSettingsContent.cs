using HideAndSeek.Core;
using HideAndSeek.Features.Broadcast;
using HideAndSeek.Features.Combat;
using HideAndSeek.Features.Replay;
using HideAndSeek.Features.Rule;
using HideAndSeek.Features.Weapon;

namespace HideAndSeek.Features.UI
{
    /// <summary>
    /// 「捉迷藏」页签的设置项声明 —— <b>新增/删除设置项只改这一个文件</b>。
    ///
    /// 每一项都直接复用已有的配置项，本框架不引入任何新的配置键，也不写任何玩法逻辑：
    /// 开关只负责把值写进对应的 <c>ConfigEntry</c> 并落盘，玩法侧照常读它。
    /// 三个键的默认值一律不动（.cfg 里已有的值优先）。
    ///
    /// 配置项一律用 <c>() =&gt; Xxx.Feature</c> 的<b>惰性委托</b>引用：
    /// 本方法在 <c>Plugin.Start()</c> 里、<c>PatchLoader.Load</c> 之前调用，
    /// 那一刻所有 ConfigEntry 都还是 null（UI 是懒加载的，取值时必然已绑定）。
    ///
    /// ⚠ 段开关与参数开关是两回事：这些键属于各自功能的配置段，
    /// 若该段 <c>[Xxx].Enabled = false</c>（PatchLoader 跳过整段补丁），
    /// 这里改的"参数"要等重启并把段启用后才会真正生效 —— 详见 Features/UI/EXTENDING.md「已知限制」。
    /// </summary>
    internal static class HideAndSeekSettingsContent
    {
        /// <summary>页签顺序权重；原版「难度 / 其他」两页签不在本注册表内，恒在最左侧。</summary>
        public const int TabOrder = 100;

        /// <summary>登记本插件的全部页签与设置项。由 <c>Plugin.Start()</c> 调用一次。</summary>
        public static void RegisterAll()
        {
            SettingRegistry.Register(
                "捉迷藏",
                TabOrder,

                // 捉迷藏模式总开关：段 [HS_Mode].Enabled。
                // 改后即时生效 —— 各补丁入口首行读 ModeRuntime.Bypass 短路，无需重启。
                LobbySettingItem.Toggle("hs_mode", "启用捉迷藏", () => ModeRuntime.Enabled),

                // 传统模式：段 [TraditionalMode].EnabledMode。
                // 开局锁存（大厅里改，下一局生效）；关 HS_Mode 仍即时回滚。
                LobbySettingItem.Toggle("traditional_mode", "启用传统模式",
                    () => TraditionalModeFeature.EnabledMode),

                // 黑方拿刀后的等待/冻结秒数 —— 独立设置，不受传统模式开关影响。
                // 传统模式关闭时只是一个未使用的参数；打开后默认 30 秒。
                LobbySettingItem.Slider("traditional_count", "黑方拿刀后等待（秒）",
                    () => TraditionalModeFeature.CountSeconds, 5, 60),

                // 可选项：剩余 30 秒提前结束，避开客户端最后 30 秒的项圈警报闪烁。
                LobbySettingItem.Toggle("traditional_end_at_30", "倒计时 30 秒时提前结束",
                    () => TraditionalModeFeature.EndAtThirty),

                // 黑找阶段：白方真人变幽灵，原 Player 继承为 dummy 空壳。
                LobbySettingItem.Toggle("traditional_shell", "黑找阶段白方空壳旁观",
                    () => TraditionalModeFeature.ShellSpectator),

                // 首刀保护：段 [FirstDeathProtect].ProtectEnabled。
                // 上一局第一个死亡者，在本局有人死亡之前不会被杀（服务端吞刀 + 失败音效 + 提示攻击者）。
                // 它属于"基本"级设置 —— 决定这一局怎么玩，且改动了不会破坏机制。
                // 改后即时生效（每次出刀都读它），无需重启。
                LobbySettingItem.Toggle("first_death_protect", "启用首刀保护",
                    () => FirstDeathProtectFeature.ProtectEnabled),

                // 开局直接发刀：段 [WeaponGrant].GiveAtStart。
                // 与"自行跑刀"互斥；在 GameRoom.StartSurvive 之后延迟 GrantDelayMs 毫秒发刀。
                LobbySettingItem.Toggle("weapon_grant", "启用开局发刀", () => WeaponGrantFeature.GiveAtStart),

                // 公开黑方身份（角色名 + 玩家昵称）：段 [Broadcast].RevealBlackOnKnife。
                // 注意：这不是播报总开关（那是 [Broadcast].AnnounceEnabled），
                // 只控制"是否把黑方身份通告出去"。
                // ⚠ 显示文字曾写作"黑幕"（把 Dark 与 Black 搞混）—— 本功能实际公开的是**黑方**，
                //   已按房主口径改为"黑方"。**键名 `reveal_black` 不动**（改了会让旧 cfg 失效）。
                LobbySettingItem.Toggle("reveal_black", "启用自动通告黑方", () => BroadcastFeature.RevealBlackOnKnife),

                // 结束时播放回放：段 [EndReplay].PlayOnEnd。
                // 对局结束时（因刀杀死亡的人数超过白方阈值）在结算前为所有人播一段回放：
                // 黑方拿刀 → 每次刀杀 → 最后时段各存活者的行动。窗口长度由 [EndReplay] 的
                // *BeforeSec/*AfterSec 配置。热开关，改后即时生效。
                LobbySettingItem.Toggle("end_replay", "结束时播放回放", () => ReplayFeature.PlayOnEnd),

                // 黑方袭击加时量：段 [KillTimeBonus].BonusSeconds（默认 **30** 秒）。
                // 黑方每刀杀一人，给倒计时增加这么多秒（0 = 关闭本效果）。
                // 它挂在 `Player.OnDeadMurder`（"被黑方刀杀"的专属路径），所以项圈自爆/自杀不计入。
                // 设置页只暴露 **0~60** 的常用区间；配置项自身仍允许更大值（高级用户可直接改 .cfg）。
                LobbySettingItem.Slider("kill_time_bonus", "黑方袭击加时量（秒）",
                    () => KillTimeBonusFeature.BonusSeconds, 0, 60));
        }
    }
}
