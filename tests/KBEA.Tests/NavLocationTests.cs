using KBEA.Core.Models;

namespace KBEA.Tests;

/// <summary>
/// 地址栏协议位置单测：解析 / 格式化 / 协议标签 / 跨类型等价判断。
/// 历史栈存 NavLocation，前进后退因此可以跨类型保持（浏览 ↔ 检索结果 ↔ 团队空间）。
/// </summary>
public class NavLocationTests
{
    [Fact]
    public void TryParse_ReadsKnowledgeBaseAddress()
    {
        Assert.True(NavLocation.TryParse("kbea://知识库A/2024/揭阳", out var location));
        Assert.Equal(NavLocationKind.KnowledgeBase, location.Kind);
        Assert.Equal("知识库A", location.Authority);
        Assert.Equal("2024/揭阳", location.Path);
    }

    [Fact]
    public void TryParse_ReadsFileAddressIntoWindowsPath()
    {
        Assert.True(NavLocation.TryParse("file:///C:/Users/qizic/Documents", out var location));
        Assert.Equal(NavLocationKind.LocalFile, location.Kind);
        Assert.Equal(@"C:\Users\qizic\Documents", location.Path);
    }

    [Fact]
    public void TryParse_ReadsSearchAddressWithSpace()
    {
        Assert.True(NavLocation.TryParse("search://揭阳 资产?space=资产库", out var location));
        Assert.Equal(NavLocationKind.Search, location.Kind);
        Assert.Equal("揭阳 资产", location.Path);
        Assert.Equal("资产库", location.Authority);
    }

    [Fact]
    public void TryParse_ReadsTeamAndCatalogAddresses()
    {
        Assert.True(NavLocation.TryParse("team://省厅/海域库", out var team));
        Assert.Equal(NavLocationKind.Team, team.Kind);
        Assert.Equal("省厅", team.Authority);
        Assert.Equal("海域库", team.Path);

        Assert.True(NavLocation.TryParse("catalog://D:/编目/2024", out var catalog));
        Assert.Equal(NavLocationKind.Catalog, catalog.Kind);
    }

    [Fact]
    public void TryParse_RejectsUnknownSchemeAndPlainPath()
    {
        Assert.False(NavLocation.TryParse("http://example.com", out _));
        Assert.False(NavLocation.TryParse(@"C:\Users\qizic", out _));
        Assert.False(NavLocation.TryParse("kbea://", out _));
        Assert.False(NavLocation.TryParse(null, out _));
    }

    [Fact]
    public void HasScheme_DetectsProtocolPrefix()
    {
        Assert.True(NavLocation.HasScheme("search://abc"));
        Assert.True(NavLocation.HasScheme("http://example.com"));
        Assert.False(NavLocation.HasScheme(@"C:\temp"));
        Assert.False(NavLocation.HasScheme(null));
    }

    [Fact]
    public void ToAddress_RoundTripsThroughParse()
    {
        var original = NavLocation.KnowledgeBase("资产库", "2024/揭阳");
        Assert.True(NavLocation.TryParse(original.ToAddress(), out var parsed));
        Assert.True(original.SameAs(parsed));

        var search = NavLocation.Search("揭阳 资产", "资产库");
        Assert.True(NavLocation.TryParse(search.ToAddress(), out var parsedSearch));
        Assert.True(search.SameAs(parsedSearch));
    }

    [Fact]
    public void ChipText_ShowsLabelOnlyWithoutSchemeName()
    {
        // 显示态只放说明文字，协议名在进入编辑态时才回到地址文本里
        Assert.Equal("知识库", NavLocation.KnowledgeBase("s", "p").ChipText);
        Assert.Equal("本地文件", NavLocation.LocalFile(@"C:\").ChipText);
        Assert.Equal("检索结果", NavLocation.Search("q", null).ChipText);
        Assert.Equal("团队空间", NavLocation.Team("t", "s").ChipText);
        Assert.Equal("编目", NavLocation.Catalog("d").ChipText);
    }

    [Fact]
    public void SchemePrefixLength_CoversSchemeAndSeparator()
    {
        // 编辑态默认选中协议后面的部分：起点就是 scheme:// 之后
        Assert.Equal("kbea://".Length, NavLocation.KnowledgeBase("s", "p").SchemePrefixLength);
        Assert.Equal("file://".Length, NavLocation.LocalFile(@"C:\").SchemePrefixLength);
        Assert.Equal("search://".Length, NavLocation.Search("q", null).SchemePrefixLength);
    }

    [Fact]
    public void EditableText_ExcludesSchemeAndShowsAuthorityForKnowledgeBase()
    {
        Assert.Equal("资产库/2024/揭阳", NavLocation.KnowledgeBase("资产库", "2024/揭阳").EditableText);
        Assert.Equal(@"C:\temp", NavLocation.LocalFile(@"C:\temp").EditableText);
        Assert.Equal("揭阳 资产（资产库）", NavLocation.Search("揭阳 资产", "资产库").EditableText);
    }

    [Fact]
    public void SameAs_IgnoresCaseAndSeparatorDifferences()
    {
        Assert.True(NavLocation.KnowledgeBase("Space", "a/b").SameAs(NavLocation.KnowledgeBase("space", "a\\b")));
        Assert.False(NavLocation.KnowledgeBase("space", "a").SameAs(NavLocation.LocalFile("a")));
        Assert.False(NavLocation.LocalFile("a").SameAs(null));
    }

    [Fact]
    public void DifferentKindsAreNotEquivalent()
    {
        // 同一条路径在「本地文件」与「检索结果」下是不同位置：历史不能把它们合并
        Assert.False(NavLocation.LocalFile("x").SameAs(NavLocation.Search("x", null)));
    }
}
