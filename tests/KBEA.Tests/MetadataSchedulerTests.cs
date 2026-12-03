using KBEA.Core.Knowledge;
using KBEA.Core.Plugins;

namespace KBEA.Tests;

/// <summary>元数据调度器：索引层任务（文件清单建库）由 Worker 队列异步执行。</summary>
public sealed class MetadataSchedulerTests
{
    [Fact]
    public void RunJob_IndexKind_BuildsFileIndexAndSkipsIgnoredDirectories()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        Directory.CreateDirectory(Path.Combine(mount, "docs"));
        Directory.CreateDirectory(Path.Combine(mount, ".git"));
        File.WriteAllText(Path.Combine(mount, "docs", "a.md"), "hello");
        File.WriteAllText(Path.Combine(mount, ".git", "config"), "not indexed");

        var dbPath = Path.Combine(directory.Path, "jobs.db");
        var jobs = new MetadataJobStore(dbPath);
        jobs.Initialize();
        var job = jobs.Enqueue(new MetadataJob
        {
            SpacePath = mount,
            SpaceName = "索引验证",
            Kind = MetadataJobKind.Index,
            Trigger = "test"
        });

        var scheduler = new MetadataScheduler(jobs);
        Assert.True(scheduler.RunJob(job));

        var done = jobs.List(mount).Single(j => j.Id == job.Id);
        Assert.Equal(MetadataJobState.Succeeded, done.State);
        Assert.Contains("已索引", done.Message);

        // 索引库建起来了，且「.」开头的目录没进索引
        var store = new KBEA.Core.Storage.MetadataStore(mount);
        store.Initialize();
        var paths = store.GetAllFiles().Select(x => x.RelativePath).ToList();
        Assert.Contains(paths, p => p.Contains("a.md", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(paths, p => p.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(".git/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RunJob_IndexKind_DoesNotOverwriteBasicLayerPlanState()
    {
        using var directory = new TestDirectory();
        var mount = directory.SubDirectory("mount");
        File.WriteAllText(Path.Combine(mount, "a.md"), "hello");

        var dbPath = Path.Combine(directory.Path, "jobs.db");
        var jobs = new MetadataJobStore(dbPath);
        jobs.Initialize();

        // 先写一条基础层的既有状态（模拟此前跑过基础层）
        var planStore = new MetadataPlanStore(mount);
        var plan = planStore.Load();
        var basic = plan.GetOrAdd(MetadataLevel.Basic);
        basic.LastRunAt = DateTimeOffset.Now;
        basic.LastResult = "基础层已跑完";
        planStore.Save(plan);

        var job = jobs.Enqueue(new MetadataJob
        {
            SpacePath = mount,
            SpaceName = "索引验证",
            Kind = MetadataJobKind.Index,
            Trigger = "test"
        });
        var scheduler = new MetadataScheduler(jobs);
        Assert.True(scheduler.RunJob(job));

        var after = planStore.Load().GetOrAdd(MetadataLevel.Basic);
        Assert.Equal("基础层已跑完", after.LastResult);
    }
}
