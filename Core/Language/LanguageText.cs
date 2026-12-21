using System;
using System.Globalization;
using HarmonyLib;

namespace HideAndSeek.Core
{
    /// <summary>
    /// 命令与提示文本的本地化入口：按玩家语言从 <see cref="LanguageCatalog"/> 取文本。
    /// </summary>
    /// <remarks>
    /// <para>语言解析顺序：共享表里该玩家登记的语言（<see cref="LanguageBridge.Get"/>）→
    /// 原版房间语言（Steam 大厅数据键 <c>lang</c>）→ 房主本机语言（<c>Managers.Language</c>）→ 英文。</para>
    /// <para>文本回退由 <see cref="LanguageCatalog.Get"/> 负责：请求的语言 → 基础语言 →
    /// 中文（源文）→ 英文 → <c>[missing:键]</c>。</para>
    /// <para>占位符：带 <c>args</c> 时按 <see cref="string.Format(IFormatProvider, string, object[])"/>
    /// 填 <c>{0}</c>、<c>{1}</c>；格式串不合法（例如文本里本来就是 <c>{name}</c> 这种命名占位）
    /// 时原样返回，不抛异常。</para>
    /// <para>富文本（<c>&lt;color=…&gt;</c>）原样透传，不做转义或剥离；需要按显示宽度折行的调用方
    /// 要自己跳过标签（见 <c>CommandFeature.WrapByWidth</c>）。</para>
    /// </remarks>
    internal static class LanguageText
    {
        /// <summary>缺失标记的前缀。调用方可用 <see cref="IsMissing"/> 判断。</summary>
        private const string MissingPrefix = "[missing:";

        /// <summary>房间语言读取失败只提醒一次，避免每条回执都刷一行 Warning。</summary>
        private static bool _roomLanguageWarned;

        /// <summary>按玩家语言取文本并填 <c>{0}</c> 占位符。</summary>
        public static string T(int playerId, string key, params object[] args)
        {
            return Format(LanguageCatalog.Get(Resolve(playerId), key), key, args);
        }

        /// <summary>按已知语言取文本并填 <c>{0}</c> 占位符。</summary>
        public static string T(string language, string key, params object[] args)
        {
            return Format(LanguageCatalog.Get(language, key), key, args);
        }

        /// <summary>是否是「缺列」标记。</summary>
        public static bool IsMissing(string text)
        {
            return text != null && text.StartsWith(MissingPrefix, StringComparison.Ordinal);
        }

        private static string Format(string text, string key, object[] args)
        {
            if (string.IsNullOrEmpty(text))
                return MissingPrefix + key + "]";

            if (args == null || args.Length == 0)
                return text;

            try
            {
                return string.Format(CultureInfo.InvariantCulture, text, args);
            }
            catch (FormatException)
            {
                // 文本里还有 {name} 这类命名占位：交给调用方自行替换。
                return text;
            }
        }

        /// <summary>
        /// 玩家实际使用的语言代码：本人登记 → 房间语言 → 房主本机语言 → 英文。
        /// 返回值总是已规范化的代码（未登记的语言退化为原字符串）。
        /// </summary>
        public static string Resolve(int playerId)
        {
            string code = LanguageCodes.Normalize(LanguageBridge.Get(playerId));
            if (!string.IsNullOrEmpty(code))
                return code;

            code = RoomLanguage;
            if (!string.IsNullOrEmpty(code))
                return code;

            return HostLanguage ?? "en";
        }

        /// <summary>
        /// 原版房间语言（Steam 大厅数据键 <c>lang</c>，值是显示名），规范化为内部代码；取不到返回 null。
        /// 与 <c>RoomNameFeature</c> 一样用反射访问 Steamworks，不为一次读取引入程序集依赖。
        /// </summary>
        public static string RoomLanguage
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
                        || string.Equals(raw, "ANY", StringComparison.OrdinalIgnoreCase))
                        return null;

                    return LanguageCodes.Normalize(raw);
                }
                catch (Exception ex)
                {
                    if (!_roomLanguageWarned)
                    {
                        _roomLanguageWarned = true;
                        Plugin.Log.LogWarning($"[HS] 语言：读取房间语言失败（只提示一次）— {ex.Message}");
                    }
                    return null;
                }
            }
        }

        /// <summary>房主本机语言（<c>Managers.Language</c>）对应的内部代码；取不到返回 null。</summary>
        public static string HostLanguage
        {
            get
            {
                try
                {
                    return LanguageCodes.FromELanguage(Managers.Language)?.Code;
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }
    }
}
