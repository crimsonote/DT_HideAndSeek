namespace HideAndSeek.Core
{
    /// <summary>
    /// 命令与提示文本的最小本地化入口：按语言在中文、英文两列之间取一条。
    /// </summary>
    /// <remarks>
    /// <para>这是雏形：游戏支持 9 种语言（见 <see cref="LanguageCodes"/>），现在只按
    /// 「中文 / 其它」二分 —— <c>zh</c> 与 <c>zh-TW</c> 取中文列，其余语言取英文列。
    /// 以后要细分时，只需在 <see cref="T(string, string, string)"/> 里加列，调用点不用改。</para>
    /// <para>语言无法识别（未登记、空值、别名也解析不了）时返回英文列，不抛异常。</para>
    /// <para>后续逐功能迁移：现有功能的文案仍以中文硬编码为主，需要时逐个改用本类；
    /// 目前只有 <c>/lang</c> 命令的回执作为使用方示例。</para>
    /// </remarks>
    internal static class LanguageText
    {
        /// <summary>按玩家登记的语言取文本；玩家没有登记时按无法识别处理（英文）。</summary>
        public static string T(int playerId, string zh, string en)
        {
            return T(LanguageBridge.Get(playerId), zh, en);
        }

        /// <summary>
        /// 按已知语言取文本。<paramref name="lang"/> 接受代码、枚举名、显示名或别名
        /// （统一经 <see cref="LanguageCodes.Normalize"/>）；中文列只覆盖 <c>zh</c> 与 <c>zh-TW</c>。
        /// </summary>
        public static string T(string lang, string zh, string en)
        {
            string code = LanguageCodes.Normalize(lang);
            if (code == "zh" || code == "zh-TW")
                return zh;
            return en;
        }
    }
}
