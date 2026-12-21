using DummyClient;
using HarmonyLib;
using Protocol;
using Server.Game;
using HideAndSeek.Core;
using GamePlayer = Server.Game.Player;

namespace HideAndSeek.Features.LanguageCommand
{
    /// <summary>
    /// 聊天 /lang 的钩子与执行。
    ///
    /// 为什么挂在 <see cref="HostPacketHandler.Handle_C_CHAT_MESSAGE"/>：
    /// 它是服务端收取聊天包的唯一入口，包里有发送者（<c>HostPeerSession.Player</c>）、
    /// 频道（NormalChat / DeviceChat / SecretChat）与设备 id，回执可以原路返回。
    /// Prefix 在 room.Push 之前解析，命中后先把去重 token 认领下来，再把真正的操作排进主线程队列。
    /// </summary>
    internal static partial class LanguageCommandFeature
    {
        /// <summary>聊天入口钩子。</summary>
        [HarmonyPatch(typeof(HostPacketHandler), nameof(HostPacketHandler.Handle_C_CHAT_MESSAGE))]
        internal static class ChatLanguageHook
        {
            /// <summary>
            /// 拦截 /lang。返回 false 表示吞掉该聊天（不当普通聊天广播）。
            /// </summary>
            /// <remarks>
            /// 与 <c>CommandFeature.ChatMessageHook</c>（<c>Priority.First</c>）、DT_Tools 的
            /// <c>LanguageChat</c> 聊天入口及 <c>ForceRinPick.Patch.Chat</c> 同点。
            /// 这里用 <c>First + 1</c> 钉在最前：旧版 Harmony（&lt;2.2）在首个返回 false 的
            /// Prefix 后不再执行其它 Prefix，若本钩子后跑，/lang 会被命令系统静默吞掉、
            /// 永远轮不到我们；钉在最前对两种语义都安全。
            /// 跨模组去重仍以 token 为准，不依赖这个优先级。
            /// </remarks>
            [HarmonyPriority(Priority.First + 1)]
            [HarmonyPrefix]
            private static bool Prefix(IPacketSink session, Packet packet)
            {
                Diagnostics.Hit("LanguageCommand");

                try
                {
                    var msg = packet?.Pkt as C_CHAT_MESSAGE;
                    if (msg == null)
                        return true;

                    string raw = msg.Text ?? "";
                    string text = raw.Trim();
                    if (!IsLanguageCommand(text))
                        return true;

                    // 发送者解析与服务端原方法一致：session 强转 HostPeerSession，再取 Player。
                    var peer = session as HostPeerSession;
                    var player = peer?.Player;
                    var room = GameRoom.Instance;
                    if (player == null || room == null)
                        return true;

                    int playerId = PlayerId(player);

                    // 去重 token 与 DT_Tools / ClueDetail 共用同一约定：
                    // 同一个「玩家 id + 原文」在 30 秒内只允许一个模组认领。
                    // 别的模组先认领时让路（返回 true，不吞消息），交给它处理。
                    if (!LanguageBridge.TryClaim($"{playerId}:{raw}", ModId))
                        return true;

                    EChatType type = msg.Type;
                    int deviceId = msg.DeviceId;
                    string body = text.Substring(CommandName.Length).Trim();

                    // 与命令系统相同：真正的游戏操作排进房间队列，在主线程执行。
                    room.Push(delegate { Execute(room, player, body, type, deviceId); });
                    return false;
                }
                catch (global::System.Exception ex)
                {
                    Plugin.Log.LogWarning($"[HS] /lang：解析失败 — {ex.Message}");
                    return true;
                }
            }
        }

        /// <summary>是否是 /lang 命令。必须是整词：/language 不算。</summary>
        private static bool IsLanguageCommand(string text)
        {
            if (!text.StartsWith(CommandName, global::System.StringComparison.OrdinalIgnoreCase))
                return false;
            return text.Length == CommandName.Length || char.IsWhiteSpace(text[CommandName.Length]);
        }

        /// <summary>在主线程执行一条 /lang。<paramref name="body"/> 是命令名之后的原文。</summary>
        private static void Execute(GameRoom room, GamePlayer player, string body,
                                    EChatType type, int deviceId)
        {
            string[] parts = (body ?? "").Split(
                new[] { ' ', '\t' },
                global::System.StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 0)
            {
                ShowStatus(player, type, deviceId);
                return;
            }

            string sub = parts[0].ToLowerInvariant();
            if (sub == "set")
            {
                HandleSet(room, player, parts, type, deviceId);
                return;
            }

            if (sub == "help" || sub == "?")
            {
                Reply(player, type, deviceId, Usage);
                return;
            }

            if (IsWebUiOnlySubcommand(sub))
            {
                // 与 DT_Tools 的聊天入口同一口径：聊天里只做最小集合，完整子命令在 WebUI。
                Reply(player, type, deviceId, LanguageText.T(PlayerId(player),
                    "请使用 WebUI 命令 /lang ...",
                    "Use the WebUI console for /lang ..."));
                return;
            }

            if (parts.Length > 1)
            {
                Reply(player, type, deviceId, Usage);
                return;
            }

            var info = LanguageCodes.Find(parts[0]);
            if (info == null)
            {
                Reply(player, type, deviceId, LanguageText.T(PlayerId(player),
                    $"无法识别的语言「{parts[0]}」。\n{SupportedCodes()}",
                    $"Unrecognized language \"{parts[0]}\". Use /lang help to see available languages."));
                return;
            }

            LanguageBridge.Set(PlayerId(player), info.Code, LanguageBridge.SourceSelf);
            Reply(player, type, deviceId, LanguageText.T(PlayerId(player),
                $"已把自己的语言设为 {info.Display}（{info.Code}）。",
                $"Your language is now {info.Display} ({info.Code})."));
        }

        /// <summary>处理 /lang set &lt;玩家&gt; &lt;语言&gt;。仅房主可用。</summary>
        private static void HandleSet(GameRoom room, GamePlayer player, string[] parts,
                                      EChatType type, int deviceId)
        {
            if (parts.Length < 3)
            {
                Reply(player, type, deviceId, LanguageText.T(PlayerId(player),
                    "用法：/lang set <玩家> <语言>",
                    "Usage: /lang set <player> <language>"));
                return;
            }

            if (!IsHostPlayer(room, player))
            {
                Reply(player, type, deviceId, LanguageText.T(PlayerId(player),
                    "只有房主可以调整他人的语言。",
                    "Only the host can change other players' languages."));
                return;
            }

            var target = FindPlayer(room, parts[1]);
            if (target == null)
            {
                Reply(player, type, deviceId, LanguageText.T(PlayerId(player),
                    $"找不到玩家「{parts[1]}」（可写玩家编号或名字）。",
                    $"Player \"{parts[1]}\" not found (use a player number or name)."));
                return;
            }

            var info = LanguageCodes.Find(parts[2]);
            if (info == null)
            {
                Reply(player, type, deviceId, LanguageText.T(PlayerId(player),
                    $"无法识别的语言「{parts[2]}」。\n{SupportedCodes()}",
                    $"Unrecognized language \"{parts[2]}\". Use /lang help to see available languages."));
                return;
            }

            LanguageBridge.Set(PlayerId(target), info.Code, LanguageBridge.SourceManual);
            Reply(player, type, deviceId, LanguageText.T(PlayerId(player),
                $"已将 {target.Name}（#{PlayerId(target)}）的语言设为 {info.Display}（{info.Code}）。",
                $"Set {target.Name}'s (#{PlayerId(target)}) language to {info.Display} ({info.Code})."));
        }

        /// <summary>显示自己的语言与房间语言。</summary>
        private static void ShowStatus(GamePlayer player, EChatType type, int deviceId)
        {
            int playerId = PlayerId(player);
            string own = LanguageBridge.Get(playerId);
            string ownText = string.IsNullOrEmpty(own)
                ? LanguageText.T(playerId, "未设置（跟随房间）", "not set (follows room)")
                : Describe(own);
            string room = RoomLanguage;
            string roomText = room == null
                ? LanguageText.T(playerId, "未知", "unknown")
                : Describe(room);
            Reply(player, type, deviceId, LanguageText.T(playerId,
                $"你的语言：{ownText}\n房间语言：{roomText}",
                $"Your language: {ownText}\nRoom language: {roomText}"));
        }

        /// <summary>聊天里不实现、只指路 WebUI 的子命令。</summary>
        private static bool IsWebUiOnlySubcommand(string sub)
        {
            switch (sub)
            {
                case "clear":
                case "list":
                case "room":
                case "reload":
                case "cd":
                case "hs":
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// 读原版房间语言（Steam 大厅数据键 lang，值是显示名），规范化为内部代码；取不到返回 null。
        /// 与 RoomNameFeature 一样用反射访问 Steamworks，不为一次读取引入程序集依赖。
        /// </summary>
        private static string RoomLanguage
        {
            get
            {
                try
                {
                    var net = Managers.Network;
                    if (net == null)
                        return null;

                    object lobby = Traverse.Create(net).Property("Lobby").GetValue();
                    if (lobby == null)
                        return null;

                    object lobbyId = Traverse.Create(lobby).Property("LobbyId").GetValue();
                    if (lobbyId == null)
                        return null;

                    var steam = AccessTools.TypeByName("Steamworks.SteamMatchmaking");
                    var get = steam == null
                        ? null
                        : AccessTools.Method(steam, "GetLobbyData",
                            new[] { lobbyId.GetType(), typeof(string) });
                    if (get == null)
                        return null;

                    string raw = get.Invoke(null, new object[] { lobbyId, "lang" }) as string;
                    if (string.IsNullOrEmpty(raw)
                        || string.Equals(raw, "ANY", global::System.StringComparison.OrdinalIgnoreCase))
                        return null;

                    return LanguageCodes.Normalize(raw);
                }
                catch (global::System.Exception ex)
                {
                    Plugin.Log.LogWarning($"[HS] /lang：读取房间语言失败 — {ex.Message}");
                    return null;
                }
            }
        }

        /// <summary>按玩家编号或名字找人。名字先精确匹配，再接受唯一前缀。</summary>
        private static GamePlayer FindPlayer(GameRoom room, string key)
        {
            var players = room?.Players;
            if (players == null || string.IsNullOrEmpty(key))
                return null;

            if (int.TryParse(key, out int id))
            {
                foreach (var p in players)
                {
                    if (p != null && PlayerId(p) == id)
                        return p;
                }
                return null;
            }

            GamePlayer prefix = null;
            int prefixCount = 0;
            foreach (var p in players)
            {
                if (p == null)
                    continue;

                string name = p.Name ?? "";
                if (string.Equals(name, key, global::System.StringComparison.OrdinalIgnoreCase))
                    return p;
                if (name.StartsWith(key, global::System.StringComparison.OrdinalIgnoreCase))
                {
                    prefix = p;
                    prefixCount++;
                }
            }
            return prefixCount == 1 ? prefix : null;
        }

        /// <summary>发送者是否是房主本人。GameRoom.Host 是服务端登记的房主玩家。</summary>
        private static bool IsHostPlayer(GameRoom room, GamePlayer player)
        {
            var host = room?.Host;
            if (host?.PublicInfo == null || player?.PublicInfo == null)
                return false;
            return host.PublicInfo.PlayerId == player.PublicInfo.PlayerId;
        }

        private static int PlayerId(GamePlayer player) => player?.PublicInfo?.PlayerId ?? 0;

        /// <summary>
        /// 按命令来源的频道回执给本人。与 CommandFeature.Reply 同构：
        /// 密聊回 SecretChat；带设备 id 的回 DeviceChat；其余回 NormalChat。
        /// 逐行发送：客户端一条消息最多渲染 3 行，而这里每行都很短，分行最安全。
        /// </summary>
        private static void Reply(GamePlayer player, EChatType type, int deviceId, string text)
        {
            if (player?.Session == null || string.IsNullOrEmpty(text))
                return;

            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            foreach (string line in lines)
            {
                if (string.IsNullOrEmpty(line))
                    continue;

                try
                {
                    player.Session.Send(new S_CHAT_MESSAGE
                    {
                        Type = type,
                        DeviceId = deviceId,
                        Text = line,
                        PlayerId = PlayerId(player),
                        Time = (int)(TimeManager.Instance?.SurviveTime ?? 0f),
                        IsDead = false
                    });
                }
                catch (global::System.Exception ex)
                {
                    Plugin.Log.LogWarning($"[HS] /lang：回执发送失败 — {ex.Message}");
                    return;
                }
            }
        }
    }
}
