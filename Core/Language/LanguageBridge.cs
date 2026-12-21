using System;
using System.Collections.Generic;

namespace HideAndSeek.Core
{
    /// <summary>
    /// 跨模组共享的语言表。数据放在 <see cref="AppDomain"/> 数据槽 <c>DT.LanguageHub</c> 里，
    /// 只使用 BCL 类型，因此 DT_Tools / ClueDetail / HideAndSeek 之间不需要互相引用程序集。
    /// </summary>
    /// <remarks>
    /// 约定（与 DT_Tools 的 <c>LanguageHub</c> 同构，本类是独立实现）：
    /// <list type="bullet">
    /// <item>槽值是 <c>Dictionary&lt;string, object&gt;</c>，键为 version / gate / table / changed / handled / providers。</item>
    /// <item>先到者创建，后到者复用；约定版本不匹配时只读，绝不覆盖别人建的表。</item>
    /// <item>所有读写都在 <c>gate</c> 上同步，变更回调在锁外执行。</item>
    /// <item><c>table</c> 每行是 <c>[语言代码, 来源, 更新时刻, SteamId]</c>。</item>
    /// </list>
    /// </remarks>
    internal static class LanguageBridge
    {
        /// <summary>来源：房主用命令指定。</summary>
        public const string SourceManual = "Manual";

        /// <summary>来源：玩家自己设置。</summary>
        public const string SourceSelf = "Self";

        /// <summary>来源：客户端自动上报（暂未启用）。</summary>
        public const string SourceAuto = "Auto";

        /// <summary>来源：原版房间语言。</summary>
        public const string SourceRoom = "Room";

        /// <summary>来源：房主本机语言。</summary>
        public const string SourceHostLocal = "HostLocal";

        /// <summary>来源：配置默认值。</summary>
        public const string SourceDefault = "Default";

        private const string SlotKey = "DT.LanguageHub";
        private const int ContractVersion = 1;
        private const int HandledTtlSeconds = 30;
        private const int HandledCleanupAt = 512;

        /// <summary>初始化锁。Ensure 可能同时被主线程与 HTTP 线程调用。</summary>
        private static readonly object InitGate = new object();

        private static Dictionary<string, object> _hub;
        private static Dictionary<int, string[]> _table;
        private static List<Action<int, string>> _changed;
        private static Dictionary<string, string> _handled;
        private static Dictionary<string, Func<int, string>> _providers;
        private static object _gate;
        private static bool _readOnly;

        /// <summary>是否已接入共享表。</summary>
        public static bool Ready { get; private set; }

        /// <summary>
        /// 取得或创建共享表。失败只影响语言功能，不影响调用方其它逻辑。
        /// </summary>
        public static bool Ensure()
        {
            if (Ready)
                return true;

            lock (InitGate)
            {
                if (Ready)
                    return true;

                try
                {
                    var hub = AppDomain.CurrentDomain.GetData(SlotKey) as Dictionary<string, object>;
                    bool created = false;
                    if (hub == null)
                    {
                        hub = new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            ["version"] = ContractVersion,
                            ["gate"] = new object(),
                            ["table"] = new Dictionary<int, string[]>(),
                            ["changed"] = new List<Action<int, string>>(),
                            ["handled"] = new Dictionary<string, string>(StringComparer.Ordinal),
                            ["providers"] = new Dictionary<string, Func<int, string>>(StringComparer.Ordinal),
                        };
                        AppDomain.CurrentDomain.SetData(SlotKey, hub);
                        created = true;
                    }

                    _hub = hub;
                    int version = hub.TryGetValue("version", out var rawVersion) && rawVersion is int v ? v : 0;
                    _gate = hub.TryGetValue("gate", out var rawGate) ? rawGate as object : null;
                    _table = hub.TryGetValue("table", out var rawTable) ? rawTable as Dictionary<int, string[]> : null;
                    _changed = hub.TryGetValue("changed", out var rawChanged) ? rawChanged as List<Action<int, string>> : null;
                    _handled = hub.TryGetValue("handled", out var rawHandled) ? rawHandled as Dictionary<string, string> : null;
                    _providers = hub.TryGetValue("providers", out var rawProviders) ? rawProviders as Dictionary<string, Func<int, string>> : null;

                    // 刚创建的表必然完整；复用别人的表时，只要版本或结构有一项不符就整表只读。
                    _readOnly = !created && (version != ContractVersion
                                             || _gate == null || _table == null || _changed == null
                                             || _handled == null || _providers == null);

                    // gate 缺失时用本地锁兜底：只读模式下不会再写回共享表。
                    if (_gate == null)
                        _gate = new object();

                    if (_readOnly)
                    {
                        Plugin.Log.LogWarning(
                            $"[HS] 语言共享表：版本 {version} 与约定 {ContractVersion} 不一致或结构缺失，只读使用。");
                    }

                    Ready = true;
                    return true;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[HS] 语言共享表：初始化失败 — {ex.Message}");
                    return false;
                }
            }
        }

        /// <summary>读取玩家登记的语言代码；未登记返回 null。</summary>
        public static string Get(int playerId)
        {
            if (!Ensure())
                return null;

            lock (_gate)
            {
                if (_table == null || !_table.TryGetValue(playerId, out var row) || row == null || row.Length == 0)
                    return null;
                return row[0];
            }
        }

        /// <summary>登记语言；同一玩家覆盖旧值，并通知订阅者（回调在锁外）。</summary>
        public static void Set(int playerId, string code, string source)
        {
            if (!Ensure() || _readOnly || string.IsNullOrEmpty(code))
                return;

            List<Action<int, string>> listeners;
            lock (_gate)
            {
                if (_table == null || _changed == null)
                    return;

                _table[playerId] = new[]
                {
                    code,
                    source ?? "",
                    DateTime.UtcNow.Ticks.ToString(),
                    "",
                };
                listeners = new List<Action<int, string>>(_changed);
            }

            foreach (var listener in listeners)
            {
                try
                {
                    listener(playerId, code);
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogWarning($"[HS] 语言共享表：变更回调失败 — {ex.Message}");
                }
            }
        }

        /// <summary>移除玩家条目。</summary>
        public static void Remove(int playerId)
        {
            if (!Ensure() || _readOnly)
                return;

            lock (_gate)
                _table?.Remove(playerId);
        }

        /// <summary>注册语言来源；同一模组重复注册时后者覆盖。</summary>
        public static void RegisterProvider(string modId, Func<int, string> provider)
        {
            if (!Ensure() || _readOnly || string.IsNullOrEmpty(modId) || provider == null)
                return;

            lock (_gate)
            {
                if (_providers != null)
                    _providers[modId] = provider;
            }
        }

        /// <summary>订阅语言变更；回调在写锁外执行。</summary>
        public static void Subscribe(Action<int, string> handler)
        {
            if (!Ensure() || handler == null)
                return;

            lock (_gate)
                _changed?.Add(handler);
        }

        /// <summary>
        /// 命令去重：同一个 token 只允许一个模组认领，30 秒后过期。
        /// 返回 true 表示可以处理（自己认领，或本来就是这个模组认领的）；
        /// 返回 false 表示别的模组已在处理，调用方应当让路、不要吞消息。
        /// </summary>
        /// <remarks>
        /// 去重记录不属于语言表本身：约定版本不匹配时仍然照常认领（与 DT_Tools 一致），
        /// 否则同一条命令会被多个模组各处理一次。
        /// </remarks>
        public static bool TryClaim(string token, string modId)
        {
            if (!Ensure() || string.IsNullOrEmpty(token))
                return true;

            long now = DateTime.UtcNow.Ticks;
            lock (_gate)
            {
                // 表结构不完整（版本不匹配且缺字段）时无法去重：放行，但不能因此吞掉别人的消息。
                if (_handled == null)
                    return true;

                if (_handled.TryGetValue(token, out string owner))
                {
                    string[] parts = owner.Split('|');
                    long at = parts.Length > 1 && long.TryParse(parts[1], out long parsed) ? parsed : 0;
                    if (now - at < TimeSpan.FromSeconds(HandledTtlSeconds).Ticks)
                        return parts[0] == modId;
                }

                _handled[token] = modId + "|" + now;
                if (_handled.Count > HandledCleanupAt)
                    CleanupHandled(now);
                return true;
            }
        }

        /// <summary>当前表的只读快照（只含已登记非空语言的行）。</summary>
        public static IReadOnlyList<KeyValuePair<int, string>> Snapshot()
        {
            var list = new List<KeyValuePair<int, string>>();
            if (!Ensure())
                return list;

            lock (_gate)
            {
                if (_table == null)
                    return list;

                foreach (var pair in _table)
                {
                    if (pair.Value != null && pair.Value.Length > 0 && !string.IsNullOrEmpty(pair.Value[0]))
                        list.Add(new KeyValuePair<int, string>(pair.Key, pair.Value[0]));
                }
            }

            return list;
        }

        /// <summary>清掉过期的去重条目。调用方必须已持有 gate 锁。</summary>
        private static void CleanupHandled(long now)
        {
            if (_handled == null)
                return;

            long ttl = TimeSpan.FromSeconds(HandledTtlSeconds).Ticks;
            var expired = new List<string>();
            foreach (var pair in _handled)
            {
                string[] parts = pair.Value.Split('|');
                long at = parts.Length > 1 && long.TryParse(parts[1], out long parsed) ? parsed : 0;
                if (now - at >= ttl)
                    expired.Add(pair.Key);
            }

            foreach (var key in expired)
                _handled.Remove(key);
        }
    }
}
