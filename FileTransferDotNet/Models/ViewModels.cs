namespace FileTransferDotNet.Models;

/// <summary>
/// 主页模型
/// </summary>
public class HomePageModel
{
    public string AppName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int Port { get; set; }
}

/// <summary>
/// API文档模型
/// </summary>
public class ApiDocModel
{
    public string Scheme { get; set; } = "http";
    public int Port { get; set; }
}