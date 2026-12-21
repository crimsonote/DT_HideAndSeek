using System.Text;
using HideAndSeek.Core;

namespace HideAndSeek.Features.LanguageCommand
{
    /// <summary>
    /// 聊天 <c>/lang</c> 命令：跨模组语言表的最小聊天入口。
    ///
    /// 只支持三条：
    /// <list type="bullet">
    /// <item><c>/lang</c>：查看自己的语言与房间语言；</item>
    /// <item><c>/lang &lt;语言&gt;</c>：设置自己的语言；</item>
    /// <item><c>/lang set &lt;玩家&gt; &lt;语言&gt;</c>：房主调整他人的语言。</item>
    /// </list>
    /// 其余子命令（clear / list / room / reload / cd / hs …）在聊天里回「未知子命令」，
    /// 并指向 <c>/lang help</c>：聊天框一条消息最多渲染 3 行，完整子命令在 WebUI 的 /lang。
    ///
    /// 语言表本身在 <see cref="LanguageBridge"/>，代码映射在 <see cref="LanguageCodes"/>；
    /// 本功能只负责聊天入口与回执，不改变任何玩法规则。
    /// </summary>
    [PatchFeature(
        section: "LanguageCommand",
        description: "聊天 /lang：查看自己的语言与房间语言、设置自己的语言、房主调整他人语言；其余子命令提示未知并指向 /lang help。",
        defaultEnabled: true,
        side: FeatureSide.Host)]
    internal static partial class LanguageCommandFeature
    {
        /// <summary>共享语言表里本模组的名字，也是去重 token 的归属者。</summary>
        private const string ModId = "HideAndSeek";

        /// <summary>聊天命令前缀。匹配不区分大小写，但必须是整词（/language 不算）。</summary>
        private const string CommandName = "/lang";

        /// <summary>用法回执：文案在语言表里，按玩家语言取。</summary>
        private static string Usage(int playerId) => LanguageText.T(playerId, "lang.usage");

        /// <summary>把语言代码转成「显示名（代码）」；未登记时原样返回。</summary>
        private static string Describe(int playerId, string code)
        {
            var info = LanguageCodes.Find(code);
            return info == null
                ? code
                : LanguageText.T(playerId, "lang.describe", info.Display, info.Code);
        }

        /// <summary>已登记语言的紧凑清单，每行最多 3 项，避免回执超过聊天框的 3 行上限。</summary>
        private static string SupportedCodes(int playerId)
        {
            var sb = new StringBuilder(LanguageText.T(playerId, "lang.supported"));
            int perLine = 0;
            foreach (var info in LanguageCodes.All)
            {
                if (perLine == 3)
                {
                    sb.Append('\n');
                    perLine = 0;
                }
                if (perLine > 0)
                    sb.Append(LanguageText.T(playerId, "lang.separator"));

                sb.Append(info.Code).Append('=').Append(info.Display);
                perLine++;
            }
            return sb.ToString();
        }
    }
}
