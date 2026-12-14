using KBEA.App.ViewModels;
using KBEA.Core.Team;

namespace KBEA.App.Tests;

/// <summary>
/// 团队共享侧栏两项回归：
/// 1. 共享行选中态跨整树重建（mDNS/watcher 每几秒 Clear+重建）后仍按稳定标识恢复；
/// 2. 远程共享空间的打开判据只看 IsMine，不受 FromMyTeam（团队创建者）干扰。
/// </summary>
public class TeamShareControllerTests
{
    private static SharedEntry MakeEntry(bool isMine, string? teamId = null, string? owner = null, Guid? spaceId = null) => new()
    {
        TeamId = teamId ?? "team-1",
        TeamName = "测试团队",
        OwnerMachineCode = owner ?? "owner-code",
        OwnerNickname = "成员A",
        SpaceId = spaceId ?? Guid.NewGuid(),
        SpaceName = "技术中心AI",
        IsMine = isMine
    };

    // ---------- 选中态跨刷新恢复 ----------

    [Fact]
    public void 重建共享行_标识匹配时恢复选中态()
    {
        var entry = MakeEntry(isMine: false);
        var key = TeamShareController.ShareKey(entry);

        var item = TeamShareController.BuildShareItem(entry, fromMyTeam: true, selectedKey: key);

        Assert.True(item.IsSelected);
        Assert.Equal("SemiBold", item.RowWeight);
        Assert.Equal("1", item.RowOpacity);
    }

    [Fact]
    public void 重建共享行_标识不匹配时不选中()
    {
        var entry = MakeEntry(isMine: false);
        var otherKey = TeamShareController.ShareKey(MakeEntry(isMine: false));

        var item = TeamShareController.BuildShareItem(entry, fromMyTeam: false, selectedKey: otherKey);

        Assert.False(item.IsSelected);
        Assert.Equal("Normal", item.RowWeight);
        Assert.Equal("0.82", item.RowOpacity);
    }

    [Fact]
    public void 重建共享行_无选中标识时全部不选中()
    {
        var item = TeamShareController.BuildShareItem(MakeEntry(true), fromMyTeam: true, selectedKey: null);

        Assert.False(item.IsSelected);
    }

    [Fact]
    public void 共享标识_由团队_归属机_空间三者唯一确定()
    {
        var spaceId = Guid.NewGuid();
        var baseEntry = MakeEntry(false, "t1", "m1", spaceId);
        var key = TeamShareController.ShareKey(baseEntry);

        Assert.Equal(key, TeamShareController.ShareKey(MakeEntry(true, "t1", "m1", spaceId))); // IsMine 不影响标识
        Assert.NotEqual(key, TeamShareController.ShareKey(MakeEntry(false, "t2", "m1", spaceId))); // 团队不同
        Assert.NotEqual(key, TeamShareController.ShareKey(MakeEntry(false, "t1", "m2", spaceId))); // 归属机不同
        Assert.NotEqual(key, TeamShareController.ShareKey(MakeEntry(false, "t1", "m1", Guid.NewGuid()))); // 空间不同
    }

    // ---------- 远程共享空间打开判据 ----------

    [Fact]
    public void 我方团队里他人共享空间_不按本地空间打开()
    {
        // 回归：曾经判据写成 IsMine || FromMyTeam，导致我创建团队里对方共享的空间
        // 被误判为本地空间，命中「本机已不在该空间列表中」而打不开元数据清单。
        var othersSpace = MakeEntry(isMine: false);

        Assert.False(TeamShareController.ShouldOpenLocalSpace(othersSpace, fromMyTeam: true));
    }

    [Fact]
    public void 加入团队里对方共享空间_不按本地空间打开()
    {
        var othersSpace = MakeEntry(isMine: false);

        Assert.False(TeamShareController.ShouldOpenLocalSpace(othersSpace, fromMyTeam: false));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void 我方共享空间_始终按本地空间打开(bool isMine, bool fromMyTeam)
    {
        Assert.True(TeamShareController.ShouldOpenLocalSpace(MakeEntry(isMine), fromMyTeam));
    }
}
