using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace HideAndSeek.Features.UI
{
    /// <summary>
    /// 「详细设置」里 HideAndSeek 自己页签的运行时宿主。
    ///
    /// 职责：按 <see cref="SettingRegistry"/> 建页签与面板 → 维护"原版页签 / 我的页签"互斥的可见性
    /// → 把配置值同步进控件 → 把用户改动写回配置并落盘 → 房主闸门。
    ///
    /// ⚠ <b>原版页签与内容页的个数、名字都随游戏版本变</b>（0.1.x 两页：难度 / 其他；
    /// 0.2.0 三页：生存难度 / 推理难度 / 其他，页名也从 Preset_Difficulty 改成 Preset_Survival）。
    /// 所以这里一律<b>按结构枚举</b>原版页签与原版内容页（构建时快照），任何一处写死名字都会
    /// 在换版本时静默取到 null —— 表现是"切到本模块页签，原版某一页没被收起，两层内容叠在一起"。
    ///
    /// 挂在 <c>UI_LobbyPreset</c> 的 GameObject 上，随弹窗生命周期自动销毁。
    /// 互斥与排布<b>都交给原版预制件自带的组件</b>：
    /// 页签栏 <c>FooterToggleGroup</c> 自带 <c>ToggleGroup</c>（互斥）+
    /// <c>HorizontalLayoutGroup</c>（排布）+ <c>ContentSizeFitter</c>（撑宽）；
    /// 内容容器 <c>ETCPresetContent</c> 自带 <c>VerticalLayoutGroup</c> + <c>ContentSizeFitter</c>。
    /// 因此不需要手写互斥、不需要手工定位、不需要手工 LayoutRebuilder（只在切页时重建一次）。
    /// </summary>
    internal sealed class LobbySettingHost : MonoBehaviour
    {
        // ── prefab 层级常量：来自 UI_LobbyPreset 的实测 dump（0.2.0 来源：
        //    common_prefab_assets_all_*.bundle → UI_LobbyPreset/PresetPanel/…）──
        private const string TabBarPath = "PresetPanel/FooterToggleGroup";
        private const string PanelRootPath = "PresetPanel/PresetPanels";

        /// <summary>页签模板的<b>首选</b>名字（原版最右侧的「其他」页签）。取不到时退到"最后一个带 Toggle 的子物体"。</summary>
        private const string PreferredTabTemplateName = "Toggle_ETC";

        /// <summary>内容骨架路径：本模块克隆原版某一页的 Scroll View 骨架，清空行后塞自己的设置项。</summary>
        private const string ContentPath = "Scroll View/Viewport/ETCPresetContent";

        /// <summary>开关行模板（原版 MastermindVoteLoss 行：TitleBg + Toggle）。0.2.0 里游戏已不再绑定这一行，但 prefab 仍在。</summary>
        private const string RowTemplateName = "MastermindVoteLoss";

        /// <summary>整数滑条行的占位模板（原版 WeaponMove 行：Slider + UI_GaugeSlider + NumberBg/WeaponMoveValue）。</summary>
        private const string SliderRowTemplateName = "WeaponMove";

        private const string RowTemplatePath = ContentPath + "/" + RowTemplateName;
        private const string SliderRowTemplatePath = ContentPath + "/" + SliderRowTemplateName;

        private const string TabOnSprite = "setting_tab_on.sprite";
        private const string TabOffSprite = "setting_tab_off.sprite";

        /// <summary>选中态文字色，与原版 <c>UI_LobbyPreset._tabSelected</c>（#FF2E70）一致。</summary>
        private static readonly Color TabSelectedColor = new Color32(0xFF, 0x2E, 0x70, 0xFF);

        /// <summary>一个页签的运行时引用。</summary>
        private sealed class TabRuntime
        {
            public LobbySettingTab Tab;
            public Toggle Toggle;
            public Image Background;
            public TMP_Text Label;
            public GameObject Panel;
            public CanvasGroup Gate;
            public readonly List<RowRuntime> Rows = new List<RowRuntime>();
        }

        /// <summary>一行的运行时引用（用于重开弹窗时同步配置值）。</summary>
        private sealed class RowRuntime
        {
            public GameObject Row;
            public LobbySettingItem Item;
        }

        private readonly List<TabRuntime> _tabs = new List<TabRuntime>();

        /// <summary>
        /// 原版页签（构建时快照，<b>不含</b>本模块克隆出来的）。
        /// 按"页签栏里带 <see cref="Toggle"/> 的子物体"枚举，不写死名字：0.1.x 只有两个
        /// （Toggle_Difficulty / Toggle_ETC），0.2.0 是三个（Toggle_Survival / Toggle_Deduction / Toggle_ETC）。
        /// </summary>
        private readonly List<Transform> _originalTabs = new List<Transform>();

        /// <summary>
        /// 原版内容页（构建时快照）。切到本模块页签时必须<b>全部</b>收起 ——
        /// 0.2.0 起原版有三页，只收起其中两页会让剩下的那一页与本模块浮在同一位子上（两层内容叠在一起）。
        /// </summary>
        private readonly List<GameObject> _originalPanels = new List<GameObject>();

        // ── 补丁入口（LobbySettingPatches 的三个 Postfix 直接调这三条）──

        /// <summary><c>UI_LobbyPreset.Init</c> 之后：建页签与面板。只应生效一次。</summary>
        internal static void OnPresetInit(UI_LobbyPreset preset)
        {
            try
            {
                if (preset == null) return;

                // InitBase 的 _init 守卫已保证 Init 只生效一次（补丁侧还按 __result 过滤过），
                // 这里再判一次重：万一上游以后改成"每次显示都重建"，也不会重复建出两套页签（R4）。
                if (preset.GetComponent<LobbySettingHost>() != null) return;

                var host = preset.gameObject.AddComponent<LobbySettingHost>();
                host.Build(preset.transform);
            }
            catch (Exception ex)
            {
                Log.Error("构建设置页签时抛异常（本次不显示页签，其余功能不受影响）：\n" + ex);
            }
        }

        /// <summary><c>UI_LobbyPreset.Refresh</c> 之后：同步配置值 + 应用房主闸门。
        /// Refresh 是每次打开弹窗都会走的路径（0.2.0 Assembly-CSharp.decompiled.cs:74182-74191），所以这里也是"重进后值还在"的验证点。</summary>
        internal static void OnPresetRefresh(UI_LobbyPreset preset)
        {
            var host = GetHost(preset);
            if (host == null) return;

            try
            {
                host.SyncFromConfig();
                host.ApplyGate();
            }
            catch (Exception ex)
            {
                Log.Error("同步设置页签状态时抛异常：\n" + ex);
            }
        }

        /// <summary><c>UI_LobbyPreset.SwitchTab</c> 之后：原版切回它自己的两页时，收起我的面板。
        /// 原版 SwitchTab 硬编码两页签，<b>不改它</b>，只在其后追加自己的可见性同步。</summary>
        internal static void OnSwitchTab(UI_LobbyPreset preset)
        {
            var host = GetHost(preset);
            if (host == null) return;

            try
            {
                host.HideMine();
            }
            catch (Exception ex)
            {
                Log.Error("同步页签可见性时抛异常：\n" + ex);
            }
        }

        private static LobbySettingHost GetHost(UI_LobbyPreset preset)
        {
            try
            {
                return preset != null ? preset.GetComponent<LobbySettingHost>() : null;
            }
            catch
            {
                return null;
            }
        }

        // ── 构建 ──

        private void Build(Transform root)
        {
            Transform tabBar = root.Find(TabBarPath);
            Transform panelRoot = root.Find(PanelRootPath);

            // 骨架模板 = 「里面有 MastermindVoteLoss 行」的那一页（0.2.0 是「其他」页）。
            // 不按页名找：页名在 0.2.0 从 Preset_Difficulty/Preset_ETC 变成 Preset_Survival/Preset_Deduction/Preset_ETC。
            Transform skeletonPanel = panelRoot != null ? FindPanelContaining(panelRoot, RowTemplatePath) : null;

            Transform tabTemplate = tabBar != null ? FindTabTemplate(tabBar) : null;
            Transform contentTemplate = skeletonPanel != null ? skeletonPanel.Find(ContentPath) : null;
            Transform rowTemplate = skeletonPanel != null ? skeletonPanel.Find(RowTemplatePath) : null;
            // 滑条模板单独取：缺了只影响滑条项（记警告、跳过那一项），不能让整页失败。
            Transform sliderRowTemplate = skeletonPanel != null ? skeletonPanel.Find(SliderRowTemplatePath) : null;
            if (sliderRowTemplate == null)
            {
                Log.Warn($"找不到滑条行模板 {SliderRowTemplatePath} —— 滑条类设置项会被跳过（其余项不受影响）。");
            }

            if (tabBar == null || panelRoot == null || skeletonPanel == null ||
                tabTemplate == null || contentTemplate == null || rowTemplate == null)
            {
                Log.Error(
                    "设置页签构建失败：prefab 层级路径未命中（" +
                    $"tabBar={tabBar != null}, panelRoot={panelRoot != null}, skeletonPanel={skeletonPanel != null}, " +
                    $"tabTemplate={tabTemplate != null}, contentTemplate={contentTemplate != null}, " +
                    $"rowTemplate={rowTemplate != null}）。" +
                    "若游戏改了 prefab 结构，请按交接文档 §8.3 上运行时探针后更新本类的路径常量。");
                return;
            }

            // 必须在克隆之前快照：克隆出来的页签/面板也挂在同样两个容器下，晚一步就会把
            // 本模块自己的东西当成"原版"，切页时互相关掉。
            SnapshotOriginal(tabBar, panelRoot);

            int index = 0;
            foreach (var tab in SettingRegistry.Tabs)
            {
                var runtime = new TabRuntime { Tab = tab };
                BuildTab(tabBar, tabTemplate.gameObject, runtime, index);
                BuildPanel(panelRoot, skeletonPanel.gameObject, rowTemplate.gameObject,
                    sliderRowTemplate != null ? sliderRowTemplate.gameObject : null, runtime, index);
                _tabs.Add(runtime);
                index++;
            }

            if (_tabs.Count == 0)
            {
                Log.Warn("设置注册表为空，未创建任何页签。");
                return;
            }

            // 建完立刻同步一次：Init 早于 Refresh，而 Refresh 未必一定被调用（例如被别处直接 ShowKeyUI）。
            SyncFromConfig();
            ApplyGate();

            int rowCount = 0;
            foreach (var runtime in _tabs) rowCount += runtime.Rows.Count;
            Log.Info($"设置页签已构建：{_tabs.Count} 个页签 / {rowCount} 个设置项，当前{(IsHost() ? "是房主（可改）" : "非房主（只读）")}。");
        }

        /// <summary>
        /// 快照原版页签与原版内容页。<b>必须在克隆之前调用</b>，否则本模块克隆出来的页签/面板
        /// 也会挂进同样两个容器，被当成"原版"而互相关掉。
        /// </summary>
        /// <param name="tabBar">原版页签栏（FooterToggleGroup）。</param>
        /// <param name="panelRoot">原版内容页容器（PresetPanels）。</param>
        private void SnapshotOriginal(Transform tabBar, Transform panelRoot)
        {
            _originalTabs.Clear();
            _originalPanels.Clear();

            for (int i = 0; i < tabBar.childCount; i++)
            {
                Transform child = tabBar.GetChild(i);
                // 只认页签按钮：页签栏里可能还有装饰性子物体，按 Toggle 过滤比按名字白名单稳。
                if (child.GetComponent<Toggle>() != null) _originalTabs.Add(child);
            }

            for (int i = 0; i < panelRoot.childCount; i++)
                _originalPanels.Add(panelRoot.GetChild(i).gameObject);

            Log.Info($"原版页签 {_originalTabs.Count} 个、原版内容页 {_originalPanels.Count} 个（切到本模块页签时全部收起）。");
        }

        private void BuildTab(Transform tabBar, GameObject template, TabRuntime runtime, int index)
        {
            var tabGo = UnityEngine.Object.Instantiate(template, tabBar);
            tabGo.name = "Toggle_HS_" + index;
            tabGo.SetActive(true);   // 模板可能正被原版 SwitchTab 关掉（R2）

            // ⚠ Instantiate 会把 UI_EventHandler 上原版的点击监听器一起复制过来。
            // 不清掉的话，点我的页签会同时触发原版 SwitchTab（把原版某个页签置为选中）
            // → 两个页签同时高亮（交接文档 R1，最易踩最难查）。
            var handler = tabGo.GetComponent<UI_EventHandler>();
            if (handler != null) handler.Clear();
            UI_Base.BindEvent(tabGo, _ => OnTabClicked(runtime));   // 与原版一致：走 UI_EventHandler，不是 onValueChanged

            runtime.Toggle = tabGo.GetComponent<Toggle>();
            if (runtime.Toggle != null)
            {
                // 原版页签的 onValueChanged 本来是空的（互斥走 ToggleGroup + 手写 SetIsOnWithoutNotify），
                // 这里显式清一次，保证即使上游以后加了监听器也不会被我的克隆继承。
                runtime.Toggle.onValueChanged.RemoveAllListeners();
                runtime.Toggle.SetIsOnWithoutNotify(false);
                // 互斥不需要我做：Instantiate 复制了 m_Group 引用，克隆页签自动加入同一个 ToggleGroup。
            }
            else
            {
                Log.Error($"克隆出的页签 [{runtime.Tab.Title}] 上没有 Toggle，点击不会生效。");
            }

            runtime.Background = tabGo.GetComponent<Image>();
            runtime.Label = tabGo.GetComponentInChildren<TMP_Text>(true);
            if (runtime.Label != null)
            {
                runtime.Label.text = runtime.Tab.Title;
                runtime.Label.overflowMode = TextOverflowModes.Overflow;
                // 换文案后必须重设字体材质，否则字体与相邻页签不是同一套（一眼看出是外来的，R7）。
                Util.SetFontAndMaterial(runtime.Label, Define.EFontMaterialType.Normal);
            }
            else
            {
                Log.Warn($"克隆出的页签 [{runtime.Tab.Title}] 上没有标题文本，页签会显示为空。");
            }

            SetTabSelected(runtime, false);
        }

        private void BuildPanel(Transform panelRoot, GameObject template, GameObject rowTemplate,
            GameObject sliderRowTemplate, TabRuntime runtime, int index)
        {
            var panelGo = UnityEngine.Object.Instantiate(template, panelRoot);
            panelGo.name = "Preset_HS_" + index;
            runtime.Panel = panelGo;

            Transform content = panelGo.transform.Find(ContentPath);
            if (content == null)
            {
                Log.Error($"克隆出的面板 [{panelGo.name}] 上找不到 {ContentPath}，该页签的设置项无法显示。");
                panelGo.SetActive(false);
                return;
            }

            // 克隆来的内容是原版 ETC 的七行（滑条 + 开关），本页签只要骨架：
            // 保留 Scroll View / Viewport / ETCPresetContent，清掉里面的行。
            ClearChildren(content);

            foreach (var item in runtime.Tab.Items)
            {
                if (item == null) continue;

                switch (item.Kind)
                {
                    case LobbySettingKind.Toggle:
                        var row = SettingRowBuilder.BuildToggleRow(
                            content, rowTemplate, item, value => OnRowValueChanged(item, value));
                        runtime.Rows.Add(new RowRuntime { Row = row, Item = item });
                        break;

                    case LobbySettingKind.Slider:
                        if (sliderRowTemplate == null)
                        {
                            Log.Error($"设置项 [{item.Key}] 是滑条，但没取到滑条行模板（{SliderRowTemplatePath}），已跳过。");
                            break;
                        }
                        var srow = SettingRowBuilder.BuildSliderRow(
                            content, sliderRowTemplate, item, value => OnRowValueChanged(item, value));
                        runtime.Rows.Add(new RowRuntime { Row = srow, Item = item });
                        break;

                    default:
                        Log.Error($"设置项 [{item.Key}] 的控件形态 {item.Kind} 还没有对应的行克隆方法，已跳过。" +
                                  "请按 SettingRowBuilder 的注释补一个 BuildXxxRow。");
                        break;
                }
            }

            runtime.Gate = Util.GetOrAddComponent<CanvasGroup>(panelGo);
            panelGo.SetActive(false);   // 默认停在原版的「难度」页
        }

        /// <summary>
        /// 清空内容容器。
        /// 先 <c>SetParent(null)</c> 再 <c>Destroy</c>：Unity 的 Destroy 要到帧末才真正移除，
        /// 不先脱离父物体的话，这些行会在本帧剩余时间里继续参与 VerticalLayoutGroup 的排版。
        /// </summary>
        private static void ClearChildren(Transform content)
        {
            for (int i = content.childCount - 1; i >= 0; i--)
            {
                Transform child = content.GetChild(i);
                child.SetParent(null, false);
                UnityEngine.Object.Destroy(child.gameObject);
            }
        }

        // ── 可见性：原版页签 / 我的页签 互斥 ──

        /// <summary>点我的页签：收起<b>全部</b>原版页，只显示我的。</summary>
        private void OnTabClicked(TabRuntime target)
        {
            try
            {
                if (target == null || target.Panel == null) return;

                HideOriginalPanels();

                // 原版页签的底图与文字色只有原版 SwitchTab 会改；我们绕过了它，必须自己复位，
                // 否则会出现"原版页签还亮着 + 我的页签也亮着"。
                ResetOriginalTabs();

                foreach (var runtime in _tabs)
                {
                    SetTabSelected(runtime, ReferenceEquals(runtime, target));
                }

                target.Panel.SetActive(true);
                RebuildLayout(target.Panel);
            }
            catch (Exception ex)
            {
                Log.Error("切换到 HideAndSeek 页签时失败：\n" + ex);
            }
        }

        /// <summary>原版切回它自己的页时，收起我的面板。</summary>
        private void HideMine()
        {
            foreach (var runtime in _tabs)
            {
                if (runtime.Panel != null && runtime.Panel.activeSelf) runtime.Panel.SetActive(false);
                SetTabSelected(runtime, false);
            }
        }

        /// <summary>收起全部原版内容页。原版 <c>SwitchTab</c> 只认它自己的 <c>_tabPages</c>，我们绕过了它。</summary>
        private void HideOriginalPanels()
        {
            for (int i = 0; i < _originalPanels.Count; i++)
            {
                GameObject panel = _originalPanels[i];
                if (panel != null && panel.activeSelf) panel.SetActive(false);
            }
        }

        /// <summary>
        /// 把原版页签的选中态复位（勾选 + 文字色 + 底图）。原版这些只有它自己的 <c>SwitchTab</c> 会改，
        /// 而我们绕过了 <c>SwitchTab</c> ⇒ 必须逐页复位，否则会出现"原版页签还亮着 + 我的页签也亮着"。
        /// </summary>
        private void ResetOriginalTabs()
        {
            for (int i = 0; i < _originalTabs.Count; i++)
            {
                Transform tab = _originalTabs[i];
                if (tab == null) continue;

                Toggle toggle = tab.GetComponent<Toggle>();
                if (toggle != null) toggle.SetIsOnWithoutNotify(false);

                TMP_Text label = tab.GetComponentInChildren<TMP_Text>(true);
                if (label != null) label.color = Color.white;

                SetTabSprite(tab.GetComponent<Image>(), false);
            }
        }

        private static void SetTabSelected(TabRuntime runtime, bool on)
        {
            if (runtime == null) return;
            if (runtime.Toggle != null) runtime.Toggle.SetIsOnWithoutNotify(on);
            SetTabSprite(runtime.Background, on);
            if (runtime.Label != null) runtime.Label.color = on ? TabSelectedColor : Color.white;
        }

        /// <summary>底图切换，照抄原版 <c>UI_LobbyPreset.SetTabSprite</c>（0.2.0 Assembly-CSharp.decompiled.cs:74283-74290）。</summary>
        private static void SetTabSprite(Image image, bool on)
        {
            if (image == null) return;
            try
            {
                var sprite = Managers.Resource.Load<Sprite>(on ? TabOnSprite : TabOffSprite);
                if (sprite != null) image.sprite = sprite;
            }
            catch (Exception ex)
            {
                Log.Warn($"加载页签底图失败（{(on ? TabOnSprite : TabOffSprite)}）：{ex.Message}");
            }
        }

        /// <summary>照抄原版 SwitchTab 尾部的布局重建（面板从 inactive 切到 active 时必须做）。</summary>
        private static void RebuildLayout(GameObject panel)
        {
            var rect = panel.GetComponent<RectTransform>();
            if (rect != null) LayoutRebuilder.ForceRebuildLayoutImmediate(rect);

            var texts = panel.GetComponentsInChildren<TMP_Text>(true);
            for (int i = 0; i < texts.Length; i++) texts[i].ForceMeshUpdate();
        }

        // ── 值同步 / 写回 / 闸门 ──

        /// <summary>把配置里的当前值刷进控件（不改配置）。</summary>
        private void SyncFromConfig()
        {
            foreach (var runtime in _tabs)
            {
                foreach (var row in runtime.Rows)
                {
                    switch (row.Item.Kind)
                    {
                        case LobbySettingKind.Slider:
                            SettingRowBuilder.SyncSliderRow(row.Row, row.Item);
                            break;
                        default:
                            SettingRowBuilder.SyncToggleRow(row.Row, row.Item);
                            break;
                    }
                }
            }
        }

        /// <summary>
        /// 房主闸门。语义照抄原版 <c>UI_LobbyPreset.ApplyHostGate</c> / <c>SetPanelGate</c>
        /// （0.2.0 Assembly-CSharp.decompiled.cs:74567-74584）：非房主进这个页面时面板半透明且不可交互 —— 原版本身就是只读的。
        /// </summary>
        private void ApplyGate()
        {
            bool isHost = IsHost();

            foreach (var runtime in _tabs)
            {
                if (runtime.Panel == null) continue;
                if (runtime.Gate == null) runtime.Gate = Util.GetOrAddComponent<CanvasGroup>(runtime.Panel);

                runtime.Gate.alpha = isHost ? 1f : 0.4f;
                runtime.Gate.interactable = isHost;
                runtime.Gate.blocksRaycasts = true;   // 与原版一致：仍然吃掉点击，避免穿到下层 UI
            }
        }

        private static bool IsHost()
        {
            try
            {
                return Managers.Host != null && Managers.Host.IsHost;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>用户拨动开关：写配置 + <b>显式落盘</b>。</summary>
        private void OnRowValueChanged(LobbySettingItem item, bool value)
        {
            if (item == null) return;

            try
            {
                var entry = item.BoolEntry != null ? item.BoolEntry() : null;
                if (entry == null)
                {
                    Log.Error($"设置项 [{item.Key}] 的配置项尚未绑定，本次修改被丢弃。");
                    return;
                }

                entry.Value = value;

                // ⚠ 必须显式 Save：复用上游 DT_Tools 的 ConfigFile 时它的 SaveOnConfigSet = false，
                // 只改内存的话症状是"房主改完设置、退出就丢"，且没装上游的人一切正常，最难查
                // （交接文档 §5.2、AGENTS 第 6 条）。
                var config = HideAndSeek.Plugin.HsConfig;
                if (config != null)
                {
                    config.Save();
                }
                else
                {
                    Log.Warn($"设置项 [{item.Key}] 已改内存，但 HsConfig 为 null，本次未能落盘。");
                }

                Log.Info($"设置项 [{item.Key}] = {value}（[{entry.Definition.Section}].{entry.Definition.Key}，已落盘）。");
            }
            catch (Exception ex)
            {
                Log.Error($"写入设置项 [{item.Key}] 失败：\n" + ex);
            }
        }

        /// <summary>用户拖动滑条：写配置 + <b>显式落盘</b>（与开关同一条路径）。</summary>
        private void OnRowValueChanged(LobbySettingItem item, int value)
        {
            if (item == null) return;

            try
            {
                var entry = item.IntEntry != null ? item.IntEntry() : null;
                if (entry == null)
                {
                    Log.Error($"设置项 [{item.Key}] 的配置项尚未绑定，本次修改被丢弃。");
                    return;
                }

                int clamped = Mathf.Clamp(value, item.Min, item.Max);
                entry.Value = clamped;

                var config = HideAndSeek.Plugin.HsConfig;
                if (config != null)
                {
                    config.Save();
                }
                else
                {
                    Log.Warn($"设置项 [{item.Key}] 已改内存，但 HsConfig 为 null，本次未能落盘。");
                }

                Log.Info($"设置项 [{item.Key}] = {clamped}（[{entry.Definition.Section}].{entry.Definition.Key}，已落盘）。");
            }
            catch (Exception ex)
            {
                Log.Error($"写入设置项 [{item.Key}] 失败：\n" + ex);
            }
        }

        // ── 层级查找小工具（取不到就返回 null，调用方各自兜底）──

        /// <summary>
        /// 在面板容器里找"含指定行模板"的那一页，用作内容骨架。
        /// 不按页名找：0.2.0 把两页拆成三页并改了页名（Preset_Difficulty → Preset_Survival / Preset_Deduction），
        /// 按名字找会在换版本时静默取到 null。
        /// </summary>
        /// <param name="panelRoot">原版内容页的容器（PresetPanels）。</param>
        /// <param name="rowPath">行模板相对页根的路径。</param>
        /// <returns>命中的页；都没有则返回 null。</returns>
        private static Transform FindPanelContaining(Transform panelRoot, string rowPath)
        {
            for (int i = 0; i < panelRoot.childCount; i++)
            {
                Transform child = panelRoot.GetChild(i);
                if (child.Find(rowPath) != null) return child;
            }
            return null;
        }

        /// <summary>
        /// 取页签模板：优先原版最右侧的「其他」页签（本模块的页签会追加在它后面），
        /// 名字优先、取不到就退到"最后一个带 Toggle 的子物体"。
        /// </summary>
        /// <param name="tabBar">原版页签栏（FooterToggleGroup）。</param>
        /// <returns>可克隆的页签模板；没有则返回 null。</returns>
        private static Transform FindTabTemplate(Transform tabBar)
        {
            Transform named = tabBar.Find(PreferredTabTemplateName);
            if (named != null && named.GetComponent<Toggle>() != null) return named;

            for (int i = tabBar.childCount - 1; i >= 0; i--)
            {
                Transform child = tabBar.GetChild(i);
                if (child.GetComponent<Toggle>() != null) return child;
            }
            return null;
        }
    }
}
