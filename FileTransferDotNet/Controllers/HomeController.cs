using FileTransferDotNet.Models;
using FileTransferDotNet.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace FileTransferDotNet.Controllers;

/// <summary>
/// 主页控制器 - 提供内置的简单页面
/// </summary>
public class HomeController : Controller
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<HomeController> _logger;
    private readonly FileUploadConfiguration _fileUploadConfig;

    public HomeController(IConfiguration configuration, ILogger<HomeController> logger, IOptions<FileUploadConfiguration> fileUploadConfig)
    {
        _configuration = configuration;
        _logger = logger;
        _fileUploadConfig = fileUploadConfig.Value;
    }

    /// <summary>
    /// 当前对外协议与端口：HTTPS 开启时用 Https:Port，否则用 Port。
    /// </summary>
    private (string Scheme, int Port) GetEndpoint()
    {
        var httpsEnabled = _configuration.GetValue<bool>("Https:Enabled");
        return httpsEnabled
            ? ("https", _configuration.GetValue<int?>("Https:Port") ?? 8443)
            : ("http", _configuration.GetValue<int?>("Port") ?? 8080);
    }

    /// <summary>
    /// 主页
    /// </summary>
    public IActionResult Index(string? code = null)
    {
        ViewBag.Code = code;
        ViewBag.MaxFileSizeMB = _fileUploadConfig.MaxFileSizeMB;

        var model = new HomePageModel
        {
            AppName = _configuration["AppSettings:AppName"] ?? "文件快传",
            Version = _configuration["AppSettings:Version"] ?? "1.0.0",
            Description = _configuration["AppSettings:Description"] ?? "文件中转与 WebRTC 点对点桌面共享",
            Port = GetEndpoint().Port
        };

        return View(model);
    }

    /// <summary>
    /// 发送文件页面
    /// </summary>
    public IActionResult Send()
    {
        ViewBag.MaxFileSizeMB = _fileUploadConfig.MaxFileSizeMB;
        return View();
    }

    /// <summary>
    /// 接收文件页面
    /// </summary>
    public IActionResult Receive(string? code)
    {
        ViewBag.Code = code;
        return View();
    }

    /// <summary>
    /// 发送文本消息页面
    /// </summary>
    public IActionResult SendText()
    {
        return View();
    }

    /// <summary>
    /// 接收文本消息页面
    /// </summary>
    public IActionResult ReceiveText(string? code)
    {
        ViewBag.Code = code;
        return View();
    }

    /// <summary>
    /// 桌面共享页面
    /// </summary>
    public IActionResult DesktopShare()
    {
        return View();
    }

    /// <summary>
    /// API 文档页面
    /// </summary>
    public IActionResult Api()
    {
        // 在开发环境下直接跳转到Swagger
        var isDevelopment = HttpContext.RequestServices.GetRequiredService<IWebHostEnvironment>().IsDevelopment();
        if (isDevelopment)
        {
            return Redirect("/api-docs");
        }
        
        var model = new ApiDocModel
        {
            Scheme = GetEndpoint().Scheme,
            Port = GetEndpoint().Port
        };
        
        return View(model);
    }

    /// <summary>
    /// 登录页
    /// </summary>
    [AllowAnonymous]
    [HttpGet]
    public IActionResult Login(string? returnUrl = null)
    {
        // 关闭鉴权时没有登录的意义，直接回首页
        if (!IsAuthEnabled()) return RedirectToAction("Index");

        ViewBag.ReturnUrl = returnUrl;
        return View();
    }

    /// <summary>
    /// 校验账号密码并写入登录 Cookie
    /// </summary>
    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("login")]
    public async Task<IActionResult> Login(string? username, string? password, string? returnUrl = null)
    {
        if (!IsAuthEnabled()) return RedirectToAction("Index");

        if (!CredentialsMatch(username, password))
        {
            _logger.LogWarning("登录失败: {Username}", username ?? "(空)");
            ViewBag.Error = "用户名或密码错误";
            ViewBag.ReturnUrl = returnUrl;
            return View();
        }

        var identity = new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Name, username!) },
            CookieAuthenticationDefaults.AuthenticationScheme);

        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties
            {
                IsPersistent = true,
                ExpiresUtc = DateTimeOffset.UtcNow.AddDays(7)
            });

        _logger.LogInformation("登录成功: {Username}", username);

        // 只允许站内跳转，避免 returnUrl 变成开放重定向
        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl! : "/");
    }

    /// <summary>
    /// 退出登录
    /// </summary>
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction("Login");
    }

    private bool IsAuthEnabled() => _configuration.GetValue<bool?>("Auth:Enabled") ?? true;

    /// <summary>
    /// 先做定长哈希再定时安全比较，避免逐字符比较泄露密码长度/前缀。
    /// </summary>
    private bool CredentialsMatch(string? username, string? password)
    {
        var expectedUser = _configuration["Auth:Username"] ?? "admin";
        var expectedPassword = _configuration["Auth:Password"] ?? string.Empty;

        // 空密码视为未配置，任何登录都失败（fail closed）。
        if (string.IsNullOrEmpty(expectedPassword)) return false;

        return FixedTimeEquals(username ?? string.Empty, expectedUser)
            && FixedTimeEquals(password ?? string.Empty, expectedPassword);
    }

    private static bool FixedTimeEquals(string actual, string expected)
    {
        var actualHash = SHA256.HashData(Encoding.UTF8.GetBytes(actual));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }
}