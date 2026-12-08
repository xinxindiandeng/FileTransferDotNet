namespace FileTransferDotNet.Models;

/// <summary>
/// API响应结构
/// </summary>
public class ApiResponse<T>
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public T? Data { get; set; }
    public string? Code { get; set; }
}

/// <summary>
/// 错误响应结构
/// </summary>
public class ErrorResponse
{
    public bool Success { get; set; } = false;
    public string Message { get; set; } = string.Empty;
    public string? Code { get; set; }
}

/// <summary>
/// 基础响应结构
/// </summary>
public class BaseResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
}
