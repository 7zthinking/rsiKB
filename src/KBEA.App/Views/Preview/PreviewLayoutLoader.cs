using System;
using System.IO;
using System.Text.Json;

namespace KBEA.App.Views.Preview;

/// <summary>
/// 预览面板布局配置加载器：用户 <c>%APPDATA%\KBEA\preview.json</c>。
/// 任何一步失败（文件缺失 / 解析错误 / 权限）都返回 null，绝不阻断预览面板。
/// </summary>
public static class PreviewLayoutLoader
{
    /// <summary>用户配置文件名（%APPDATA%\KBEA\ 下）。</summary>
    public const string UserFileName = "preview.json";

    /// <summary>用户配置路径（%APPDATA%\KBEA\preview.json）。</summary>
    public static string UserPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KBEA", UserFileName);

    /// <summary>读用户配置（缺失或损坏返回 null → 全部走内置默认）。</summary>
    public static PreviewLayoutOptions? Load() => LoadJson(UserPath);

    /// <summary>读 JSON 配置；文件不存在或解析失败返回 null。</summary>
    public static PreviewLayoutOptions? LoadJson(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<PreviewLayoutOptions>(
                File.ReadAllText(path),
                new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    ReadCommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // 配置坏了：走内置默认，不让布局问题挡住预览面板
            return null;
        }
    }
}
