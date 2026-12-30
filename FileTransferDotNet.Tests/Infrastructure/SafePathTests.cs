using FileTransferDotNet.Infrastructure;
using Xunit;

namespace FileTransferDotNet.Tests.Infrastructure;

/// <summary>
/// 安全与边界：取件码、文件名、相对目录都来自 URL/表单，是目录穿越与任意文件删除的入口，
/// 这里逐条钉住各校验函数的判定边界。
/// </summary>
public class SafePathTests
{
    [Theory]
    [InlineData("ABCD")]
    [InlineData("1234")]
    [InlineData("a1B2c3D4")]
    [InlineData("12345678901234567890123456789012")]
    public void IsValidCode_AcceptsAsciiLettersDigitsByLength(string code)
    {
        Assert.True(SafePath.IsValidCode(code), $"{code} 应当是合法取件码");
    }

    [Theory]
    [InlineData("ABC")]
    [InlineData("123456789012345678901234567890123")]
    [InlineData("../etc")]
    [InlineData("AB/12")]
    [InlineData("AB\\12")]
    [InlineData("AB 12")]
    [InlineData("ABCD-1")]
    [InlineData("ABCDEF\n")]
    [InlineData("中文码字")]
    [InlineData("ＡＢＣＤ")]
    [InlineData("")]
    [InlineData(null)]
    public void IsValidCode_RejectsIllegalInput(string? code)
    {
        Assert.False(SafePath.IsValidCode(code), $"{code} 应当被拒绝");
    }

    [Theory]
    [InlineData("报告 v1.pdf")]
    [InlineData("a.txt")]
    [InlineData("archive.tar.gz")]
    [InlineData("...")]
    public void IsValidFileName_AcceptsPlainNames(string name)
    {
        Assert.True(SafePath.IsValidFileName(name), $"{name} 应当是合法文件名");
    }

    [Theory]
    [InlineData("../../web.config")]
    [InlineData("..\\..\\web.config")]
    [InlineData("a/b.txt")]
    [InlineData("a\\b.txt")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("a:b")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a\"b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a|b")]
    [InlineData("a\0b")]
    [InlineData("a\rb")]
    public void IsValidFileName_RejectsTraversalAndReservedChars(string? name)
    {
        Assert.False(SafePath.IsValidFileName(name), $"{name} 应当被拒绝");
    }

    [Fact]
    public void IsValidFileName_RejectsOverlongNameButAccepts200()
    {
        Assert.True(SafePath.IsValidFileName(new string('a', 200)));
        Assert.False(SafePath.IsValidFileName(new string('a', 201)));
    }

    [Theory]
    [InlineData("../../x.txt", "x.txt")]
    [InlineData("a\\b\\c.txt", "c.txt")]
    [InlineData("a/b/c.txt", "c.txt")]
    public void SanitizeFileName_StripsDirectories(string input, string expected)
    {
        Assert.Equal(expected, SafePath.SanitizeFileName(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData(null)]
    public void SanitizeFileName_FallsBackWhenNothingUsable(string? input)
    {
        Assert.Equal("file", SafePath.SanitizeFileName(input));
    }

    [Fact]
    public void SanitizeFileName_KeepsUnicodeAndSpaces()
    {
        Assert.Equal("报告 v1.pdf", SafePath.SanitizeFileName("报告 v1.pdf"));
    }

    [Fact]
    public void SanitizeFileName_TruncatesTo200Chars()
    {
        Assert.Equal(200, SafePath.SanitizeFileName(new string('x', 300)).Length);
    }

    [Theory]
    [InlineData("photos/2024/a.jpg", "photos/2024")]
    [InlineData("photos\\2024\\a.jpg", "photos/2024")]
    [InlineData("a.txt", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeRelativeDirectory_ReturnsDirectoryPart(string? input, string? expected)
    {
        Assert.Equal(expected, SafePath.NormalizeRelativeDirectory(input));
    }

    [Fact]
    public void NormalizeRelativeDirectory_DropsTraversalSegments()
    {
        Assert.Equal("etc", SafePath.NormalizeRelativeDirectory("../../etc/passwd"));
        Assert.Null(SafePath.NormalizeRelativeDirectory("../../../"));
        Assert.Null(SafePath.NormalizeRelativeDirectory("../a.txt"));
    }

    [Fact]
    public void NormalizeRelativeDirectory_LimitsDepth()
    {
        var deep = string.Join("/", Enumerable.Range(0, 40).Select(i => $"d{i}")) + "/file.bin";
        var result = SafePath.NormalizeRelativeDirectory(deep);

        Assert.NotNull(result);
        Assert.Equal(24, result!.Split('/').Length);
    }

    [Fact]
    public void CombineUnderRoot_KeepsPathInsideRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ft-unit-root");
        var path = SafePath.CombineUnderRoot(root, "ABCD1234", "a.txt");

        Assert.NotNull(path);
        Assert.StartsWith(Path.GetFullPath(root), path);
        Assert.Equal("a.txt", Path.GetFileName(path));
    }

    [Theory]
    [InlineData("ABC123", "../a.txt")]
    [InlineData("..", "a.txt")]
    [InlineData("", "a.txt")]
    [InlineData("ABC123", "")]
    [InlineData("ABC123", "..\\a.txt")]
    [InlineData("ABC123", "/etc/passwd")]
    [InlineData("ABC123", "C:\\Windows\\win.ini")]
    public void CombineUnderRoot_RejectsEscapeAttempts(string code, string fileName)
    {
        var root = Path.Combine(Path.GetTempPath(), "ft-unit-root");
        Assert.Null(SafePath.CombineUnderRoot(root, code, fileName));
    }
}
