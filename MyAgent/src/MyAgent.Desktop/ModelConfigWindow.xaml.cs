using System.Windows;
using System.Windows.Controls;
using MyAgent.App;

namespace MyAgent.Desktop;

public partial class ModelConfigWindow : Window
{
    private readonly bool _isNew;
    private readonly HashSet<string> _existingNames;
    private bool _apiKeyVisible;
    private bool _loaded;

    public ProviderProfile? Profile { get; private set; }
    public bool DeleteRequested { get; private set; }

    public ModelConfigWindow(ProviderProfile profile, bool isNew, IEnumerable<string> existingNames)
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            MaximizeInterop.Attach(this);
            WindowIconInterop.Attach(this);
        };
        _isNew = isNew;
        _existingNames = new HashSet<string>(existingNames, StringComparer.OrdinalIgnoreCase);
        if (!isNew) _existingNames.Remove(profile.Name);

        Title = isNew ? "添加模型" : "编辑模型配置";
        ConfigTitle.Text = Title;
        DeleteBtn.Visibility = isNew ? Visibility.Collapsed : Visibility.Visible;
        ProviderNameBox.Text = profile.Name;
        foreach (ComboBoxItem item in ProtocolBox.Items)
        {
            if ((string)item.Tag == profile.Protocol)
            {
                ProtocolBox.SelectedItem = item;
                break;
            }
        }
        ApiKeyBox.Password = profile.ApiKey;
        ApiKeyPlainBox.Text = profile.ApiKey;
        BaseUrlBox.Text = profile.BaseUrl;
        ThinkingBox.IsChecked = profile.Thinking;
        ContextWindowBox.Text = profile.ContextWindow.ToString();
        MaxOutputTokensBox.Text = profile.MaxOutputTokens.ToString();
        foreach (ComboBoxItem item in EffortBox.Items)
        {
            if ((string)item.Content == profile.Effort)
            {
                EffortBox.SelectedItem = item;
                break;
            }
        }
        RefreshModels(profile.Model, profile.ModelCatalog, profile.Protocol);
        _loaded = true;
        Loaded += (_, _) =>
        {
            ProviderNameBox.Focus();
            if (isNew) ProviderNameBox.SelectAll();
        };
    }

    private void CaptionMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CaptionMaximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CaptionClose_Click(object sender, RoutedEventArgs e) => Cancel_Click(sender, e);

    private string CurrentApiKey => _apiKeyVisible ? ApiKeyPlainBox.Text : ApiKeyBox.Password;

    private string SelectedProtocol =>
        (ProtocolBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "openai-compat";

    private void ToggleApiKey_Click(object sender, RoutedEventArgs e)
    {
        _apiKeyVisible = !_apiKeyVisible;
        if (_apiKeyVisible)
        {
            ApiKeyPlainBox.Text = ApiKeyBox.Password;
            ApiKeyPlainBox.Visibility = Visibility.Visible;
            ApiKeyBox.Visibility = Visibility.Collapsed;
            ToggleApiKeyBtn.Content = "隐藏";
            ApiKeyPlainBox.Focus();
            ApiKeyPlainBox.CaretIndex = ApiKeyPlainBox.Text.Length;
        }
        else
        {
            ApiKeyBox.Password = ApiKeyPlainBox.Text;
            ApiKeyBox.Visibility = Visibility.Visible;
            ApiKeyPlainBox.Visibility = Visibility.Collapsed;
            ToggleApiKeyBtn.Content = "显示";
            ApiKeyBox.Focus();
        }
    }

    private void ProtocolBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded) return;
        RefreshModels(ModelBox.SelectedValue as string, protocol: SelectedProtocol);
    }

    private void RefreshModels(string? selected, IReadOnlyList<string>? catalog = null, string? protocol = null)
    {
        ModelBox.Items.Clear();
        protocol ??= SelectedProtocol;
        var models = catalog is { Count: > 0 }
            ? catalog.Select(id => (Id: id, Name: id)).ToList()
            : DefaultModels(protocol);
        foreach (var (id, name) in models)
            ModelBox.Items.Add(new ModelOptionVm { Id = id, Name = name });
        if (!models.Any(model => model.Id == selected) && !string.IsNullOrWhiteSpace(selected))
        {
            ModelBox.Items.Insert(0, new ModelOptionVm { Id = selected, Name = selected });
            models.Insert(0, (selected, selected));
        }
        ModelBox.SelectedValue = selected ?? models[0].Id;
    }

    private static List<(string Id, string Name)> DefaultModels(string protocol) => protocol switch
    {
        "openai-compat" => [("deepseek-chat", "Chat"), ("deepseek-reasoner", "Reasoner")],
        "mock" => [("mock", "Mock (keyless demo)")],
        _ => [(MyAgent.Llm.ModelIds.Flash, "Flash"), (MyAgent.Llm.ModelIds.V4Pro, "V4 Pro")],
    };

    private async void FetchModels_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedProtocol == "mock")
        {
            SetModelStatus("Mock 服务商使用内置模型，无需获取。", false);
            return;
        }
        FetchModelsBtn.IsEnabled = false;
        var requestedProtocol = SelectedProtocol;
        var baseUrl = BaseUrlBox.Text.Trim();
        var apiKey = CurrentApiKey;
        SetModelStatus("正在获取模型列表…", false);
        try
        {
            var models = await MyAgent.Llm.RemoteModelList.FetchAsync(requestedProtocol, baseUrl, apiKey);
            if (SelectedProtocol != requestedProtocol || BaseUrlBox.Text.Trim() != baseUrl || CurrentApiKey != apiKey)
                return;
            var selected = ModelBox.SelectedValue as string;
            ModelBox.Items.Clear();
            foreach (var model in models)
                ModelBox.Items.Add(new ModelOptionVm { Id = model.Id, Name = model.Name });
            if (!models.Any(model => model.Id == selected) && !string.IsNullOrWhiteSpace(selected))
                ModelBox.Items.Insert(0, new ModelOptionVm { Id = selected, Name = selected });
            ModelBox.SelectedValue = models.Any(model => model.Id == selected)
                ? selected
                : models.Count > 0 ? models[0].Id : selected;
            SetModelStatus($"已获取 {models.Count} 个模型。", false);
        }
        catch (Exception ex)
        {
            if (SelectedProtocol == requestedProtocol)
                SetModelStatus(ex.Message, true);
        }
        finally
        {
            FetchModelsBtn.IsEnabled = true;
        }
    }

    private void SetModelStatus(string text, bool isError)
    {
        ModelListStatus.Text = text;
        ModelListStatus.SetResourceReference(ForegroundProperty, isError ? "Danger" : "TextTertiary");
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = ProviderNameBox.Text.Trim();
        var model = ModelBox.SelectedValue as string ?? "";
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(model))
        {
            ShowValidation("配置名称和模型不能为空。");
            return;
        }
        if (_existingNames.Contains(name))
        {
            ShowValidation("配置名称已存在，请使用不同的名称区分模型。");
            return;
        }
        if (!HarnessSettings.IsSupportedProtocol(SelectedProtocol) ||
            !int.TryParse(ContextWindowBox.Text.Trim(), out var contextWindow) || contextWindow < 8192 ||
            !int.TryParse(MaxOutputTokensBox.Text.Trim(), out var maxOutputTokens) || maxOutputTokens < 256)
        {
            ShowValidation("接口协议、上下文窗口或最大输出 tokens 不合法。");
            return;
        }

        Profile = new ProviderProfile
        {
            Name = name,
            Protocol = SelectedProtocol,
            ApiKey = CurrentApiKey,
            BaseUrl = BaseUrlBox.Text.Trim(),
            Model = model,
            ModelCatalog = ModelBox.Items.OfType<ModelOptionVm>().Select(item => item.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Thinking = ThinkingBox.IsChecked == true,
            ContextWindow = contextWindow,
            MaxOutputTokens = maxOutputTokens,
            Effort = (EffortBox.SelectedItem as ComboBoxItem)?.Content as string ?? "high",
        };
        DialogResult = true;
        Close();
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_isNew) return;
        var name = ProviderNameBox.Text.Trim();
        if (!ConfirmWindow.Ask(this, "删除模型配置", $"确定删除「{name}」吗？此操作在设置页保存后生效。", "删除"))
            return;
        DeleteRequested = true;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ShowValidation(string message)
    {
        ValidationText.Text = message;
        ValidationText.Visibility = Visibility.Visible;
    }
}
