# 第三方组件说明

本工程通过 NuGet 使用以下开源组件；各组件保留其原有许可证与版权：

- CommunityToolkit.Mvvm — MIT
- DiffPlex — Apache-2.0
- LibGit2Sharp / LibGit2Sharp.NativeBinaries — MIT / libgit2 原许可证
- Microsoft.Data.Sqlite / SQLitePCLRaw — Microsoft .NET Library / SQLite 公共领域等相应许可证
- Microsoft.Extensions.DependencyInjection — MIT
- YamlDotNet — MIT
- xUnit、Microsoft.NET.Test.Sdk、coverlet.collector — 各自开源许可证，仅用于测试

完整版权和许可证文本以 NuGet 包内的 license 文件及上游项目为准。绿色版还包含 Microsoft .NET 8 运行时，其许可见 https://github.com/dotnet/runtime 。

## 设计参考与致谢

- **DeepSeek Harness**（https://github.com/deepseek-ai/deepseek-harness ，MIT）— 助手对话的上下文管理参考其会话模型与插件扩展设计：append-only session log 与由日志推导模型消息表面、compaction 超预算摘要替换、context 插件贡献只读上下文。
