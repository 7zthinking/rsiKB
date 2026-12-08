using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using KBEA.App.Views.Settings;

namespace KBEA.App.Services;

/// <summary>
/// GitHub star 计数（方案 A：无认证公开接口 + 本地缓存 + 点击跳网页）。
/// <para>
/// 桌面端<strong>不能代用户点 star</strong>——GitHub 没有免认证入口（网页要 session + CSRF，
/// API 要带 <c>public_repo</c> scope 的 token）。所以这里只做「显示实时数字 + 点击打开仓库页」，
/// 应用不持有任何 GitHub 凭据。
/// </para>
/// 失败一律静默：有旧缓存就继续用旧值，没有就返回 null（UI 退化成不带数字的 ★ Star）。
/// </summary>
public static class GitHubStarService
{
    /// <summary>缓存有效期（小时）。无认证接口限流 60 次/小时/IP，6 小时足够宽裕。</summary>
    public const int TtlHours = 6;

    /// <summary>单条缓存。</summary>
    public sealed record StarEntry(int Count, DateTimeOffset FetchedAt);

    private static readonly HttpClient _http = CreateClient();
    private static readonly Dictionary<string, Task<int?>> _inflight = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _gate = new();
    private static Dictionary<string, StarEntry>? _cache;

    /// <summary>缓存文件路径（%LOCALAPPDATA%\KBEA\about-stars.json）。</summary>
    public static string CachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KBEA", "about-stars.json");

    /// <summary>仓库页地址（点击 ★ 时用系统浏览器打开）。</summary>
    public static string? RepoUrl(string? repoSlug) =>
        AboutContentGuard.IsValidRepoSlug(repoSlug) ? $"https://github.com/{repoSlug!.Trim()}" : null;

    /// <summary>
    /// 取 star 数：缓存新鲜直接返回，否则请求公开接口。
    /// 同 slug 并发只发一次请求；任何失败都静默（返回旧值或 null）。
    /// </summary>
    public static Task<int?> GetStarsAsync(string? repoSlug)
    {
        if (!AboutContentGuard.IsValidRepoSlug(repoSlug)) return Task.FromResult<int?>(null);
        var slug = repoSlug!.Trim();

        lock (_gate)
        {
            if (_inflight.TryGetValue(slug, out var existing)) return existing;
            var task = FetchAsync(slug);
            _inflight[slug] = task;
            _ = task.ContinueWith(
                _ => { lock (_gate) { _inflight.Remove(slug); } },
                TaskScheduler.Default);
            return task;
        }
    }

    /// <summary>从仓库 JSON 里取 stargazers_count；字段缺失或类型不对返回 false。</summary>
    public static bool TryParseStars(string? json, out int count)
    {
        count = 0;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!document.RootElement.TryGetProperty("stargazers_count", out var value)) return false;
            // TryGetInt32 对非 Number 元素是抛 InvalidOperationException 而不是返回 false，必须先判类型
            if (value.ValueKind != JsonValueKind.Number) return false;
            return value.TryGetInt32(out count);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>star 数徽标文本：&lt;1000 原样，&gt;=1000 用 k（保留一位小数，尾零截掉）。</summary>
    public static string FormatCount(int count)
    {
        if (count < 0) return "0";
        if (count < 1000) return count.ToString(CultureInfo.InvariantCulture);
        if (count < 1_000_000) return TrimZero((count / 1000.0).ToString("0.#", CultureInfo.InvariantCulture)) + "k";
        return TrimZero((count / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture)) + "M";
    }

    private static string TrimZero(string text) => text.EndsWith(".0", StringComparison.Ordinal) ? text[..^2] : text;

    /// <summary>缓存条目是否仍在有效期内。</summary>
    public static bool IsFresh(StarEntry? entry, DateTimeOffset now) =>
        entry is not null && now - entry.FetchedAt < TimeSpan.FromHours(TtlHours);

    /// <summary>读缓存文件；缺失或损坏返回空字典。</summary>
    public static Dictionary<string, StarEntry> LoadCache(string path)
    {
        var result = new Dictionary<string, StarEntry>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(path)) return result;
            var parsed = JsonSerializer.Deserialize<Dictionary<string, StarEntry>>(
                File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (parsed is null) return result;
            foreach (var pair in parsed)
                if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value is not null)
                    result[pair.Key.Trim()] = pair.Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // 缓存坏了当空处理：下次请求会重新拉
        }
        return result;
    }

    /// <summary>写缓存文件；失败静默（缓存丢失只影响下次多发一次请求）。</summary>
    public static void SaveCache(string path, Dictionary<string, StarEntry> cache)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, JsonSerializer.Serialize(cache, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                WriteIndented = true,
            }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    private static async Task<int?> FetchAsync(string slug)
    {
        var cache = EnsureCache();
        if (cache.TryGetValue(slug, out var cached) && IsFresh(cached, DateTimeOffset.UtcNow))
            return cached.Count;

        try
        {
            var json = await _http.GetStringAsync($"https://api.github.com/repos/{slug}").ConfigureAwait(false);
            if (!TryParseStars(json, out var count)) return StaleOrNull(cache, slug);

            cache[slug] = new StarEntry(count, DateTimeOffset.UtcNow);
            SaveCache(CachePath, cache);
            return count;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            return StaleOrNull(cache, slug);
        }
        catch (Exception ex)
        {
            // star 数只是锦上添花：任何未预料的失败都退化成「有旧值用旧值、没有就不显示数字」，
            // 绝不能让它冒泡成未观察异常影响关于页。
            DiagLog.Exception($"读取 GitHub star 数失败：{slug}", ex);
            return StaleOrNull(cache, slug);
        }
    }

    private static int? StaleOrNull(Dictionary<string, StarEntry> cache, string slug) =>
        cache.TryGetValue(slug, out var stale) ? stale.Count : null;

    private static Dictionary<string, StarEntry> EnsureCache()
    {
        lock (_gate) return _cache ??= LoadCache(CachePath);
    }

    private static HttpClient CreateClient() => new()
    {
        Timeout = TimeSpan.FromSeconds(8),
        DefaultRequestHeaders = { { "User-Agent", "rsiKB-about-panel" } },
    };
}
