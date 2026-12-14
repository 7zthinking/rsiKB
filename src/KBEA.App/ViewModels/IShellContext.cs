using System.Collections.ObjectModel;
using KBEA.Core.Models;
using KBEA.Core.Plugins;
using KBEA.Core.Team;

namespace KBEA.App.ViewModels;

/// <summary>
/// 主窗口状态枢纽契约。
///
/// 主窗口是综合性视图：知识库、本地目录、元数据/编目、检索结果共用同一个窗口，
/// 标签栏、工具栏、地址栏、左侧栏选中态全部跟随同一份「当前位置」互相同步。
/// 因此这 6 个枢纽状态必须由 <see cref="MainViewModel"/> 单一持有，
/// 协作者（GitPanelController / TagPanelController / …）只能经由本接口读写，
/// 绝不允许各自新增「当前选中」字段——否则综合视图的同步会立刻分裂。
///
/// 枢纽写入的级联后果（由 MainViewModel 的属性 setter 负责，协作者无需重复实现）：
/// <list type="bullet">
/// <item><see cref="SelectedTab"/> → 清 <see cref="IsCatalogView"/>、刷新视图可见性、
///   <c>SyncSidebarToTab()</c>、<c>RefreshCommands()</c>、插件快照刷新</item>
/// <item><see cref="SelectedNode"/> → <c>OpenNode()</c> 导航（受抑制开关控制）</item>
/// <item><see cref="SidebarSection"/> → 清空 4 个侧栏选中态（受同步开关控制）</item>
/// <item><see cref="IsCatalogView"/> → 4 个视图可见性属性</item>
/// <item><see cref="IsBusy"/> → <c>RefreshCommands()</c> 全量刷新命令可用性</item>
/// <item><see cref="GlobalStatus"/> → 插件快照刷新</item>
/// </list>
/// </summary>
public interface IShellContext
{
    // === 6 个状态枢纽（写入即触发级联同步）===

    /// <summary>当前标签。综合视图的「当前位置」唯一来源。</summary>
    MountTabViewModel? SelectedTab { get; set; }

    /// <summary>左侧栏当前选中的工作空间/目录树节点。</summary>
    WorkspaceNodeViewModel? SelectedNode { get; set; }

    /// <summary>左侧栏当前类别（工作空间 / 本地目录 / 远程位置）。</summary>
    SidebarSection SidebarSection { get; set; }

    /// <summary>内容区是否处于编目视图（选中目录节点时独占内容区）。</summary>
    bool IsCatalogView { get; set; }

    /// <summary>是否有后台操作进行中（驱动工具栏命令禁用态）。</summary>
    bool IsBusy { get; set; }

    /// <summary>状态栏文案。</summary>
    string GlobalStatus { get; set; }

    // === 共享集合（协作者可直接增删，UI 自动跟随）===

    /// <summary>真实标签集合（不含末尾「＋」占位标签）。</summary>
    ObservableCollection<MountTabViewModel> Tabs { get; }

    /// <summary>标签栏展示集合（真实标签 + 末尾固定宽的「＋」占位标签）。</summary>
    ObservableCollection<MountTabViewModel> TabItems { get; }

    /// <summary>工作空间树根节点集合。</summary>
    ObservableCollection<WorkspaceNodeViewModel> Workspaces { get; }

    /// <summary>远程位置集合（侧栏展示用）。</summary>
    ObservableCollection<RemoteLocationDefinition> RemoteLocations { get; }

    /// <summary>侧栏「收藏」分组（纯路径字符串）。</summary>
    ObservableCollection<string> Favorites { get; }

    /// <summary>编目结果集合。</summary>
    ObservableCollection<CatalogResult> CatalogResults { get; }

    /// <summary>团队共享空间的元数据层级浏览视图（只显示当前层 + 面包屑 + 预览栏）。</summary>
    TeamCatalogViewModel TeamCatalog { get; }

    /// <summary>编目视图标题（目录名 · 项数）。</summary>
    string CatalogTitle { get; set; }

    /// <summary>编目列表当前选中项。</summary>
    CatalogResult? SelectedCatalogResult { get; set; }

    /// <summary>语义检索视图状态（跨 ViewModel 的视图属性依赖它）。</summary>
    KnowledgeSearchViewModel KnowledgeSearch { get; }

    /// <summary>侧栏团队共享树（我创建的团队）。</summary>
    ObservableCollection<TeamShareTeamNode> MyTeamTree { get; }

    /// <summary>侧栏团队共享树（加入的团队）。</summary>
    ObservableCollection<TeamShareTeamNode> JoinedTeamTree { get; }

    /// <summary>未加入任何其他团队 → 显示提示文案。</summary>
    bool JoinedTeamEmpty { get; set; }

    /// <summary>插件注册的工具栏分组。</summary>
    ObservableCollection<ToolbarGroupVm> PluginToolbarGroups { get; }

    // === 共享配置与依赖 ===

    /// <summary>应用配置（协作者可直接读写，由调用方负责 <see cref="SaveConfiguration"/> 落盘）。</summary>
    AppConfiguration Configuration { get; }

    /// <summary>落盘配置。</summary>
    void SaveConfiguration();

    /// <summary>重建「目录 → 空间」树（配置变更后调用）。</summary>
    void RebuildTree();

    /// <summary>把配置里的远程位置重灌进 <see cref="RemoteLocations"/> 展示集合。</summary>
    void RefreshRemoteLocations();

    /// <summary>刷新命令可用性（枢纽状态变化后由 setter 自动触发；协作者一般无需手动调用）。</summary>
    void RefreshCommands();

    /// <summary>用户跳转到其他位置时自动取消检索结果，回到文件夹浏览。</summary>
    void ExitSearchIfActive();

    /// <summary>在左侧栏里选中对应的工作空间节点（不触发导航）。</summary>
    void SelectWorkspaceNode(SpaceDefinition? space);

    /// <summary>在左侧栏里选中对应的远程位置（不触发打开）。</summary>
    void SelectRemoteLocation(RemoteLocationDefinition? location);

    /// <summary>左侧栏当前选中的远程位置（供 UI 同步高亮）。</summary>
    RemoteLocationDefinition? SelectedRemoteLocation { get; set; }

    /// <summary>清空左侧栏「本地目录」类的选中态（收藏高亮 + 本地目录高亮）。</summary>
    void ClearLocalSidebarSelection();

    /// <summary>把左侧栏同步到当前标签对应的类别，并选中对应条目。</summary>
    void SyncSidebarToTab(bool clearOthers = true);

    /// <summary>把「标签切换不拽走左侧栏」抑制开关置位/复位（团队共享面板专用）。</summary>
    void SetSidebarSyncSuppressed(bool suppressed);

    /// <summary>打开工作空间：优先复用当前标签切换空间，forceNew 或无标签时新建。</summary>
    void OpenSpace(SpaceDefinition space, bool forceNew = false);

    /// <summary>打开本地目录：优先复用当前标签切换路径，forceNew 或无标签时新建。</summary>
    void OpenLocal(string path, bool forceNew = false);

    /// <summary>以远程位置来源新建标签（无当前标签时打开远程位置的兜底入口）。</summary>
    void OpenRemoteTab(RemoteLocationDefinition location, string path);

    /// <summary>关闭指定标签。</summary>
    void CloseTab(MountTabViewModel? tab);

    /// <summary>新建标签并选中。</summary>
    void NewTab();

    /// <summary>按空间 Id 查找工作空间树节点（找不到返回 null）。</summary>
    WorkspaceNodeViewModel? FindSpaceNode(Guid spaceId);

    /// <summary>插件清单增减后刷新状态栏摘要。</summary>
    void NotifyPluginSummaryChanged();
}
