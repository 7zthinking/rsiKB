using System.Net;

namespace KBEA.Core.Files.RemoteFiles;

/// <summary>
/// FTP 客户端（内置 FtpWebRequest，无第三方依赖）。
/// 列目录解析支持 UNIX 风格与 Windows/DOS 风格两种响应格式。
/// </summary>
public sealed class FtpFileClient(string? username, string? password) : IRemoteFileClient
{
    private const int TimeoutMs = 15000;

    public void TestConnection(string rootUri) => ListDirectory(rootUri);

    public IReadOnlyList<RemoteEntryInfo> ListDirectory(string directoryUri)
    {
        var request = CreateRequest(directoryUri, WebRequestMethods.Ftp.ListDirectoryDetails);
        using var response = (FtpWebResponse)request.GetResponse();
        using var reader = new StreamReader(response.GetResponseStream()!);
        var result = new List<RemoteEntryInfo>();
        while (reader.ReadLine() is { } line)
        {
            if (FtpListParser.TryParse(line, directoryUri, out var entry)) result.Add(entry);
        }
        return result;
    }

    public byte[] DownloadFile(string fileUri)
    {
        var request = CreateRequest(fileUri, WebRequestMethods.Ftp.DownloadFile);
        using var response = (FtpWebResponse)request.GetResponse();
        using var stream = response.GetResponseStream()!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    public void UploadFile(string fileUri, byte[] content)
    {
        var request = CreateRequest(fileUri, WebRequestMethods.Ftp.UploadFile);
        using (var stream = request.GetRequestStream()) stream.Write(content, 0, content.Length);
        using var response = (FtpWebResponse)request.GetResponse();
        if ((int)response.StatusCode is not (200 or 226 or 250))
            throw new IOException($"FTP 上传失败（{response.StatusCode}）。");
    }

    public void CreateDirectory(string parentUri, string name)
    {
        var info = RemoteUri.Parse(parentUri);
        var request = CreateRequest(info.Combine(name), WebRequestMethods.Ftp.MakeDirectory);
        using var response = (FtpWebResponse)request.GetResponse();
    }

    public void Delete(string entryUri, bool isDirectory)
    {
        if (!isDirectory)
        {
            var request = CreateRequest(entryUri, WebRequestMethods.Ftp.DeleteFile);
            using var response = (FtpWebResponse)request.GetResponse();
            return;
        }
        // FTP 的 RMD 只能删空目录，先递归清空子项
        foreach (var child in ListDirectory(entryUri)) Delete(child.FullUri, child.IsDirectory);
        var remove = CreateRequest(entryUri, WebRequestMethods.Ftp.RemoveDirectory);
        using var removed = (FtpWebResponse)remove.GetResponse();
    }

    public void Rename(string entryUri, string newName)
    {
        var request = CreateRequest(entryUri, WebRequestMethods.Ftp.Rename);
        request.RenameTo = newName;
        using var response = (FtpWebResponse)request.GetResponse();
    }

    private FtpWebRequest CreateRequest(string uri, string method)
    {
        var request = (FtpWebRequest)WebRequest.Create(uri);
        request.Method = method;
        request.Credentials = new NetworkCredential(
            string.IsNullOrWhiteSpace(username) ? "anonymous" : username,
            password ?? string.Empty);
        request.UseBinary = true;
        request.UsePassive = true;
        request.Timeout = TimeoutMs;
        return request;
    }

    public void Dispose()
    {
        // FtpWebRequest 无状态、无长连接，无可释放资源；保留空实现以兑现 IRemoteFileClient
    }
}

/// <summary>FTP ListDirectoryDetails 响应行的解析（UNIX / Windows-DOS 两种格式）。</summary>
public static class FtpListParser
{
    private static readonly string[] MonthNames =
        ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    /// <summary>解析一行目录详情；不认识的行（total N、广告横幅等）返回 false。</summary>
    public static bool TryParse(string line, string directoryUri, out RemoteEntryInfo entry)
    {
        entry = default!;
        if (string.IsNullOrWhiteSpace(line)) return false;
        var tokens = line.Split(' ', 9, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 4) return false;

        // UNIX 风格：drwxr-xr-x 2 owner group 4096 Jan 12 10:00 name
        if (tokens[0].Length >= 10 && (tokens[0][0] == 'd' || tokens[0][0] == '-' || tokens[0][0] == 'l'))
        {
            if (tokens.Length < 9) return false;
            var isDirectory = tokens[0][0] == 'd';
            if (!TryParseUnixDate(tokens[5], tokens[6], tokens[7], out var modified)) return false;
            long.TryParse(tokens[4], out var size);
            return MakeEntry(tokens[8], directoryUri, isDirectory, size, modified, ref entry);
        }

        // Windows/DOS 风格：01-01-26 12:00PM <DIR> name / 02-23-19 10:00AM 1234 name
        if (DateTime.TryParse($"{tokens[0]} {tokens[1]}", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dosDate))
        {
            var isDirectory = tokens[2].Equals("<DIR>", StringComparison.OrdinalIgnoreCase);
            long size = 0;
            var nameIndex = 3;
            if (!isDirectory && long.TryParse(tokens[2], out var dosSize))
            {
                size = dosSize;
                nameIndex = 3;
            }
            else if (!isDirectory) return false;
            if (nameIndex >= tokens.Length) return false;
            return MakeEntry(string.Join(' ', tokens[nameIndex..]), directoryUri, isDirectory, size, dosDate, ref entry);
        }
        return false;
    }

    private static bool MakeEntry(string rawName, string directoryUri, bool isDirectory, long size, DateTime modified, ref RemoteEntryInfo entry)
    {
        var name = rawName.Trim();
        if (name.Length == 0 || name is "." or "..") return false;
        // FTP URI 里空格必须转义（FtpWebRequest 要求），显示名保持原文
        var parent = directoryUri.TrimEnd('/');
        var fullUri = $"{parent}/{name.Replace(" ", "%20")}";
        entry = new RemoteEntryInfo(name, fullUri, isDirectory, size, modified, modified);
        return true;
    }

    /// <summary>UNIX 日期：Jan 12 10:00（当年）或 Jan 12 2019（带年份）；月份也接受数字。</summary>
    private static bool TryParseUnixDate(string monthText, string dayText, string tail, out DateTime date)
    {
        date = default;
        if (!int.TryParse(dayText, out var day) || day is < 1 or > 31) return false;
        var month = Array.FindIndex(MonthNames, m => monthText.StartsWith(m, StringComparison.OrdinalIgnoreCase)) + 1;
        if (month == 0 && !int.TryParse(monthText, out month)) return false;
        if (month is < 1 or > 12) return false;

        // tail 是时间（HH:mm）或年份（四位数）
        if (tail.Length == 5 && tail[2] == ':' && int.TryParse(tail[..2], out var hour) && int.TryParse(tail[3..], out var minute))
        {
            var year = DateTime.Now.Year;
            date = new DateTime(year, month, day, hour, minute, 0);
            // 未来日期多半是去年（ls 不显示超过 6 个月未来的时间）
            if (date > DateTime.Now.AddDays(1)) date = date.AddYears(-1);
            return true;
        }
        if (tail.Length == 4 && int.TryParse(tail, out var explicitYear))
        {
            date = new DateTime(explicitYear, month, day);
            return true;
        }
        return false;
    }
}
