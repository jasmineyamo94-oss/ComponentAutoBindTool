using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Status = PsdUiWorkbench.Infrastructure.PsdPrefabSpriteMigration.Status;

namespace PsdUiWorkbench.Presentation
{
    internal sealed class PsdPrefabSpriteMigrationWindow : EditorWindow
    {
        private PsdPrefabSpriteMigration.Preview _preview;
        private Func<IEnumerable<int>, PsdPrefabSpriteMigration.Result> _apply;
        private Action _reload, _settings;

        internal static void Open(PsdPrefabSpriteMigration.Preview preview,
            Func<IEnumerable<int>, PsdPrefabSpriteMigration.Result> apply, Action reload, Action settings)
        {
            var window = GetWindow<PsdPrefabSpriteMigrationWindow>(true, "切换主 Prefab 图片到 PNG");
            window.minSize = new Vector2(510, 320);
            window._preview = preview;
            window._apply = apply;
            window._reload = reload;
            window._settings = settings;
            window.CreateGUI();
            window.Show();
        }

        public void CreateGUI()
        {
            var root = rootVisualElement;
            root.Clear();
            root.style.paddingLeft = 10;
            root.style.paddingRight = 10;
            root.style.paddingTop = 8;
            root.style.paddingBottom = 8;
            if (_preview == null)
            {
                root.Add(new HelpBox("预览已失效，请从工作台重新打开。", HelpBoxMessageType.Info));
                return;
            }
            root.Add(Text("主 Prefab：" + _preview.Target.Path));
            root.Add(Text("仅替换勾选 Image 的 Sprite 引用。不新建 Prefab，不改层级或审核基线。"));
            if (_preview.BlockedReason != null)
                root.Add(new HelpBox(_preview.BlockedReason, HelpBoxMessageType.Warning));
            var toolbar = new VisualElement { style = { flexDirection = FlexDirection.Row } };
            toolbar.Add(new Button(() => _settings()) { text = "图片设置…" });
            toolbar.Add(new Button(() => _reload()) { text = "重新预览" });
            root.Add(toolbar);
            var list = new ScrollView { name = "migrationRows", style = { flexGrow = 1, flexShrink = 1 } };
            root.Add(list);
            var info = new HelpBox(Dependencies(_preview.PsdDependencies), HelpBoxMessageType.Info);
            root.Add(info);
            var foot = new VisualElement { style = { flexDirection = FlexDirection.Row, alignItems = Align.Center } };
            root.Add(foot);
            var count = new Label { style = { flexGrow = 1 } };
            foot.Add(count);
            var selected = new HashSet<int>();
            var button = new Button { name = "confirmMigration", text = "确认切换已选图片" };
            int eligible = _preview.Rows.Count(row => row.State == Status.Eligible);
            void UpdateCount()
            {
                count.text = $"选中 {selected.Count}/{eligible} · 已是登记 PNG {_preview.Rows.Count(row => row.State == Status.CurrentPng)}" +
                    $" · 手动引用 {_preview.Rows.Count(row => row.State == Status.Manual)} · 不可切换 {_preview.Rows.Count(row => row.State == Status.Blocked)}";
                button.SetEnabled(selected.Count > 0);
            }
            foreach (var row in _preview.Rows)
            {
                string heading = row.State switch
                {
                    Status.Eligible => "可切换",
                    Status.CurrentPng => "已是登记 PNG",
                    Status.Manual => "保留手动引用",
                    _ => "不可切换"
                };
                var item = new VisualElement { style = { marginTop = 4, marginBottom = 4 } };
                if (row.State == Status.Eligible)
                {
                    selected.Add(row.Layer);
                    var check = new Toggle { text = row.Name, value = true, tooltip = row.Name };
                    check.RegisterValueChangedCallback(evt =>
                    {
                        if (evt.newValue) selected.Add(row.Layer); else selected.Remove(row.Layer);
                        UpdateCount();
                    });
                    item.Add(check);
                }
                else item.Add(Text(row.Name));
                var note = Text(heading + " · " + row.Reason);
                note.style.marginLeft = 16;
                item.Add(note);
                list.Add(item);
            }
            if (_preview.Rows.Count == 0) list.Add(Text("无已配对的可审核图片。"));
            button.clicked += () =>
            {
                toolbar.SetEnabled(false);
                list.SetEnabled(false);
                button.SetEnabled(false);
                try
                {
                    var result = _apply(selected.ToArray());
                    info.messageType = result.RemainingPsd == null ? HelpBoxMessageType.Warning : HelpBoxMessageType.Info;
                    info.text = $"已切换 {result.Changed} 个 Image。{Dependencies(result.RemainingPsd)}\n{result.Summary}";
                }
                catch (OperationCanceledException)
                {
                    info.messageType = HelpBoxMessageType.Info;
                    info.text = "已取消，未切换 Prefab。请重新预览。";
                }
                catch (Exception error)
                {
                    info.messageType = HelpBoxMessageType.Error;
                    info.text = error.Message;
                }
                finally { toolbar.SetEnabled(true); }
            };
            foot.Add(button);
            foot.Add(new Button(Close) { text = "关闭" });
            UpdateCount();
        }

        private static Label Text(string text) => new Label(text) { style = { whiteSpace = WhiteSpace.Normal } };

        private static string Dependencies(string[] assets) => assets == null ? "剩余 PSD 依赖未核实。" : assets.Length == 0
            ? "未发现 PSD/PSB 依赖。" : "仍依赖 PSD/PSB（含未配对、非 Image 和嵌套资源）：\n" + string.Join("\n", assets);
    }
}
