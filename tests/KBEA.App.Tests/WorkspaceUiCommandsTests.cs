using KBEA.Core.Knowledge;
using KBEA.Core.Models;

namespace KBEA.App.Tests;

/// <summary>
/// IWorkspaceUiCommands 宿主实现回归：登记空间必须复用宿主「新建空间」流水线，
/// 不能只写配置导致空间有节点却没有元数据（下游补丁的实际缺口）。
/// </summary>
public class WorkspaceUiCommandsTests
{
    [Fact]
    public void 登记本地文件夹_入库并排队四级索引()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        var path = host.MakeDirectory("新项目");

        var ok = vm.TryAddLocalSpace("项目A", path, null, out var error);

        Assert.True(ok, error);
        Assert.Equal(string.Empty, error);
        var space = Assert.Single(vm.Configuration.Spaces);
        Assert.Equal("项目A", space.Name);
        Assert.Equal(Path.GetFullPath(path), space.Path);
        Assert.Contains(vm.Workspaces, n => n.Space?.Id == space.Id);

        // 元数据建库与四个索引任务走 Task.Run，轮询等待投递
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (host.Worker.Enqueued.Count < 4 && DateTime.UtcNow < deadline)
            Thread.Sleep(20);

        var kinds = host.Worker.Enqueued.Select(j => j.Kind).ToArray();
        Assert.Contains(MetadataJobKind.Index, kinds);
        Assert.Contains(MetadataJobKind.Basic, kinds);
        Assert.Contains(MetadataJobKind.Type, kinds);
        Assert.Contains(MetadataJobKind.Semantic, kinds);
    }

    [Fact]
    public void 登记到本地目录_空间挂在对应目录节点下()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        var directory = new DirectoryDefinition { Id = Guid.NewGuid(), Name = "分组" };
        vm.Configuration.Directories.Add(directory);

        var ok = vm.TryAddLocalSpace("项目B", host.MakeDirectory("项目B"), directory.Id, out var error);

        Assert.True(ok, error);
        var space = Assert.Single(vm.Configuration.Spaces);
        Assert.Equal(directory.Id, space.DirectoryId);
        var dirNode = Assert.Single(vm.Workspaces.Where(n => n.Directory?.Id == directory.Id));
        Assert.Contains(dirNode.Children, n => n.Space?.Id == space.Id);
    }

    [Fact]
    public void 重复路径_拒绝登记不产生第二条空间()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        var path = host.MakeDirectory("已登记");

        Assert.True(vm.TryAddLocalSpace("第一次", path, null, out _));
        var ok = vm.TryAddLocalSpace("第二次", path, null, out var error);

        Assert.False(ok);
        Assert.Contains("已在知识库", error);
        Assert.Single(vm.Configuration.Spaces);
    }

    [Theory]
    [InlineData("", "文件夹", "空间名称为空")]
    [InlineData("名字", "", "文件夹路径为空")]
    [InlineData("名字", "不存在的路径xyz", "文件夹不存在")]
    public void 无效参数_给出可读错误且不落库(string name, string path, string errorPart)
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();

        var ok = vm.TryAddLocalSpace(name, path, null, out var error);

        Assert.False(ok);
        Assert.Contains(errorPart, error);
        Assert.Empty(vm.Configuration.Spaces);
    }

    [Fact]
    public void 目录Id失效_拒绝登记()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();

        var ok = vm.TryAddLocalSpace("项目C", host.MakeDirectory("项目C"), Guid.NewGuid(), out var error);

        Assert.False(ok);
        Assert.Contains("目录已不存在", error);
        Assert.Empty(vm.Configuration.Spaces);
    }

    [Fact]
    public void 列出逻辑目录_父链拼展示名且稳定Id不变()
    {
        using var host = new AppTestHost();
        using var vm = host.CreateMainViewModel();
        var parent = new DirectoryDefinition { Id = Guid.NewGuid(), Name = "父级" };
        var child = new DirectoryDefinition { Id = Guid.NewGuid(), Name = "子级", ParentId = parent.Id };
        vm.Configuration.Directories.Add(parent);
        vm.Configuration.Directories.Add(child);

        var items = vm.ListKnowledgeDirectories();

        Assert.Equal(2, items.Count);
        var childItem = Assert.Single(items.Where(x => x.Id == child.Id));
        Assert.Equal("父级 / 子级", childItem.DisplayPath);
        Assert.Equal("子级", childItem.Name);
    }
}
