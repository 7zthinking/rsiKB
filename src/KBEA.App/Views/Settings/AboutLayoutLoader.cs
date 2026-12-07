using System;
using System.IO;
using System.Text.Json;
using KBEA.App.Branding;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace KBEA.App.Views.Settings;

/// <summary>
/// 布局配置加载器：发行方 <c>branding/about.yaml</c> + 用户 <c>%APPDATA%\KBEA\about.json</c>。
/// 任何一步失败（文件缺失 / 解析错误 / 权限）都返回 null，绝不阻断设置窗口打开。
/// </summary>
public static class AboutLayoutLoader
{
    /// <summary>发行方配置文件名（与 branding.yaml 同目录）。</summary>
    public const string PublisherFileName = "about.yaml";

    /// <summary>发行方备用配置文件名。</summary>
    public const string PublisherAlternateFileName = "about.yml";

    /// <summary>用户配置文件名（%APPDATA%\KBEA\ 下）。</summary>
    public const string UserFileName = "about.json";

    /// <summary>发行方配置路径（程序目录 branding/about.yaml）。</summary>
    public static string PublisherPath => Path.Combine(BrandingLoader.BrandingDirectory, PublisherFileName);

    /// <summary>用户配置路径（%APPDATA%\KBEA\about.json）。</summary>
    public static string UserPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KBEA", UserFileName);

    /// <summary>读两份配置（任一缺失返回 null；合并与优先级由 <see cref="AboutLayout.Merge"/> 负责）。</summary>
    public static (AboutLayoutOptions? Publisher, AboutLayoutOptions? User) Load()
    {
        var publisher = LoadYaml(FindPublisherPath());
        var user = LoadJson(UserPath);
        return (publisher, user);
    }

    /// <summary>定位发行方配置文件（about.yaml 优先，其次 about.yml）。</summary>
    public static string? FindPublisherPath()
    {
        var yaml = PublisherPath;
        if (File.Exists(yaml)) return yaml;
        var yml = Path.Combine(BrandingLoader.BrandingDirectory, PublisherAlternateFileName);
        return File.Exists(yml) ? yml : null;
    }

    /// <summary>读 YAML 配置；文件不存在或解析失败返回 null。</summary>
    public static AboutLayoutOptions? LoadYaml(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build();
            return deserializer.Deserialize<AboutLayoutOptions>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or YamlDotNet.Core.YamlException or InvalidOperationException
                                       or ArgumentException or NullReferenceException)
        {
            // 配置坏了：走内置默认，不让布局问题挡住设置窗口
            return null;
        }
    }

    /// <summary>读 JSON 配置；文件不存在或解析失败返回 null。</summary>
    public static AboutLayoutOptions? LoadJson(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<AboutLayoutOptions>(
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
            return null;
        }
    }
}
