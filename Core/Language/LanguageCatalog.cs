using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;

namespace HideAndSeek.Core
{
    /// <summary>
    /// 多语言文本目录：把内置默认、插件自带的语言文件、用户覆盖与 custom 覆盖合并成
    /// 「语言代码 → 键 → 文本」三层查找表。
    /// </summary>
    /// <remarks>
    /// <para>覆盖顺序（后者覆盖前者）：</para>
    /// <list type="number">
    /// <item>内置默认：本类里的最小表（只放 /lang 自己的文案，保证没有任何文件也能用）；</item>
    /// <item>插件目录 <c>lang/&lt;code&gt;.json</c>：随插件发布的 zh.json / en.json（csproj 复制到输出目录）；</item>
    /// <item><c>BepInEx/config/HideAndSeek/lang/&lt;code&gt;.json</c>：用户自己的覆盖；</item>
    /// <item><c>.../lang/custom/*.json</c>：按文件名排序，后者覆盖前者。插件目录与配置目录下的
    ///       custom 目录都会读，配置目录的最后生效（用户手改的压过插件自带的）。</item>
    /// </list>
    /// <para>
    /// 一行 JSON 可以只放某一种语言的片段；同一个键在更后面的文件里出现就覆盖。
    /// 所有文件只在第一次使用时读一次（<see cref="Reload"/> 可清掉缓存）。
    /// </para>
    /// <para>
    /// 查找回退：请求的语言 → 它的基础语言（<c>zh-TW</c> → <c>zh</c>）→ 中文（源文）→ 英文 → null。
    /// 调用方（<see cref="LanguageText"/>）在 null 时给出 <c>[missing:键]</c>。
    /// </para>
    /// </remarks>
    internal static class LanguageCatalog
    {
        private static readonly object Gate = new object();

        /// <summary>语言代码 → 键 → 文本。加载完成后只读。volatile 供无锁快路径读取。</summary>
        private static volatile Dictionary<string, Dictionary<string, string>> _tables;

        /// <summary>
        /// 清掉已加载的表；下一次查询重新读文件。
        /// </summary>
        public static void Reload()
        {
            lock (Gate)
                _tables = null;
        }

        /// <summary>当前已加载的语言代码（排序后），供命令与排查使用。</summary>
        public static IReadOnlyList<string> Languages
        {
            get
            {
                var tables = EnsureLoaded();
                var list = new List<string>(tables.Keys);
                list.Sort(StringComparer.OrdinalIgnoreCase);
                return list;
            }
        }

        /// <summary>
        /// 按语言取一条文本；找不到返回 null（不在这里拼 missing 标记）。
        /// </summary>
        public static string Get(string language, string key)
        {
            if (string.IsNullOrEmpty(key))
                return null;

            var tables = EnsureLoaded();
            foreach (string code in Candidates(language))
            {
                if (tables.TryGetValue(code, out var table)
                    && table.TryGetValue(key, out string text)
                    && !string.IsNullOrEmpty(text))
                {
                    return text;
                }
            }

            return null;
        }

        /// <summary>
        /// 查找顺序：请求的语言 → 基础语言（<c>zh-TW</c> → <c>zh</c>）→ 中文（源文）→ 英文。
        /// 去重后返回，语言为空时从中文开始。
        /// </summary>
        private static List<string> Candidates(string language)
        {
            var list = new List<string>(4);
            string code = LanguageCodes.Normalize(language) ?? (language ?? "").Trim();
            if (code.Length > 0)
            {
                list.Add(code);
                int dash = code.IndexOf('-');
                if (dash > 0)
                    list.Add(code.Substring(0, dash));
            }

            AddCandidate(list, "zh");
            AddCandidate(list, "en");
            return list;
        }

        private static void AddCandidate(List<string> list, string code)
        {
            foreach (string existing in list)
            {
                if (string.Equals(existing, code, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            list.Add(code);
        }

        /// <summary>
        /// 加载一次全部语言文件。并发调用安全：只有一个线程真正读盘，其余等锁。
        /// </summary>
        private static Dictionary<string, Dictionary<string, string>> EnsureLoaded()
        {
            var tables = _tables;
            if (tables != null)
                return tables;

            lock (Gate)
            {
                if (_tables != null)
                    return _tables;

                tables = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                Apply(tables, "zh", BuiltinZh);
                Apply(tables, "en", BuiltinEn);

                int files = 0;
                foreach (string path in EnumerateFiles())
                {
                    LangFile file = LangFile.TryLoad(path);
                    if (file == null)
                        continue;

                    Apply(tables, file.Language, file.Entries);
                    files++;
                }

                Plugin.Log.LogInfo($"[HS] 语言表：内置 + {files} 个文件，共 {tables.Count} 种语言。");
                _tables = tables;
                return tables;
            }
        }

        /// <summary>
        /// 按覆盖顺序列出所有语言文件。目录不存在时自然为空。
        /// </summary>
        private static IEnumerable<string> EnumerateFiles()
        {
            string configLang = Path.Combine(Paths.ConfigPath, "HideAndSeek", "lang");
            string pluginLang = Path.Combine(PluginDirectory(), "lang", "HideAndSeek");

            // ① 插件自带的 <code>.json
            foreach (string path in SortedJson(pluginLang))
                yield return path;

            // ② 用户覆盖的 <code>.json
            foreach (string path in SortedJson(configLang))
                yield return path;

            // ③ custom：按文件名排序，后面的覆盖前面的。配置目录最后读，
            //    保证用户手改的文件压过插件自带的 custom。
            foreach (string path in SortedJson(Path.Combine(pluginLang, "custom")))
                yield return path;
            foreach (string path in SortedJson(Path.Combine(configLang, "custom")))
                yield return path;
        }

        /// <summary>目录下的 *.json，按文件名（Ordinal）排序；目录不存在返回空。</summary>
        private static List<string> SortedJson(string directory)
        {
            var list = new List<string>();
            try
            {
                if (Directory.Exists(directory))
                    list.AddRange(Directory.GetFiles(directory, "*.json", SearchOption.TopDirectoryOnly));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[HS] 语言目录读取失败 {directory}：{ex.Message}");
            }

            list.Sort(StringComparer.Ordinal);
            return list;
        }

        /// <summary>插件 DLL 所在目录；取不到时退回 BepInEx 的 plugins 目录。</summary>
        private static string PluginDirectory()
        {
            try
            {
                string location = typeof(LanguageCatalog).Assembly.Location;
                if (!string.IsNullOrEmpty(location))
                    return Path.GetDirectoryName(location);
            }
            catch (Exception)
            {
                // 某些 Mono 环境下 Location 会抛异常；退回 plugins 目录即可。
            }

            return Paths.PluginPath;
        }

        /// <summary>把一份表合并进总表：同一个键以后者为准。</summary>
        private static void Apply(Dictionary<string, Dictionary<string, string>> tables,
                                  string language, Dictionary<string, string> entries)
        {
            if (string.IsNullOrEmpty(language) || entries == null)
                return;

            string code = LanguageCodes.Normalize(language) ?? language.Trim();
            if (code.Length == 0)
                return;

            if (!tables.TryGetValue(code, out var table))
            {
                table = new Dictionary<string, string>(StringComparer.Ordinal);
                tables[code] = table;
            }

            foreach (var pair in entries)
            {
                if (!string.IsNullOrEmpty(pair.Key) && !string.IsNullOrEmpty(pair.Value))
                    table[pair.Key] = pair.Value;
            }
        }

        // ── 内置最小表 ────────────────────────────────────────────────────
        // 只放 /lang 自己的文案：没有 zh.json / en.json 时它仍然完整可用。
        // 每个键都同时出现在随插件发布的两个 JSON 里；JSON 覆盖这里，两边应当一致。
        // ⚠ 中文是源文：回退链是「请求语言 → 基础语言 → 中文 → 英文」，
        //   所以 BuiltinZh 必须覆盖全部内置键，否则没有 zh.json 时会掉到英文。

        private static readonly Dictionary<string, string> BuiltinZh = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lang.usage"] = "用法：/lang、/lang <语言>、/lang set <玩家> <语言>、/lang help",
            ["lang.help"] = "【/lang 帮助】\n/lang：查看自己的语言与房间语言\n/lang <语言>：设置自己的语言\n/lang set <玩家> <语言>：房主调整他人的语言\n/lang help：显示这份帮助",
            ["lang.unknown_subcommand"] = "未知子命令：{0}。用法见 /lang help。",
            ["lang.unknown"] = "无法识别的语言「{0}」。\n{1}",
            ["lang.self_set"] = "已把自己的语言设为 {0}（{1}）。",
            ["lang.set_usage"] = "用法：/lang set <玩家> <语言>",
            ["lang.host_only"] = "只有房主可以调整他人的语言。",
            ["lang.player_not_found"] = "找不到玩家「{0}」（可写玩家编号或名字）。",
            ["lang.set_done"] = "已将 {0}（#{1}）的语言设为 {2}（{3}）。",
            ["lang.not_set"] = "未设置（跟随房间）",
            ["lang.unknown_room"] = "未知",
            ["lang.status"] = "你的语言：{0}\n房间语言：{1}",
            ["lang.supported"] = "可用语言：",
            ["lang.describe"] = "{0}（{1}）",
            ["lang.separator"] = "、",
        };

        private static readonly Dictionary<string, string> BuiltinEn = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lang.usage"] = "Usage: /lang, /lang <language>, /lang set <player> <language>, /lang help",
            ["lang.help"] = "[/lang help]\n/lang: show your language and the room language\n/lang <language>: set your own language\n/lang set <player> <language>: host changes another player's language\n/lang help: show this help",
            ["lang.unknown_subcommand"] = "Unknown subcommand: {0}. See /lang help for usage.",
            ["lang.unknown"] = "Unrecognized language \"{0}\".\n{1}",
            ["lang.self_set"] = "Your language is now {0} ({1}).",
            ["lang.set_usage"] = "Usage: /lang set <player> <language>",
            ["lang.host_only"] = "Only the host can change other players' languages.",
            ["lang.player_not_found"] = "Player \"{0}\" not found (use a player number or name).",
            ["lang.set_done"] = "Set {0}'s (#{1}) language to {2} ({3}).",
            ["lang.not_set"] = "not set (follows room)",
            ["lang.unknown_room"] = "unknown",
            ["lang.status"] = "Your language: {0}\nRoom language: {1}",
            ["lang.supported"] = "Available languages: ",
            ["lang.describe"] = "{0} ({1})",
            ["lang.separator"] = ", ",
        };
    }
}
