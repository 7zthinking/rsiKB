using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using KBEA.Core.Models;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 「大模型设置」面板：默认模型名 + LLM 端点表格。
///
/// 端点集合由宿主传入（而非本面板自持）：SettingsWindow 构造时把配置里的端点
/// 同步进可观察集合，保存时再从该集合回写——本面板只负责增删改，不参与持久化。
/// </summary>
public partial class ModelPanel : UserControl
{
    public ModelPanel(AppConfiguration configuration, ObservableCollection<LlmEndpointConfig> endpoints)
    {
        InitializeComponent();
        Root.Content = Build(configuration, endpoints);
    }

    private static FrameworkElement Build(AppConfiguration config, ObservableCollection<LlmEndpointConfig> endpoints)
    {
        var panel = SettingsUi.Panel();

        panel.Children.Add(SettingsUi.Title("大模型设置"));
        panel.Children.Add(SettingsUi.Hint(
            "添加多个 LLM 端点以供插件、语义摘要与智能助手使用。Token 会以明文保存在本地配置文件中。",
            new Thickness(0, 0, 0, 12)));

        // 默认模型名（摘要等 AI 功能使用的模型标识，如 qwen3.5:4b）
        panel.Children.Add(new TextBlock
        {
            Text = "默认模型名",
            FontWeight = System.Windows.FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        var modelBox = new TextBox
        {
            Text = config.LlmModel,
            ToolTip = "摘要生成等 AI 功能使用的模型名，如 qwen3.5:4b（Ollama）或 gpt-4o-mini（OpenAI）",
            Margin = new Thickness(0, 0, 0, 12)
        };
        modelBox.TextChanged += (_, _) => config.LlmModel = modelBox.Text;
        panel.Children.Add(modelBox);

        var grid = new DataGrid
        {
            ItemsSource = endpoints,
            CanUserAddRows = false,
            CanUserDeleteRows = false,
            AutoGenerateColumns = false,
            IsReadOnly = false,
            Height = 220
        };

        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "名称",
            Binding = new Binding(nameof(LlmEndpointConfig.Name)),
            Width = new DataGridLength(1, DataGridLengthUnitType.Star)
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "端点 URL",
            Binding = new Binding(nameof(LlmEndpointConfig.Endpoint)),
            Width = new DataGridLength(1.5, DataGridLengthUnitType.Star)
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "API Token",
            Binding = new Binding(nameof(LlmEndpointConfig.Token)),
            Width = new DataGridLength(1.2, DataGridLengthUnitType.Star)
        });

        panel.Children.Add(grid);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 0)
        };

        var addBtn = new Button { Content = "＋ 添加端点", Margin = new Thickness(0, 0, 8, 0) };
        addBtn.Click += (_, _) =>
        {
            endpoints.Add(new LlmEndpointConfig
            {
                Name = $"端点 {endpoints.Count + 1}",
                Endpoint = "https://api.example.com/v1"
            });
        };

        var removeBtn = new Button { Content = "－ 移除选中" };
        removeBtn.Click += (_, _) =>
        {
            if (grid.SelectedItem is LlmEndpointConfig ep)
                endpoints.Remove(ep);
        };

        btnPanel.Children.Add(addBtn);
        btnPanel.Children.Add(removeBtn);
        panel.Children.Add(btnPanel);

        return panel;
    }
}
