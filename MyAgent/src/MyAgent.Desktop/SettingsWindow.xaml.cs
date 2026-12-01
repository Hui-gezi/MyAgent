using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MyAgent.App;

namespace MyAgent.Desktop;

public partial class SettingsWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Dictionary<string, ProviderProfile> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _enabledProviderIds = new(StringComparer.OrdinalIgnoreCase);
    private string _activeProviderId = "mock";

    private sealed record ProviderListRow(
        string Id, string Name, string Model, string ProtocolLabel, bool IsEnabled, string StatusText, bool CanDisable);

    public SettingsWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        // MCP 状态是后台异步演进的（connecting→ready/failed）：订阅编队变化事件，
        // 列表随状态自动刷新，而不是只在点击操作时快照一次（否则"连接中"会一直挂着）。
        _vm.Mcp.Changed += OnMcpFleetChanged;
        Closed += (_, _) => _vm.Mcp.Changed -= OnMcpFleetChanged;
        var settings = vm.Settings;
        _activeProviderId = settings.Provider;
        foreach (var (id, profile) in settings.ProviderProfiles)
            _providers[id] = CopyProfile(profile);
        if (_providers.Count == 0)
        {
            var profile = new ProviderProfile { Name = settings.ActiveName, Protocol = settings.ActiveProtocol };
            _providers[_activeProviderId] = profile;
        }
        foreach (var id in settings.EnabledProviders)
        {
            if (_providers.ContainsKey(id)) _enabledProviderIds.Add(id);
        }
        if (_enabledProviderIds.Count == 0) _enabledProviderIds.Add(_activeProviderId);
        if (!_providers.ContainsKey(_activeProviderId) || !_enabledProviderIds.Contains(_activeProviderId))
            _activeProviderId = _enabledProviderIds.First();
        RefreshProviderList();
        foreach (ComboBoxItem item in ThemeBox.Items)
        {
            if ((string)item.Tag == settings.Theme)
            {
                ThemeBox.SelectedItem = item;
                break;
            }
        }
        foreach (ComboBoxItem item in PerformanceUsageBox.Items)
        {
            if ((string)item.Tag == settings.PerformanceUsage)
            {
                PerformanceUsageBox.SelectedItem = item;
                break;
            }
        }
        PerformanceUsageBox.SelectedItem ??= PerformanceUsageBox.Items[0];
        foreach (ComboBoxItem item in SendKeyBox.Items)
        {
            if ((string)item.Tag == settings.SendKey)
            {
                SendKeyBox.SelectedItem = item;
                break;
            }
        }
        SendKeyBox.SelectedItem ??= SendKeyBox.Items[0];
        foreach (ComboBoxItem item in PermissionPresetBox.Items)
        {
            if ((string)item.Tag == settings.PermissionPreset)
            {
                PermissionPresetBox.SelectedItem = item;
                break;
            }
        }
        PermissionPresetBox.SelectedItem ??= PermissionPresetBox.Items[0];
        foreach (ComboBoxItem item in SandboxModeBox.Items)
        {
            if ((string)item.Tag == settings.SandboxMode)
            {
                SandboxModeBox.SelectedItem = item;
                break;
            }
        }
        SandboxModeBox.SelectedItem ??= SandboxModeBox.Items[1];
        SandboxRootsBox.Text = string.Join(Environment.NewLine, settings.SandboxWritableRoots);
        RefreshMemoryInfo();
    }

    private static ProviderProfile CopyProfile(ProviderProfile profile) => new()
    {
        Name = profile.Name,
        Protocol = profile.Protocol,
        ApiKey = profile.ApiKey,
        BaseUrl = profile.BaseUrl,
        Model = profile.Model,
        ModelCatalog = [.. profile.ModelCatalog],
        Thinking = profile.Thinking,
        ContextWindow = profile.ContextWindow,
        MaxOutputTokens = profile.MaxOutputTokens,
        Effort = profile.Effort,
    };

    private static string ProtocolLabel(string protocol) => protocol switch
    {
        "anthropic" => "Anthropic",
        "mock" => "Mock",
        _ => "OpenAI Compatible",
    };

    private void RefreshProviderList()
    {
        ProviderList.ItemsSource = _providers
            .OrderBy(pair => pair.Key == _activeProviderId ? 0 : 1)
            .ThenBy(pair => _enabledProviderIds.Contains(pair.Key) ? 0 : 1)
            .ThenBy(pair => pair.Value.Name, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new ProviderListRow(
                pair.Key,
                pair.Value.Name,
                string.IsNullOrWhiteSpace(pair.Value.Model) ? "未选择模型" : pair.Value.Model,
                ProtocolLabel(pair.Value.Protocol),
                _enabledProviderIds.Contains(pair.Key),
                _enabledProviderIds.Contains(pair.Key) ? "已启用" : "未启用",
                _enabledProviderIds.Contains(pair.Key) && _enabledProviderIds.Count > 1))
            .ToList();
        ProviderList.Items.Refresh();
    }

    private void EditProvider_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string id }) EditProvider(id);
    }

    private void ProviderMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        ProviderActionPopup.DataContext = button.DataContext;
        ProviderActionPopup.PlacementTarget = this;
        var anchor = button.TranslatePoint(new Point(0, button.ActualHeight), this);
        ProviderActionPopup.HorizontalOffset = anchor.X + button.ActualWidth - ProviderActionPopup.Width;
        ProviderActionPopup.VerticalOffset = anchor.Y + 6;
        ProviderActionPopup.IsOpen = true;
    }

    private void EditProviderMenu_Click(object sender, RoutedEventArgs e)
    {
        ProviderActionPopup.IsOpen = false;
        if (sender is FrameworkElement { Tag: string id }) EditProvider(id);
    }

    private void DeleteProviderMenu_Click(object sender, RoutedEventArgs e)
    {
        ProviderActionPopup.IsOpen = false;
        if (sender is not FrameworkElement { Tag: string id } ||
            !_providers.TryGetValue(id, out var provider)) return;
        if (ConfirmWindow.Ask(
            this,
            "删除模型配置",
            $"确定删除「{provider.Name}」吗？此操作在设置页保存后生效。",
            "删除",
            danger: true))
            DeleteProvider(id);
    }

    private void EditProvider(string id)
    {
        if (!_providers.TryGetValue(id, out var provider)) return;
        var dialog = new ModelConfigWindow(CopyProfile(provider), false, _providers.Values.Select(p => p.Name)) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (dialog.DeleteRequested)
        {
            DeleteProvider(id);
            return;
        }
        if (dialog.Profile is { } profile)
        {
            _providers[id] = profile;
            RefreshProviderList();
        }
    }

    private void ToggleProviderEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } || !_providers.ContainsKey(id)) return;
        if (_enabledProviderIds.Contains(id))
        {
            if (_enabledProviderIds.Count == 1)
            {
                _vm.Toast("至少需要启用一个模型。", true);
                RefreshProviderList();
                return;
            }
            _enabledProviderIds.Remove(id);
            if (_activeProviderId == id)
                _activeProviderId = _enabledProviderIds.First();
        }
        else
        {
            _enabledProviderIds.Add(id);
        }
        RefreshProviderList();
    }

    private void AddProvider_Click(object sender, RoutedEventArgs e)
    {
        var draft = new ProviderProfile
        {
            Name = "新模型",
            Protocol = "openai-compat",
            Model = "deepseek-chat",
        };
        var dialog = new ModelConfigWindow(draft, true, _providers.Values.Select(p => p.Name)) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Profile is not { } profile) return;
        var id = $"provider-{Guid.NewGuid():N}";
        _providers[id] = profile;
        _enabledProviderIds.Add(id);
        _activeProviderId = id;
        RefreshProviderList();
    }

    private void DeleteProvider(string id)
    {
        if (!_providers.ContainsKey(id)) return;
        if (_providers.Count == 1)
        {
            _vm.Toast("至少需要保留一个模型配置。", true);
            return;
        }
        _providers.Remove(id);
        _enabledProviderIds.Remove(id);
        if (_activeProviderId == id || !_providers.ContainsKey(_activeProviderId))
            _activeProviderId = _enabledProviderIds.FirstOrDefault() ?? _providers.Keys.First();
        if (_enabledProviderIds.Count == 0) _enabledProviderIds.Add(_activeProviderId);
        RefreshProviderList();
    }

    private void NavModel_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(ModelPanel);
        SelectNav(NavModel);
    }

    private void NavAppearance_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(AppearancePanel);
        SelectNav(NavAppearance);
    }

    private void NavPermission_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(PermissionPanel);
        SelectNav(NavPermission);
    }

    private void NavData_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(DataPanel);
        SelectNav(NavData);
        RefreshDataHome();
    }

    private void NavArchive_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(ArchivePanel);
        SelectNav(NavArchive);
        RefreshArchive();
    }

    private void NavSkills_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(SkillsPanel);
        SelectNav(NavSkills);
        RefreshSkillHome();
        RefreshSkillList();
    }

    private void NavMcp_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(McpPanel);
        SelectNav(NavMcp);
        RefreshMcpList();
    }

    private void NavMemory_Click(object sender, RoutedEventArgs e)
    {
        ShowPanel(MemoryPanel);
        SelectNav(NavMemory);
        RefreshMemoryInfo();
    }

    private void ShowPanel(FrameworkElement visible)
    {
        ModelPanel.Visibility = ReferenceEquals(visible, ModelPanel) ? Visibility.Visible : Visibility.Collapsed;
        AppearancePanel.Visibility = ReferenceEquals(visible, AppearancePanel) ? Visibility.Visible : Visibility.Collapsed;
        PermissionPanel.Visibility = ReferenceEquals(visible, PermissionPanel) ? Visibility.Visible : Visibility.Collapsed;
        DataPanel.Visibility = ReferenceEquals(visible, DataPanel) ? Visibility.Visible : Visibility.Collapsed;
        ArchivePanel.Visibility = ReferenceEquals(visible, ArchivePanel) ? Visibility.Visible : Visibility.Collapsed;
        SkillsPanel.Visibility = ReferenceEquals(visible, SkillsPanel) ? Visibility.Visible : Visibility.Collapsed;
        McpPanel.Visibility = ReferenceEquals(visible, McpPanel) ? Visibility.Visible : Visibility.Collapsed;
        MemoryPanel.Visibility = ReferenceEquals(visible, MemoryPanel) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>切换左侧导航选中态：选中项 Tag="selected"，模板触发器据此更新背景与前景色。</summary>
    private void SelectNav(Button selected)
    {
        NavModel.Tag = ReferenceEquals(selected, NavModel) ? "selected" : null;
        NavAppearance.Tag = ReferenceEquals(selected, NavAppearance) ? "selected" : null;
        NavPermission.Tag = ReferenceEquals(selected, NavPermission) ? "selected" : null;
        NavData.Tag = ReferenceEquals(selected, NavData) ? "selected" : null;
        NavArchive.Tag = ReferenceEquals(selected, NavArchive) ? "selected" : null;
        NavSkills.Tag = ReferenceEquals(selected, NavSkills) ? "selected" : null;
        NavMcp.Tag = ReferenceEquals(selected, NavMcp) ? "selected" : null;
        NavMemory.Tag = ReferenceEquals(selected, NavMemory) ? "selected" : null;
    }

    /* ===== 技能页：安装目录（独立于数据目录）+ 技能列表 ===== */

    private sealed record SkillRowVm(
        string Name, string Description, string TriggerLabel,
        bool IsEnabled, bool HasIssues, string IssuesText, bool CanToggle);

    /// <summary>当前生效的技能目录：MYAGENT_SKILLS > settings.skillHome > 锚点/skills（与启动解析一致）。</summary>
    private string EffectiveSkillHome
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("MYAGENT_SKILLS");
            if (!string.IsNullOrEmpty(env)) return env;
            var configured = _vm.Settings.SkillHome;
            return string.IsNullOrEmpty(configured)
                ? System.IO.Path.Combine(MyAgent.Sessions.SessionStore.DefaultHome, "skills")
                : configured;
        }
    }

    private void RefreshSkillHome()
    {
        var env = Environment.GetEnvironmentVariable("MYAGENT_SKILLS");
        var configured = _vm.Settings.SkillHome;
        SkillHomeText.Text = EffectiveSkillHome;
        SkillHomeSourceText.Text = !string.IsNullOrEmpty(env)
            ? (string.IsNullOrEmpty(configured)
                ? "来自环境变量 MYAGENT_SKILLS（本次运行强制指定）。"
                : $"来自环境变量 MYAGENT_SKILLS，覆盖了你在设置中配置的目录：{configured}")
            : (string.IsNullOrEmpty(configured)
                ? "默认位置（配置目录下的 skills，与数据目录独立）。"
                : "来自你在设置中配置的目录。");
        SkillHomeSourceText.SetResourceReference(ForegroundProperty,
            !string.IsNullOrEmpty(env) ? "Warning" : "TextTertiary");
        ResetSkillHomeBtn.Visibility = string.IsNullOrEmpty(configured) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OpenSkillHome_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = EffectiveSkillHome;
            System.IO.Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetSkillStatus($"无法打开目录：{ex.Message}", true);
        }
    }

    private void ChangeSkillHome_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择技能安装目录（每个技能一个文件夹 + SKILL.md）",
            InitialDirectory = EffectiveSkillHome,
        };
        if (dialog.ShowDialog(this) != true) return;
        ApplySkillHome(dialog.FolderName);
    }

    private void ResetSkillHome_Click(object sender, RoutedEventArgs e) => ApplySkillHome("");

    private void ApplySkillHome(string target)
    {
        var anchor = System.IO.Path.Combine(MyAgent.Sessions.SessionStore.DefaultHome, "skills");
        var normalized = target.Length == 0 ? "" : target.TrimEnd('\\', '/');
        var current = _vm.Settings.SkillHome;
        if (string.Equals(normalized, current, StringComparison.OrdinalIgnoreCase))
        {
            SetSkillStatus("目录未变化。", false);
            return;
        }
        if (string.Equals(normalized, anchor.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            normalized = "";

        // 与数据目录同款：当场校验可写（建目录 + 试写临时文件），失败立即报错不落盘。
        if (normalized.Length > 0 && !MyAgent.App.SettingsService.TryProbeWritable(normalized, out var probeError))
        {
            SetSkillStatus($"目标目录不可写：{probeError}", true);
            return;
        }

        var migrateFrom = EffectiveSkillHome;
        var display = normalized.Length == 0 ? anchor : normalized;
        var message = normalized.Length == 0
            ? $"恢复默认技能目录？\n\n{anchor}\n\n下次启动时会把当前目录（{migrateFrom}）中的技能合并迁移到默认目录；旧目录文件保留，不会被删除。"
            : $"将技能安装目录改为：\n\n{display}\n\n下次启动时会把当前目录（{migrateFrom}）中的技能合并迁移到新目录；旧目录文件保留，不会被删除。";
        if (!ConfirmWindow.Ask(this, "更改技能目录", message, "更改"))
            return;

        _vm.UpdateSettings(new { skillHome = normalized, skillHomeMigrateFrom = migrateFrom });
        RefreshSkillHome();
        var env = Environment.GetEnvironmentVariable("MYAGENT_SKILLS");
        var saved = string.IsNullOrEmpty(env)
            ? "已保存。重启应用后生效：启动时会先把现有技能自动迁移到新目录。"
            : "已保存。但当前存在 MYAGENT_SKILLS 环境变量，本次运行仍使用它指向的目录；清除该变量并重启后，你的设置与技能迁移才会生效。";
        SetSkillStatus(saved, false);
        // 保存成功后再弹一次提示框（用户要求：修改后明确提示重启生效）。
        ConfirmWindow.Ask(this, "技能目录已保存", saved, "知道了", confirmOnly: true);
    }

    private void SetSkillStatus(string text, bool isError)
    {
        SkillHomeStatus.Text = text;
        SkillHomeStatus.SetResourceReference(ForegroundProperty, isError ? "Danger" : "Success");
    }

    private void RefreshSkillList()
    {
        var disabled = _vm.Settings.DisabledSkills;
        var rows = _vm.ListSkills()
            .Select(s => new SkillRowVm(
                s.Name,
                s.Description.Length > 0 ? s.Description : "（无描述）",
                s.Suppressed ? "未生效（同名冲突）" : s.DisableModelInvocation ? "仅 / 手动触发" : "自动 + / 手动",
                !disabled.Contains(s.Name, StringComparer.OrdinalIgnoreCase),
                s.Issues.Count > 0,
                string.Join("；", s.Issues),
                !s.Suppressed))
            .ToList();
        SkillList.ItemsSource = rows;
        SkillEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SkillToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SkillRowVm row }) return;
        if (!row.CanToggle) return; // 冲突落选行不生效，开关无意义
        var disabled = _vm.Settings.DisabledSkills.ToList();
        var isChecked = (sender as System.Windows.Controls.CheckBox)?.IsChecked == true;
        if (isChecked) disabled.RemoveAll(d => string.Equals(d, row.Name, StringComparison.OrdinalIgnoreCase));
        else if (!disabled.Contains(row.Name, StringComparer.OrdinalIgnoreCase)) disabled.Add(row.Name);
        // 开关即时生效：DynamicSections 每请求重渲染技能目录，下一轮对话就是新状态。
        _vm.UpdateSettings(new { disabledSkills = disabled });
        RefreshSkillList();
    }

    private void RefreshSkills_Click(object sender, RoutedEventArgs e)
    {
        _vm.ReloadSkills();
        RefreshSkillList();
        SetSkillStatus("已重新扫描技能目录。", false);
    }

    private void NewSkill_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new RenameWindow("", "新建技能（名称：小写字母/数字/连字符）") { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var name = dialog.NewTitle.Trim().ToLowerInvariant();
        if (!MyAgent.Skills.SkillCatalog.IsValidName(name))
        {
            SetSkillStatus("名称不符合规范：只能用小写字母、数字、连字符（≤64 字符），例如 code-review。", true);
            return;
        }
        try
        {
            var dir = System.IO.Path.Combine(EffectiveSkillHome, name);
            if (System.IO.Directory.Exists(dir))
            {
                SetSkillStatus($"技能「{name}」已存在。", true);
                return;
            }
            System.IO.Directory.CreateDirectory(dir);
            var file = System.IO.Path.Combine(dir, MyAgent.Skills.SkillCatalog.SkillFileName);
            System.IO.File.WriteAllText(file, $"""
                ---
                name: {name}
                description: 写明这个技能做什么、什么时候用（模型据此自动触发；≤1024 字符）。
                # disable-model-invocation: true   # 取消注释 = 仅 / 手动触发，模型不会自动用
                # allowed-tools: read, bash        # 取消注释 = 技能执行期间只允许这些工具（自动补 read/skill）
                # argument-hint: [参数提示]         # / 补全选中后显示的参数提示
                ---
                # {name}

                在这里写技能的完整指令（建议 ≤500 行；长内容拆成同目录附属文件，让模型按需 read）。
                """);
            _vm.ReloadSkills();
            RefreshSkillList();
            SetSkillStatus($"已创建技能「{name}」，正在打开 SKILL.md 编辑。", false);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = file,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetSkillStatus($"创建失败：{ex.Message}", true);
        }
    }

    /* ===== 归档会话页：列表 + 恢复 / 删除 ===== */

    private sealed record ArchiveRow(string Id, string Title, string Cwd, string UpdatedText);

    private void RefreshArchive()
    {
        var rows = _vm.ListArchivedSessions()
            .Select(s => new ArchiveRow(
                s.Id,
                string.IsNullOrEmpty(s.Title) ? "New Session" : s.Title!,
                s.Cwd,
                s.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")))
            .ToList();
        ArchiveList.ItemsSource = rows;
        ArchiveEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ArchiveCountText.Text = rows.Count == 0 ? "" : $"共 {rows.Count} 个归档会话";
    }

    private void ArchiveRestore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ArchiveRow row }) return;
        _vm.UnarchiveSession(row.Id);
        RefreshArchive();
    }

    private async void ArchiveDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ArchiveRow row }) return;
        if (ConfirmWindow.Ask(this, "删除会话", $"删除归档会话「{row.Title}」？删除后不可恢复。", "删除", danger: true))
        {
            await _vm.DeleteSession(row.Id);
            RefreshArchive();
        }
    }

    /* ===== 数据页：会话/定时任务/日志的数据目录（settings.json 永远住在锚点） ===== */

    /// <summary>当前生效的数据目录：MYAGENT_HOME > settings.dataHome > 锚点（与启动解析一致）。</summary>
    private string EffectiveDataHome
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("MYAGENT_HOME");
            if (!string.IsNullOrEmpty(env)) return env;
            var configured = _vm.Settings.DataHome;
            return string.IsNullOrEmpty(configured) ? MyAgent.Sessions.SessionStore.DefaultHome : configured;
        }
    }

    private void RefreshDataHome()
    {
        var env = Environment.GetEnvironmentVariable("MYAGENT_HOME");
        var configured = _vm.Settings.DataHome;
        DataHomeText.Text = EffectiveDataHome;
        // 来源说明：让"谁赢了"可见，残留环境变量造成的歧义一眼看穿。
        DataHomeSourceText.Text = !string.IsNullOrEmpty(env)
            ? (string.IsNullOrEmpty(configured)
                ? "来自环境变量 MYAGENT_HOME（本次运行强制指定）。"
                : $"来自环境变量 MYAGENT_HOME，覆盖了你在设置中配置的目录：{configured}")
            : (string.IsNullOrEmpty(configured)
                ? "默认位置（与配置目录相同）。"
                : "来自你在设置中配置的目录。");
        DataHomeSourceText.SetResourceReference(ForegroundProperty,
            !string.IsNullOrEmpty(env) ? "Warning" : "TextTertiary");
        ResetDataHomeBtn.Visibility = string.IsNullOrEmpty(configured) ? Visibility.Collapsed : Visibility.Visible;
        // 有对话在运行：按钮直接置灰，并说明原因（点击路径上还有二次拦截兜底）。
        var running = _vm.AnySessionRunning;
        ChangeDataHomeBtn.IsEnabled = !running;
        ResetDataHomeBtn.IsEnabled = !running;
        ChangeDataHomeBtn.ToolTip = running ? "有对话正在运行，等所有对话结束后才能更改数据目录。" : null;
        ResetDataHomeBtn.ToolTip = running ? "有对话正在运行，等所有对话结束后才能更改数据目录。" : null;
        if (running)
            SetDataStatus("有对话正在运行，暂时无法更改数据目录。请等待所有对话结束后再试。", true);
    }

    private void OpenDataHome_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = EffectiveDataHome;
            System.IO.Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            SetDataStatus($"无法打开目录：{ex.Message}", true);
        }
    }

    private void ChangeDataHome_Click(object sender, RoutedEventArgs e)
    {
        if (BlockWhileRunning()) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择数据目录（会话、定时任务与日志）",
            InitialDirectory = EffectiveDataHome,
        };
        if (dialog.ShowDialog(this) != true) return;
        ApplyDataHome(dialog.FolderName);
    }

    private void ResetDataHome_Click(object sender, RoutedEventArgs e)
    {
        if (BlockWhileRunning()) return;
        ApplyDataHome("");
    }

    /// <summary>有对话正在运行时禁止修改数据目录：迁移要挪动会话文件，
    /// 必须等所有对话（含后台/子代理会话）结束后才能改。</summary>
    private bool BlockWhileRunning()
    {
        if (!_vm.AnySessionRunning) return false;
        SetDataStatus("有对话正在运行，暂时无法更改数据目录。请等待所有对话结束（或手动停止）后再试。", true);
        ConfirmWindow.Ask(this, "对话正在运行",
            "当前有对话正在运行，无法更改数据目录。\n\n更改数据目录需要在下次启动时迁移会话数据，正在写入的会话文件不能迁移。\n请等待所有对话结束（或手动停止）后再修改。",
            "知道了", confirmOnly: true);
        return true;
    }

    private void ApplyDataHome(string target)
    {
        // 目录选择/确认期间可能有对话开始运行，落盘前再查一次。
        if (BlockWhileRunning()) return;
        var anchor = MyAgent.Sessions.SessionStore.DefaultHome;
        var normalized = target.Length == 0 ? "" : target.TrimEnd('\\', '/');
        var current = _vm.Settings.DataHome;
        if (string.Equals(normalized, current, StringComparison.OrdinalIgnoreCase))
        {
            SetDataStatus("目录未变化。", false);
            return;
        }
        // 与锚点相同视同恢复默认：存空串，避免把默认路径固化进配置。
        if (string.Equals(normalized, anchor.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            normalized = "";

        // 切换前当场校验可写（建目录 + 试写临时文件），失败立即报错。
        if (normalized.Length > 0 && !MyAgent.App.SettingsService.TryProbeWritable(normalized, out var probeError))
        {
            SetDataStatus($"目标目录不可写：{probeError}", true);
            return;
        }

        // 迁移来源 = 当前实际生效的数据目录（重启后从这里把旧数据合并进新目录）。
        var migrateFrom = EffectiveDataHome;
        var display = normalized.Length == 0 ? anchor : normalized;
        var message = normalized.Length == 0
            ? $"恢复默认数据目录？\n\n{anchor}\n\n下次启动时会把当前目录（{migrateFrom}）中的会话、定时任务与日志合并迁移到默认目录；旧目录文件保留，不会被删除。"
            : $"将会话、定时任务与日志的数据目录改为：\n\n{display}\n\n下次启动时会把当前目录（{migrateFrom}）中的会话、定时任务与日志合并迁移到新目录，历史对话不会丢失；旧目录文件保留，不会被删除。";
        if (!ConfirmWindow.Ask(this, "更改数据目录", message, "更改"))
            return;

        _vm.UpdateSettings(new { dataHome = normalized, dataHomeMigrateFrom = migrateFrom });
        RefreshDataHome();
        var env = Environment.GetEnvironmentVariable("MYAGENT_HOME");
        SetDataStatus(string.IsNullOrEmpty(env)
            ? "已保存。重启应用后生效：启动时会先把现有数据自动迁移到新目录。"
            : "已保存。但当前存在 MYAGENT_HOME 环境变量，本次运行仍使用它指向的目录；清除该变量并重启后，你的设置与数据迁移才会生效。", false);
    }

    private void SetDataStatus(string text, bool isError)
    {
        DataHomeStatus.Text = text;
        DataHomeStatus.SetResourceReference(ForegroundProperty, isError ? "Danger" : "Success");
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        foreach (var (id, profile) in _providers)
        {
            if (string.IsNullOrWhiteSpace(profile.Name) || string.IsNullOrWhiteSpace(profile.Model))
            {
                _vm.Toast("每个模型配置都需要名称和模型。", true);
                return;
            }
            if (!MyAgent.App.HarnessSettings.IsSupportedProtocol(profile.Protocol) ||
                profile.ContextWindow < 8192 || profile.MaxOutputTokens < 256)
            {
                _vm.Toast("模型协议、上下文窗口或最大输出 tokens 不合法。", true);
                return;
            }
        }
        var duplicateName = _providers.Values
            .GroupBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateName is not null)
        {
            _vm.Toast($"配置名称「{duplicateName.Key}」重复，请使用不同名称区分模型。", true);
            return;
        }
        if (_enabledProviderIds.Count == 0 || !_providers.ContainsKey(_activeProviderId) ||
            !_enabledProviderIds.Contains(_activeProviderId))
        {
            _vm.Toast("请至少启用一个模型，并选择有效的当前配置。", true);
            return;
        }
        var active = _providers[_activeProviderId];
        var enabledProviders = _providers.Keys.Where(_enabledProviderIds.Contains).ToList();
        try
        {
            _vm.UpdateSettings(new
            {
                provider = _activeProviderId,
                enabledProviders,
                providerProfiles = _providers,
                apiKey = active.ApiKey,
                baseUrl = active.BaseUrl,
                model = active.Model,
                thinking = active.Thinking,
                contextWindow = active.ContextWindow,
                maxOutputTokens = active.MaxOutputTokens,
                effort = active.Effort,
                theme = (ThemeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "system",
                performanceUsage = (PerformanceUsageBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "detailed",
                sendKey = (SendKeyBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "enter",
                modelCatalog = active.ModelCatalog,
                modelCatalogProvider = _activeProviderId,
                permissionPreset = (PermissionPresetBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "workspace-write",
                sandboxMode = (SandboxModeBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "workspace-write",
                sandboxWritableRoots = SandboxRootsBox.Text
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => l.TrimEnd('\r'))
                    .Where(l => l.Length > 0)
                    .ToList(),
            });
        }
        catch (Exception ex)
        {
            _vm.Toast($"保存失败：{ex.Message}", true);
            return;
        }
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    /* ===== MCP 页：服务器列表 + 添加/编辑表单 + JSON 导入 + 测试连接 ===== */

    private sealed record McpRowVm(
        string Name, string TransportLabel, bool IsEnabled,
        string StatusText, System.Windows.Media.Brush StatusBrush,
        bool HasError, string ErrorText, bool CanRestart);

    private string? _mcpEditingName; // null = 新增；非 null = 编辑该条目

    private System.Windows.Media.Brush McpBrush(string key) =>
        (System.Windows.Media.Brush)FindResource(key);

    private void RefreshMcpList()
    {
        var configs = _vm.Settings.McpServers;
        McpEmptyText.Visibility = configs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var rows = new List<McpRowVm>();
        foreach (var config in configs)
        {
            var connection = _vm.Mcp.Get(config.Name);
            var status = connection?.Status ?? "disabled";
            var (statusText, brushKey) = status switch
            {
                "ready" => ($"已连接 · {connection!.Tools.Count} 个工具" +
                            (connection.SupportsResources ? " · 支持资源" : ""), "Success"),
                "connecting" => ("连接中…", "Warning"),
                "failed" => (connection?.Exhausted == true ? "连接失败（重连预算耗尽，可手动重连）" : "连接失败，自动重连中", "Danger"),
                _ => ("已停用", "TextTertiary"),
            };
            var error = connection?.Error;
            rows.Add(new McpRowVm(
                config.Name,
                config.Transport == "http" ? "http" : "stdio",
                config.Enabled,
                statusText,
                McpBrush(brushKey),
                !string.IsNullOrEmpty(error),
                error ?? "",
                config.Enabled && status == "failed"));
        }
        McpList.ItemsSource = rows;
    }

    private void OnMcpFleetChanged() =>
        Dispatcher.BeginInvoke(() => { if (IsLoaded) RefreshMcpList(); });

    private void McpRefresh_Click(object sender, RoutedEventArgs e) => RefreshMcpList();

    private void McpToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: McpRowVm row } box) return;
        // B3 fix: deep-copy before mutating — a shallow ToList() shares entry objects with
        // the live settings, so a failed validation would leave memory/disk inconsistent.
        var configs = _vm.Settings.McpServers.Select(CloneMcpConfig).ToList();
        var entry = configs.FirstOrDefault(c => c.Name == row.Name);
        if (entry is null) return;
        entry.Enabled = box.IsChecked == true;
        try
        {
            _vm.UpdateSettings(new { mcpServers = configs });
        }
        catch (MyAgent.Core.HarnessError ex)
        {
            ConfirmWindow.Ask(this, "切换失败", ex.Message, "知道了", confirmOnly: true);
        }
        RefreshMcpList();
    }

    private static MyAgent.Mcp.McpServerConfig CloneMcpConfig(MyAgent.Mcp.McpServerConfig c) => new()
    {
        Name = c.Name,
        Enabled = c.Enabled,
        Transport = c.Transport,
        Command = c.Command,
        Args = [.. c.Args],
        Env = new Dictionary<string, string>(c.Env),
        Cwd = c.Cwd,
        Url = c.Url,
        Headers = new Dictionary<string, string>(c.Headers),
        TimeoutSeconds = c.TimeoutSeconds,
    };

    private void McpAdd_Click(object sender, RoutedEventArgs e)
    {
        _mcpEditingName = null;
        McpEditorTitle.Text = "添加服务器";
        McpNameBox.Text = "";
        McpNameBox.IsEnabled = true;
        McpTransportBox.SelectedIndex = 0;
        McpCommandBox.Text = "";
        McpArgsBox.Text = "";
        McpEnvBox.Text = "";
        McpCwdBox.Text = "";
        McpUrlBox.Text = "";
        McpHeadersBox.Text = "";
        McpTimeoutBox.Text = "60";
        McpEditorError.Visibility = Visibility.Collapsed;
        McpImportPanel.Visibility = Visibility.Collapsed;
        McpEditorPanel.Visibility = Visibility.Visible;
    }

    private void McpEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: McpRowVm row }) return;
        var config = _vm.Settings.McpServers.FirstOrDefault(c => c.Name == row.Name);
        if (config is null) return;
        _mcpEditingName = config.Name;
        McpEditorTitle.Text = $"编辑服务器：{config.Name}";
        McpNameBox.Text = config.Name;
        McpNameBox.IsEnabled = false; // 名称即身份：改名 = 删旧建新，避免历史工具名漂移
        McpTransportBox.SelectedIndex = config.Transport == "http" ? 1 : 0;
        McpCommandBox.Text = config.Command;
        McpArgsBox.Text = string.Join(Environment.NewLine, config.Args);
        McpEnvBox.Text = string.Join(Environment.NewLine, config.Env.Select(p => $"{p.Key}={p.Value}"));
        McpCwdBox.Text = config.Cwd;
        McpUrlBox.Text = config.Url;
        McpHeadersBox.Text = string.Join(Environment.NewLine, config.Headers.Select(p => $"{p.Key}: {p.Value}"));
        McpTimeoutBox.Text = config.TimeoutSeconds.ToString();
        McpEditorError.Visibility = Visibility.Collapsed;
        McpImportPanel.Visibility = Visibility.Collapsed;
        McpEditorPanel.Visibility = Visibility.Visible;
    }

    private void McpTransport_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (McpStdioFields is null || McpHttpFields is null) return;
        var isHttp = (McpTransportBox.SelectedItem as ComboBoxItem)?.Tag as string == "http";
        McpStdioFields.Visibility = isHttp ? Visibility.Collapsed : Visibility.Visible;
        McpHttpFields.Visibility = isHttp ? Visibility.Visible : Visibility.Collapsed;
    }

    private void McpCancelEdit_Click(object sender, RoutedEventArgs e)
    {
        McpEditorPanel.Visibility = Visibility.Collapsed;
        _mcpEditingName = null;
    }

    private void McpSaveEntry_Click(object sender, RoutedEventArgs e)
    {
        var isHttp = (McpTransportBox.SelectedItem as ComboBoxItem)?.Tag as string == "http";
        var config = new MyAgent.Mcp.McpServerConfig
        {
            Name = McpNameBox.Text.Trim(),
            Transport = isHttp ? "http" : "stdio",
            Enabled = _mcpEditingName is null
                || _vm.Settings.McpServers.FirstOrDefault(c => c.Name == _mcpEditingName)?.Enabled != false,
            Command = isHttp ? "" : McpCommandBox.Text.Trim(),
            Args = isHttp ? [] : SplitLines(McpArgsBox.Text),
            Env = isHttp ? new() : ParseKeyValue(McpEnvBox.Text, '='),
            Cwd = isHttp ? "" : McpCwdBox.Text.Trim(),
            Url = isHttp ? McpUrlBox.Text.Trim() : "",
            Headers = isHttp ? ParseKeyValue(McpHeadersBox.Text, ':') : new(),
            TimeoutSeconds = int.TryParse(McpTimeoutBox.Text.Trim(), out var seconds) ? seconds : 60,
        };
        if (config.Validate() is { } error)
        {
            McpEditorError.Text = error;
            McpEditorError.Visibility = Visibility.Visible;
            return;
        }
        var configs = _vm.Settings.McpServers.Where(c => c.Name != _mcpEditingName && c.Name != config.Name).ToList();
        configs.Add(config);
        try
        {
            _vm.UpdateSettings(new { mcpServers = configs });
        }
        catch (MyAgent.Core.HarnessError ex)
        {
            McpEditorError.Text = ex.Message;
            McpEditorError.Visibility = Visibility.Visible;
            return;
        }
        McpEditorPanel.Visibility = Visibility.Collapsed;
        _mcpEditingName = null;
        RefreshMcpList();
    }

    private void McpDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: McpRowVm row }) return;
        if (!ConfirmWindow.Ask(this, "删除 MCP 服务器",
                $"删除服务器「{row.Name}」？其工具将从所有会话移除，配置不可恢复。", "删除", danger: true))
            return;
        var configs = _vm.Settings.McpServers.Where(c => c.Name != row.Name).ToList();
        _vm.UpdateSettings(new { mcpServers = configs });
        RefreshMcpList();
    }

    private async void McpRestart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: McpRowVm row }) return;
        try
        {
            await _vm.Mcp.RestartAsync(row.Name);
        }
        catch (Exception ex)
        {
            // async void: an escaping exception reaches only the global crash dialog.
            ConfirmWindow.Ask(this, "重连失败", ex.Message, "知道了", confirmOnly: true);
        }
        RefreshMcpList();
    }

    private async void McpProbe_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: McpRowVm row } button) return;
        var config = _vm.Settings.McpServers.FirstOrDefault(c => c.Name == row.Name);
        if (config is null) return;
        button.IsEnabled = false;
        try
        {
            var result = await MyAgent.Mcp.McpService.ProbeAsync(config);
            var message = result.Ok
                ? $"连接成功。\n服务器：{result.ServerTitle}\n工具（{result.ToolNames.Count}）：\n{string.Join("\n", result.ToolNames.Take(30))}" +
                  (result.ToolNames.Count > 30 ? $"\n…共 {result.ToolNames.Count} 个" : "")
                : $"连接失败：{result.Error}";
            ConfirmWindow.Ask(this, $"测试连接：{row.Name}", message, "知道了", confirmOnly: true);
        }
        catch (Exception ex)
        {
            ConfirmWindow.Ask(this, $"测试连接：{row.Name}", $"探测异常：{ex.Message}", "知道了", confirmOnly: true);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void McpImport_Click(object sender, RoutedEventArgs e)
    {
        McpImportBox.Text = "";
        McpImportError.Visibility = Visibility.Collapsed;
        McpEditorPanel.Visibility = Visibility.Collapsed;
        McpExportPanel.Visibility = Visibility.Collapsed;
        McpImportPanel.Visibility = Visibility.Visible;
    }

    /* ---- JSON 导出：社区通用 {"mcpServers":{name:{…}}} 格式，与导入完全对称 ---- */

    private void McpExport_Click(object sender, RoutedEventArgs e)
    {
        McpEditorPanel.Visibility = Visibility.Collapsed;
        McpImportPanel.Visibility = Visibility.Collapsed;
        RenderMcpExport();
        McpExportPanel.Visibility = Visibility.Visible;
    }

    private void McpExportOption_Changed(object sender, RoutedEventArgs e)
    {
        // XAML 初始化时 Checked 事件先于面板字段就绪，防 null。
        if (McpExportBox is not null && McpExportPanel.Visibility == Visibility.Visible)
            RenderMcpExport();
    }

    private void RenderMcpExport()
    {
        var includeKeys = McpExportKeysBox.IsChecked == true;
        var enabledOnly = McpExportEnabledOnlyBox.IsChecked == true;
        var servers = _vm.Settings.McpServers
            .Where(c => !enabledOnly || c.Enabled)
            .ToDictionary(
                c => c.Name,
                c => BuildExportEntry(c, includeKeys),
                StringComparer.Ordinal);
        var payload = new Dictionary<string, object> { ["mcpServers"] = servers };
        McpExportBox.Text = System.Text.Json.JsonSerializer.Serialize(payload,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Community shape: stdio → command/args/env/cwd; http → type/url/headers.
    /// Keys masked as "***" when the user opts out (share-safe export).</summary>
    private static object BuildExportEntry(MyAgent.Mcp.McpServerConfig config, bool includeKeys)
    {
        string Mask(string value) => includeKeys ? value : "***";
        if (config.Transport == "http")
        {
            var entry = new Dictionary<string, object>
            {
                ["type"] = "http",
                ["url"] = config.Url,
            };
            if (config.Headers.Count > 0)
                entry["headers"] = config.Headers.ToDictionary(p => p.Key, p => Mask(p.Value));
            if (!config.Enabled) entry["enabled"] = false;
            if (config.TimeoutSeconds != 60) entry["timeoutSeconds"] = config.TimeoutSeconds;
            return entry;
        }
        else
        {
            var entry = new Dictionary<string, object>
            {
                ["command"] = config.Command,
            };
            if (config.Args.Count > 0) entry["args"] = config.Args;
            if (config.Env.Count > 0)
                entry["env"] = config.Env.ToDictionary(p => p.Key, p => Mask(p.Value));
            if (config.Cwd.Length > 0) entry["cwd"] = config.Cwd;
            if (!config.Enabled) entry["enabled"] = false;
            if (config.TimeoutSeconds != 60) entry["timeoutSeconds"] = config.TimeoutSeconds;
            return entry;
        }
    }

    private void McpExportCopy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(McpExportBox.Text);
            _vm.Toast("MCP 配置已复制到剪贴板", false);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // 剪贴板被其他进程占用：提示手动复制，不崩窗口。
            _vm.Toast("剪贴板被占用，请在文本框中手动全选复制", true);
        }
    }

    private void McpExportSave_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出 MCP 配置",
            FileName = "mcp-servers.json",
            Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
            DefaultExt = ".json",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            System.IO.File.WriteAllText(dialog.FileName, McpExportBox.Text);
            _vm.Toast($"已导出到 {dialog.FileName}", false);
        }
        catch (Exception ex)
        {
            _vm.Toast($"导出失败：{ex.Message}", true);
        }
    }

    private void McpExportClose_Click(object sender, RoutedEventArgs e)
    {
        McpExportPanel.Visibility = Visibility.Collapsed;
        McpExportBox.Text = ""; // 密钥明文不留在已关闭面板的内存控件里
    }

    private void McpImportCancel_Click(object sender, RoutedEventArgs e) =>
        McpImportPanel.Visibility = Visibility.Collapsed;

    private void McpImportConfirm_Click(object sender, RoutedEventArgs e)
    {
        List<MyAgent.Mcp.McpServerConfig> imported;
        try
        {
            imported = MyAgent.Mcp.McpServerConfig.ParseImport(McpImportBox.Text);
        }
        catch (MyAgent.Core.HarnessError ex)
        {
            McpImportError.Text = ex.Message;
            McpImportError.Visibility = Visibility.Visible;
            return;
        }
        if (imported.Count == 0)
        {
            McpImportError.Text = "未解析到任何服务器条目。";
            McpImportError.Visibility = Visibility.Visible;
            return;
        }
        var existing = _vm.Settings.McpServers;
        var conflicts = imported.Where(i => existing.Any(c => c.Name == i.Name)).Select(i => i.Name).ToList();
        var summary = $"解析到 {imported.Count} 台服务器：\n{string.Join("\n", imported.Select(i => $"- {i.Name}（{i.Transport}）"))}";
        if (conflicts.Count > 0)
            summary += $"\n\n同名条目将被覆盖：{string.Join(", ", conflicts)}";
        if (!ConfirmWindow.Ask(this, "导入 MCP 服务器", summary, "导入"))
            return;
        var configs = existing.Where(c => imported.All(i => i.Name != c.Name)).ToList();
        configs.AddRange(imported);
        _vm.UpdateSettings(new { mcpServers = configs });
        McpImportPanel.Visibility = Visibility.Collapsed;
        RefreshMcpList();
    }

    private static List<string> SplitLines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();

    private static Dictionary<string, string> ParseKeyValue(string text, char separator)
    {
        var result = new Dictionary<string, string>();
        foreach (var line in SplitLines(text))
        {
            var index = line.IndexOf(separator);
            if (index <= 0) continue;
            var key = line[..index].Trim();
            var value = line[(index + 1)..].Trim();
            if (key.Length > 0) result[key] = value;
        }
        return result;
    }

    /* ===== 记忆页：截图风格的分区卡片（开关 / 全局行 / 全部项目行） ===== */

    private sealed record MemoryScopeRowVm(string Label, string Directory, string Info);

    private static string MemoryInfo(int count, DateTimeOffset? last) =>
        $"{count} 个记忆文件 · 更新于 {(last is { } time ? time.ToString("MM月dd日 HH:mm") : "—")}";

    private void RefreshMemoryInfo()
    {
        var settings = _vm.Settings;
        // 记忆开关显示的是有效状态（总开关 && 分开关）；静态指令各自独立。
        GlobalMemoryToggle.IsChecked = settings.IsGlobalMemoryEnabled;
        ProjectMemoryToggle.IsChecked = settings.IsProjectMemoryEnabled;
        GlobalInstructionsToggle.IsChecked = settings.GlobalInstructionsEnabled;
        ProjectInstructionsToggle.IsChecked = settings.ProjectInstructionsEnabled;
        GlobalMemoryCard.Opacity = settings.IsGlobalMemoryEnabled ? 1 : 0.55;
        ProjectMemoryCard.Opacity = settings.IsProjectMemoryEnabled ? 1 : 0.55;

        var global = _vm.Memory.Snapshot(_vm.CurrentMemoryCwd)[0];
        GlobalMemoryInfo.Text = MemoryInfo(global.FileCount, global.LastModified);
        GlobalMemoryCard.ToolTip = global.Directory;

        var projects = _vm.Memory.ProjectScopes()
            .Select(info => new MemoryScopeRowVm(
                info.Label, info.Directory, MemoryInfo(info.FileCount, info.LastModified)))
            .ToList();
        ProjectMemoryList.ItemsSource = projects;
        ProjectMemoryEmpty.Visibility = projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MemoryToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Name: { } name } toggle) return;
        var on = toggle.IsChecked == true;
        try
        {
            switch (name)
            {
                case "GlobalMemoryToggle":
                    // 打开任一分开关时同时打开兼容用的总开关；关闭分开关不动总开关，
                    // 这样另一个作用域仍然可用。
                    _vm.UpdateSettings(new { globalMemoryEnabled = on, memoryEnabled = true });
                    break;
                case "ProjectMemoryToggle":
                    _vm.UpdateSettings(new { projectMemoryEnabled = on, memoryEnabled = true });
                    break;
                case "GlobalInstructionsToggle":
                    _vm.UpdateSettings(new { globalInstructionsEnabled = on });
                    break;
                case "ProjectInstructionsToggle":
                    _vm.UpdateSettings(new { projectInstructionsEnabled = on });
                    break;
            }
        }
        catch (MyAgent.Core.HarnessError ex)
        {
            _vm.Toast($"设置保存失败：{ex.Message}", true);
        }
        RefreshMemoryInfo();
    }

    private void MemoryRefresh_Click(object sender, RoutedEventArgs e) => RefreshMemoryInfo();

    private static string MemoryDirectoryOf(string tag, string globalDirectory) =>
        tag == "global" ? globalDirectory : tag;

    private void MemoryOpenDirectory_Click(object sender, RoutedEventArgs e)
    {
        var tag = (sender as Button)?.Tag as string ?? "global";
        var directory = MemoryDirectoryOf(tag, _vm.Memory.GlobalDirectory);
        try
        {
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _vm.Toast($"打开目录失败：{ex.Message}", true);
        }
        RefreshMemoryInfo();
    }

    private void MemoryClearDirectory_Click(object sender, RoutedEventArgs e)
    {
        var tag = (sender as Button)?.Tag as string ?? "global";
        var directory = MemoryDirectoryOf(tag, _vm.Memory.GlobalDirectory);
        var label = tag == "global" ? "全局记忆" : $"项目「{Path.GetFileName(directory)}」的记忆";
        if (!ConfirmWindow.Ask(this, "清空记忆",
                $"清空{label}？该目录下的 MEMORY.md 索引与所有主题文件都会被删除，不可恢复。", "清空", danger: true))
            return;
        try
        {
            var removed = _vm.Memory.ClearDirectory(directory);
            _vm.Toast($"已清空{label}（{removed} 个文件）", false);
        }
        catch (Exception ex)
        {
            _vm.Toast($"清空失败：{ex.Message}", true);
        }
        RefreshMemoryInfo();
    }

}
