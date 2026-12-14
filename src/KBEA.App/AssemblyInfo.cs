using System.Runtime.CompilerServices;
using System.Windows;

// 团队共享判据等 internal 逻辑需要回归测试覆盖（选中态跨刷新恢复、远程空间打开分支）。
[assembly: InternalsVisibleTo("KBEA.App.Tests")]

[assembly:ThemeInfo(
    ResourceDictionaryLocation.None,            //where theme specific resource dictionaries are located
                                                //(used if a resource is not found in the page,
                                                // or application resource dictionaries)
    ResourceDictionaryLocation.SourceAssembly   //where the generic resource dictionary is located
                                                //(used if a resource is not found in the page,
                                                // app, or any theme specific resource dictionaries)
)]
