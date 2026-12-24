using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using PCL.Core.App;
using PCL.Core.App.Configuration;
using PCL.Core.App.Configuration.Storage;
using PCL.Mixin;

namespace PCL.Plugin.NiButCrazy.Mixins;

/// <summary>
/// 实例备注存储：保存在实例目录的 PCL/config.v1.json 中，随实例文件夹改名、移动和删除。
/// </summary>
internal static class InstanceNoteStore
{
    private const string NoteKey = "VersionNote";

    public static string Get(string? instancePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(instancePath)) return string.Empty;
            var path = NormalizePath(instancePath);
            var provider = ConfigService.GetProvider(ConfigSource.GameInstance);
            return provider.GetValue<string>(NoteKey, out var value, path)
                ? (value ?? string.Empty).Trim()
                : string.Empty;
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("读取实例备注失败：" + ex);
            return string.Empty;
        }
    }

    public static bool Set(string? instancePath, string? note)
    {
        if (string.IsNullOrWhiteSpace(instancePath)) return false;
        try
        {
            var path = NormalizePath(instancePath);
            var provider = ConfigService.GetProvider(ConfigSource.GameInstance);
            var text = (note ?? string.Empty).Trim();
            if (text.Length == 0)
                provider.Delete(NoteKey, path);
            else
                provider.SetValue(NoteKey, text, path);

            // 文件写入由宿主异步批量同步；强制刷新缓存确保立即落盘并重建读取缓存。
            if (provider is DynamicCacheConfigStorage cache)
                cache.InvalidateCache(path);

            PluginBootstrap.WriteLog($"实例备注已保存：{path} -> {(text.Length == 0 ? "<清空>" : text)}");
            return true;
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("保存实例备注失败：" + ex);
            return false;
        }
    }

    private static string NormalizePath(string instancePath)
        => Path.GetFullPath(instancePath);
}

/// <summary>
/// 实例备注的文本显示与编辑框共用逻辑。
/// 显示方式与收藏夹备注一致：在实例名后追加绿色的「(备注)」。
/// </summary>
internal static class InstanceNoteUi
{
    private const string NoteButtonTag = "NiButCrazy.InstanceNote.Button";
    private const string NoteRunTag = "NiButCrazy.InstanceNote.Run";

    private static readonly FieldInfo? LabTitleField = typeof(MyListItem).GetField(
        "LabTitle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    public static readonly FieldInfo? LabVersionField = typeof(PageLaunchLeft).GetField(
        "LabVersion", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    public static readonly FieldInfo? LabLaunchingNameField = typeof(PageLaunchLeft).GetField(
        "LabLaunchingName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    public static void SetLaunchText(PageLaunchLeft? page, FieldInfo? field, string text)
    {
        if (page is null || field?.GetValue(page) is not TextBlock label) return;
        label.Text = text;
    }

    private static readonly MethodInfo? MsgBoxInputMethod = typeof(ModMain).GetMethods(
            BindingFlags.Public | BindingFlags.Static)
        .FirstOrDefault(method => method.Name == "MyMsgBoxInput");

    private static string? InputNote(string title, string text, string defaultInput)
    {
        try
        {
            if (MsgBoxInputMethod is null) return null;
            var parameters = MsgBoxInputMethod.GetParameters();
            var args = new object?[parameters.Length];
            args[0] = title;
            if (parameters.Length > 1) args[1] = text;
            if (parameters.Length > 2) args[2] = defaultInput;
            for (var i = 3; i < args.Length; i++)
                args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null;
            return MsgBoxInputMethod.Invoke(null, args) as string;
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("打开实例备注输入框失败：" + ex);
            return null;
        }
    }

    public static void ApplyNoteRun(MyListItem? item, string note)
    {
        try
        {
            if (item is null) return;
            if (LabTitleField?.GetValue(item) is not TextBlock labTitle) return;
            var inlines = labTitle.Inlines;
            foreach (var old in inlines.OfType<Run>().Where(run => Equals(run.Tag, NoteRunTag)).ToList())
                inlines.Remove(old);

            // 没有备注时恢复宿主原本的标题绑定，避免残留自定义显示名。
            if (string.IsNullOrWhiteSpace(note))
            {
                labTitle.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Title")
                {
                    ElementName = "PanBack"
                });
                return;
            }

            var realName = item.Tag is McInstance instance ? instance.Name : item.Title;
            System.Windows.Data.BindingOperations.ClearBinding(labTitle, TextBlock.TextProperty);
            labTitle.Text = string.Empty;
            inlines.Add(new Run(note.Replace("\r", "").Replace("\n", " ")));
            if (PluginSettings.Current.ShowRealInstanceName &&
                !string.IsNullOrWhiteSpace(realName) && !string.Equals(realName, note, StringComparison.Ordinal))
            {
                inlines.Add(new Run($" {realName.Replace("\r", "").Replace("\n", " ")}")
                {
                    Tag = NoteRunTag,
                    // 真实实例名使用更淡的灰色，避免抢过备注名。
                    Foreground = new SolidColorBrush(Color.FromArgb(140, 134, 134, 134))
                });
            }
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("更新实例备注显示失败：" + ex);
        }
    }

    public static void Edit(McInstance? instance, MyListItem? item, PageInstanceOverall? page = null)
    {
        try
        {
            if (instance is null) return;
            var current = InstanceNoteStore.Get(instance.PathInstance);
            var result = InputNote("修改备注", $"为实例「{instance.Name}」设置备注，留空可清除", current);
            if (result is null) return; // 用户取消

            if (!InstanceNoteStore.Set(instance.PathInstance, result))
            {
                HintService.Hint("保存实例备注失败", HintType.Error);
                return;
            }

            if (item is not null) ApplyNoteRun(item, result);
            if (page is not null) ApplyNoteRun(page.itemVersion, result);
            ApplyNoteToLaunchPage(instance, result);
            RefreshInstances();
            HintService.Hint("实例备注已保存", HintType.Success);
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("修改实例备注失败：" + ex);
            HintService.Hint("修改实例备注失败", HintType.Error);
        }
    }

    /// <summary>
    /// 在实例列表项的悬浮按钮组末尾追加「修改备注」铅笔按钮。
    /// 只在 McVersionListContent 执行完毕后调用，此时 sender.Buttons 已被宿主赋值。
    /// </summary>
    public static void AddNoteButton(MyListItem sender, McInstance instance)
    {
        try
        {
            // 宿主在列表项首次悬浮时才通过 ContentHandler 构建按钮组；
            // 这里包装原处理器，在其执行完后追加备注按钮。
            var original = sender.ContentHandler;
            if (original is null) return;

            sender.ContentHandler = (item, e) =>
            {
                try
                {
                    original(item, e);
                    var existing = item.Buttons?.ToList();
                    PluginBootstrap.WriteLog($"实例备注按钮回调：{instance.Name}，现有按钮={existing?.Count ?? -1}");
                    if (existing is null || existing.Count == 0) return;
                    if (existing.Any(button => Equals(button.Tag, NoteButtonTag))) return;

                    var btnNote = new MyIconButton
                    {
                        LogoScale = 1.1d,
                        SvgIcon = "lucide/pencil",
                        ToolTip = "修改备注",
                        Tag = NoteButtonTag
                    };
                    ToolTipService.SetPlacement(btnNote, PlacementMode.Center);
                    ToolTipService.SetVerticalOffset(btnNote, 30d);
                    ToolTipService.SetHorizontalOffset(btnNote, 2d);
                    btnNote.Click += (_, _) => Edit(instance, item);

                    existing.Add(btnNote);
                    // 宿主 Buttons 的 setter 会移除旧 StackPanel 并重新添加所有按钮，
                    // 先清空旧容器，避免原按钮仍挂在旧父级上导致逻辑父子冲突。
                    if (item.buttonStack is StackPanel oldPanel)
                        oldPanel.Children.Clear();
                    item.Buttons = existing;
                }
                catch (Exception ex)
                {
                    PluginBootstrap.WriteLog("添加实例备注按钮失败：" + ex);
                }
            };
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("添加实例备注按钮失败：" + ex);
        }
    }

    public static void ApplyNoteToLaunchPage(McInstance instance, string note)
    {
        try
        {
            if (ModInstanceList.McMcInstanceSelected is null ||
                !string.Equals(ModInstanceList.McMcInstanceSelected.PathInstance, instance.PathInstance,
                    StringComparison.OrdinalIgnoreCase))
                return;
            var launchLeft = ModMain.frmLaunchLeft;
            if (launchLeft is null) return;
            var display = string.IsNullOrWhiteSpace(note) ? instance.Name : note;
            SetLaunchText(launchLeft, LabVersionField, display);
            SetLaunchText(launchLeft, LabLaunchingNameField, display);
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("更新主页面实例备注显示失败：" + ex);
        }
    }

    public static MyButton? EnsureOverviewButton(PageInstanceOverall page)
    {
        try
        {
            if (page.FindName("BtnDisplayDesc") is not FrameworkElement anchor) return null;
            var grid = anchor.Parent as Grid;
            if (grid is null)
            {
                DependencyObject? current = anchor;
                while (current is not null and not Grid)
                    current = LogicalTreeHelper.GetParent(current);
                grid = current as Grid;
            }

            if (grid is null) return null;
            if (grid.Children.OfType<MyButton>().FirstOrDefault(button => Equals(button.Tag, NoteButtonTag)) is { } existing)
                return existing;

            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = GridLength.Auto,
                SharedSizeGroup = "Button"
            });

            var btnNote = new MyButton
            {
                Text = "修改备注",
                MinWidth = 140,
                Padding = new Thickness(13, 0, 13, 0),
                Margin = new Thickness(0, 0, 20, 0),
                Tag = NoteButtonTag
            };
            Grid.SetColumn(btnNote, grid.ColumnDefinitions.Count - 1);
            btnNote.Click += (_, _) => Edit(PageInstanceLeft.McInstance, page.itemVersion, page);
            grid.Children.Add(btnNote);
            return btnNote;
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("添加实例概览备注按钮失败：" + ex);
            return null;
        }
    }

    public static void RefreshInstances()
    {
        try
        {
            // 实例选择页正在显示时，直接遍历已有列表项就地刷新标题；
            // 这样不会重建列表、闪烁或丢失滚动位置。
            var page = ModMain.frmSelectRight;
            if (page is not null && page.IsLoaded)
            {
                RefreshListItemsInPlace(page);
                return;
            }

            RefreshInstanceList();
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("刷新实例备注显示失败：" + ex);
        }
    }

    private static void RefreshListItemsInPlace(PageSelectRight page)
    {
        if (page.FindName("PanMain") is not Panel panMain) return;
        foreach (var item in FindListItems(panMain))
        {
            if (item.Tag is not McInstance instance) continue;
            ApplyNoteRun(item, InstanceNoteStore.Get(instance.PathInstance));
        }
    }

    private static IEnumerable<MyListItem> FindListItems(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is MyListItem item)
            {
                yield return item;
            }
            else
            {
                foreach (var nested in FindListItems(child))
                    yield return nested;
            }
        }
    }

    private static void RefreshInstanceList()
    {
        try
        {
            ModLoader.LoaderFolderRun(ModInstanceList.mcInstanceListLoader, ModFolder.mcFolderSelected,
                ModLoader.LoaderFolderRunType.ForceRun, 1, "versions");
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("刷新实例列表失败：" + ex);
        }
    }
}

/// <summary>
/// 实例选择页：列表项标题优先显示备注名。
/// </summary>
[Mixin("PCL.PageSelectRight")]
internal static class InstanceNoteSelectMixin
{
    [Inject("McVersionListItem", At = MixinAt.Tail)]
    private static void AfterCreateListItem([Arg(0)] McInstance mcInstance, [Return] ref MyListItem? result)
    {
        if (result is null || mcInstance is null) return;
        InstanceNoteUi.ApplyNoteRun(result, InstanceNoteStore.Get(mcInstance.PathInstance));
        InstanceNoteUi.AddNoteButton(result, mcInstance);
    }
}

/// <summary>
/// 实例概览页：在「修改实例描述」旁增加「修改备注」按钮，顶部实例信息同步显示备注。
/// </summary>
[Mixin("PCL.PageInstanceOverall")]
internal static class InstanceNoteOverallMixin
{
    [Inject("Reload", At = MixinAt.Tail)]
    private static void AfterReload([This] PageInstanceOverall page)
    {
        try
        {
            InstanceNoteUi.EnsureOverviewButton(page);
            var instance = PageInstanceLeft.McInstance;
            if (instance is null) return;
            InstanceNoteUi.ApplyNoteRun(page.itemVersion, InstanceNoteStore.Get(instance.PathInstance));
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("刷新实例概览备注失败：" + ex);
        }
    }
}

/// <summary>
/// 主页面：启动按钮下方的实例名优先显示备注名。
/// </summary>
[Mixin("PCL.PageLaunchLeft")]
internal static class InstanceNoteLaunchMixin
{
    [Inject("RefreshButtonsUI", At = MixinAt.Tail)]
    private static void AfterRefreshButtonsUI([This] PageLaunchLeft page)
    {
        try
        {
            var instance = ModInstanceList.McMcInstanceSelected;
            if (instance is null) return;
            var note = InstanceNoteStore.Get(instance.PathInstance);
            InstanceNoteUi.SetLaunchText(page, InstanceNoteUi.LabVersionField,
                string.IsNullOrWhiteSpace(note) ? instance.Name : note);
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("更新主页面实例备注显示失败：" + ex);
        }
    }

    [Inject("LaunchingRefresh", At = MixinAt.Tail)]
    private static void AfterLaunchingRefresh([This] PageLaunchLeft page)
    {
        try
        {
            var instance = ModInstanceList.McMcInstanceSelected;
            if (instance is null) return;
            var note = InstanceNoteStore.Get(instance.PathInstance);
            InstanceNoteUi.SetLaunchText(page, InstanceNoteUi.LabLaunchingNameField,
                string.IsNullOrWhiteSpace(note) ? instance.Name : note);
        }
        catch (Exception ex)
        {
            PluginBootstrap.WriteLog("更新启动页实例备注显示失败：" + ex);
        }
    }
}
