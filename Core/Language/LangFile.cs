using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;

namespace HideAndSeek.Core
{
    /// <summary>
    /// 一份语言 JSON 文件。
    /// </summary>
    /// <remarks>
    /// <para>格式（version 必须是 <see cref="SupportedVersion"/>）：</para>
    /// <code>
    /// { "version": 1, "language": "zh", "entries": { "键": "文本" } }
    /// </code>
    /// <para>
    /// 容错口径与需求一致：<b>版本不是 1、根不是对象、entries 不是对象、JSON 非法</b>都整份跳过并记 Warning；
    /// 单条 entry 的值不是字符串或是空字符串时只跳过那一条（空值等于没有翻译，交给缺列回退）。
    /// </para>
    /// <para>
    /// 解析用 Newtonsoft.Json（BepInEx / 游戏自带，csproj 引用但不随插件复制）。
    /// 重复键由 JSON 库按"后者覆盖"处理；重复键的静态检查在 <c>tools/check-language.ps1</c>。
    /// </para>
    /// </remarks>
    internal sealed class LangFile
    {
        /// <summary>支持的格式版本。</summary>
        public const int SupportedVersion = 1;

        /// <summary>文件路径（日志与排查用）。</summary>
        public string Source;

        /// <summary>这份文件声明的语言代码（已规范化；无法识别时保留原文）。</summary>
        public string Language;

        /// <summary>键 → 文本。键区分大小写，与代码里的字面量一致。</summary>
        public Dictionary<string, string> Entries;

        /// <summary>
        /// 读取并校验一份语言文件；任何结构性问题都返回 null（已记日志）。
        /// </summary>
        public static LangFile TryLoad(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return null;

            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[HS] 语言文件读取失败，已跳过 {path}：{ex.Message}");
                return null;
            }

            JObject root;
            try
            {
                root = JObject.Parse(text);
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning($"[HS] 语言文件不是合法 JSON，已跳过 {path}：{ex.Message}");
                return null;
            }

            if (!HasSupportedVersion(root))
            {
                Plugin.Log.LogWarning($"[HS] 语言文件版本不受支持（需要 {SupportedVersion}），已跳过 {path}。");
                return null;
            }

            string language = (root["language"] as JValue)?.Value as string;
            if (string.IsNullOrWhiteSpace(language))
            {
                // 格式要求的字段缺失时不猜内容，只按文件名兜底并提示。
                language = Path.GetFileNameWithoutExtension(path);
                Plugin.Log.LogWarning($"[HS] 语言文件缺少 language 字段，按文件名当作「{language}」：{path}");
            }

            language = LanguageCodes.Normalize(language) ?? language.Trim();

            var entriesToken = root["entries"] as JObject;
            if (entriesToken == null)
            {
                Plugin.Log.LogWarning($"[HS] 语言文件缺少 entries 对象，已跳过 {path}。");
                return null;
            }

            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            int badType = 0;
            int empty = 0;
            foreach (var property in entriesToken.Properties())
            {
                if (property.Value.Type != JTokenType.String)
                {
                    badType++;
                    continue;
                }

                string value = (string)property.Value;
                if (string.IsNullOrEmpty(value))
                {
                    empty++;
                    continue;
                }

                entries[property.Name] = value;
            }

            if (badType > 0)
                Plugin.Log.LogWarning($"[HS] 语言文件有 {badType} 条值不是字符串，已忽略：{path}");
            if (empty > 0)
                Plugin.Log.LogWarning($"[HS] 语言文件有 {empty} 条空文本，已忽略：{path}");

            return new LangFile
            {
                Source = path,
                Language = language,
                Entries = entries,
            };
        }

        /// <summary>version 必须是整数 1。字符串 "1"、小数、缺失都算不支持。</summary>
        private static bool HasSupportedVersion(JObject root)
        {
            JToken version = root["version"];
            if (version == null || version.Type != JTokenType.Integer)
                return false;

            try
            {
                return version.Value<int>() == SupportedVersion;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
