using System;
using System.Collections.Generic;

namespace HideAndSeek.Core
{
    /// <summary>
    /// 语言代码目录：以游戏的 <see cref="Define.ELanguage"/> 为唯一来源，补充 ISO 代码与显示名。
    /// </summary>
    /// <remarks>
    /// 运行时枚举 <c>Define.ELanguage</c>，游戏新增语言时自动纳入；静态表只补充代码与显示名。
    /// 未登记的枚举值记一条 Warning 后跳过，所有查询对无法识别的输入返回 null
    /// （调用方按「未知」处理，不猜测、不兜底成枚举名）。
    /// 结果缓存一次，之后只读。
    /// </remarks>
    internal static class LanguageCodes
    {
        /// <summary>一种语言的完整信息。</summary>
        internal sealed class Info
        {
            /// <summary>游戏枚举值。</summary>
            public Define.ELanguage Value;

            /// <summary>枚举名，如 <c>CHS</c>。</summary>
            public string Name;

            /// <summary>ISO 风格代码，如 <c>zh</c>。</summary>
            public string Code;

            /// <summary>显示名，如「简体中文」。</summary>
            public string Display;
        }

        /// <summary>
        /// 静态补充表：与 DT_Tools 的语言表逐项一致，但这里独立维护，不引用它的程序集。
        /// 枚举本身仍是唯一来源 —— 表里没有的枚举值会被跳过并告警。
        /// </summary>
        private static readonly (Define.ELanguage Value, string Code, string Display)[] Known =
        {
            (Define.ELanguage.KOR, "ko", "한국어"),
            (Define.ELanguage.ENG, "en", "English"),
            (Define.ELanguage.JPN, "ja", "日本語"),
            (Define.ELanguage.CHS, "zh", "简体中文"),
            (Define.ELanguage.CHT, "zh-TW", "繁體中文"),
            (Define.ELanguage.RUS, "ru", "Русский"),
            (Define.ELanguage.FRA, "fr", "Français"),
            (Define.ELanguage.ESL, "es", "Español"),
            (Define.ELanguage.PTB, "pt-BR", "Português"),
        };

        /// <summary>常见简称。键不区分大小写，值是 <see cref="Info.Code"/>。</summary>
        private static readonly Dictionary<string, string> Aliases =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["jp"] = "ja",
                ["kr"] = "ko",
                ["cn"] = "zh",
                ["tw"] = "zh-TW",
                ["pt"] = "pt-BR",
            };

        private static List<Info> _all;
        private static Dictionary<string, Info> _lookup;

        /// <summary>游戏支持且已登记的全部语言，顺序与枚举声明一致。</summary>
        public static IReadOnlyList<Info> All
        {
            get
            {
                Ensure();
                return _all;
            }
        }

        /// <summary>按枚举值取语言信息；未登记返回 null。</summary>
        public static Info FromELanguage(Define.ELanguage value)
        {
            Ensure();
            foreach (var info in _all)
            {
                if (info.Value == value)
                    return info;
            }
            return null;
        }

        /// <summary>解析代码、枚举名、显示名或别名；无法识别返回 null。</summary>
        public static Info Find(string text)
        {
            Ensure();
            if (string.IsNullOrWhiteSpace(text))
                return null;

            string key = text.Trim();
            if (_lookup.TryGetValue(key, out var info))
                return info;
            if (Aliases.TryGetValue(key, out string code) && _lookup.TryGetValue(code, out info))
                return info;
            return null;
        }

        /// <summary>规范化成内部代码；无法识别返回 null。</summary>
        public static string Normalize(string text) => Find(text)?.Code;

        private static void Ensure()
        {
            if (_all != null)
                return;

            var all = new List<Info>();
            var lookup = new Dictionary<string, Info>(StringComparer.OrdinalIgnoreCase);

            foreach (Define.ELanguage value in Enum.GetValues(typeof(Define.ELanguage)))
            {
                Info info = null;
                foreach (var known in Known)
                {
                    if (known.Value != value)
                        continue;
                    info = new Info
                    {
                        Value = value,
                        Name = value.ToString(),
                        Code = known.Code,
                        Display = known.Display,
                    };
                    break;
                }

                if (info == null)
                {
                    Plugin.Log.LogWarning($"[HS] 语言 {value} 未登记 ISO 代码，已忽略。");
                    continue;
                }

                all.Add(info);
                lookup[info.Code] = info;
                lookup[info.Name] = info;
                if (!string.IsNullOrEmpty(info.Display))
                    lookup[info.Display] = info;
            }

            foreach (var alias in Aliases)
            {
                if (lookup.TryGetValue(alias.Value, out var target))
                    lookup[alias.Key] = target;
            }

            // 先写 _lookup 再写 _all：Ensure 的守卫看的是 _all，反过来会在并发时暴露半成品。
            _lookup = lookup;
            _all = all;
        }
    }
}
