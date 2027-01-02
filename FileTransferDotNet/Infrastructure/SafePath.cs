namespace FileTransferDotNet.Infrastructure;

/// <summary>
/// 路径与外部输入校验工具。
/// 取件码、文件 ID、文件名都来自 URL / 表单，属于信任边界，必须在这里统一收口，
/// 避免各控制器各写一份校验导致漏网（目录穿越、任意文件删除）。
/// </summary>
public static class SafePath
{
    // 每次调用 GetInvalidFileNameChars 都会新建数组，上传路径上每个文件都要过一次，这里缓存一份
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    /// <summary>取件码允许的字符：仅字母与数字（阻止 "." "/" "\" 等路径字符）。</summary>
    public static bool IsValidCode(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length is < 4 or > 32)
        {
            return false;
        }

        foreach (var c in code)
        {
            if (!char.IsAsciiLetterOrDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>文件 ID / 文件名只允许纯文件名，不允许目录分隔符与相对路径。</summary>
    public static bool IsValidFileName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 200 || name is "." or "..")
        {
            return false;
        }

        foreach (var c in name)
        {
            if (char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                return false;
            }
        }

        return Path.GetFileName(name) == name;
    }

    /// <summary>把客户端提供的文件名压成安全的单段文件名，保留中文与空格。</summary>
    public static string SanitizeFileName(string? name)
    {
        // 先统一分隔符：Linux 上 Path.GetFileName 不认 "\"，同一输入会得到与 Windows 不同的结果
        var baseName = Path.GetFileName((name ?? string.Empty).Replace('\\', '/'));
        var cleaned = new string(baseName.Where(c => !InvalidFileNameChars.Contains(c) && !char.IsControl(c)).ToArray()).Trim();

        if (string.IsNullOrEmpty(cleaned) || cleaned is "." or "..")
        {
            cleaned = "file";
        }

        // 超长文件名会撞上系统路径长度限制，截断尾部但保留扩展名意义不大，这里直接截断。
        return cleaned.Length > 200 ? cleaned[^200..] : cleaned;
    }

    /// <summary>
    /// 把客户端上报的相对路径（如 "photos/2024/a.jpg"）压成仅目录部分的安全字符串。
    /// 只用于展示和 ZIP 条目命名，不参与文件系统路径拼接；返回 null 表示普通（非目录）上传。
    /// </summary>
    public static string? NormalizeRelativeDirectory(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return null;
        }

        var segments = relativePath
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is not "." and not "..")
            .ToList();

        // 最后一段是文件名，目录部分不包含它
        if (segments.Count <= 1)
        {
            return null;
        }

        var directories = segments
            .Take(segments.Count - 1)
            .Select(SanitizeFileName)
            .Where(s => s is not ("" or "." or ".."))
            .Take(24)
            .ToList();

        if (directories.Count == 0)
        {
            return null;
        }

        var result = string.Join('/', directories);
        return result.Length > 400 ? result[..400] : result;
    }

    /// <summary>
    /// 在 root 目录下安全拼接 code/fileName。
    /// 校验失败或最终路径越界时返回 null，调用方直接拒绝请求。
    /// </summary>
    public static string? CombineUnderRoot(string root, string code, string fileName)
    {
        if (!IsValidCode(code) || !IsValidFileName(fileName))
        {
            return null;
        }

        var rootFull = Path.GetFullPath(root);
        var full = Path.GetFullPath(Path.Combine(rootFull, code, fileName));
        var prefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;

        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>
    /// 极简自检，随程序发布但不参与业务。
    /// 运行：dotnet run -- --self-test
    /// </summary>
    public static void RunSelfTest()
    {
        var root = Path.Combine(Path.GetTempPath(), "ft-selftest");

        Assert(IsValidCode("ABC123"), "合法取件码应通过");
        Assert(!IsValidCode("../etc"), "含路径字符的取件码应拒绝");
        Assert(!IsValidCode(null), "空取件码应拒绝");
        Assert(!IsValidCode(""), "空字符串取件码应拒绝");

        Assert(IsValidFileName("报告 v1.pdf"), "普通文件名应通过");
        Assert(!IsValidFileName("../../web.config"), "含相对路径的文件名应拒绝");
        Assert(!IsValidFileName("a/b.txt"), "含分隔符的文件名应拒绝");
        Assert(!IsValidFileName(""), "空文件名应拒绝");

        Assert(SanitizeFileName("../../x.txt") == "x.txt", "文件名应被压成单段");
        Assert(SanitizeFileName("...") == "...", "普通点名文件应保留");

        Assert(NormalizeRelativeDirectory("photos/2024/a.jpg") == "photos/2024", "相对路径应保留目录");
        Assert(NormalizeRelativeDirectory("a.txt") is null, "顶层文件不应有目录");
        Assert(NormalizeRelativeDirectory("../../etc/passwd") == "etc", "相对路径中的 .. 应被丢弃");

        Assert(CombineUnderRoot(root, "ABC123", "a.txt") is not null, "合法组合应成功");
        Assert(CombineUnderRoot(root, "..", "a.txt") is null, "非法取件码应拒绝");
        Assert(CombineUnderRoot(root, "ABC123", "../a.txt") is null, "非法文件名应拒绝");

        Console.WriteLine("SafePath self-test passed.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("SafePath self-test failed: " + message);
        }
    }
}
