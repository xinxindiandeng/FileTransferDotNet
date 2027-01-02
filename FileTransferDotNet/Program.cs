using FileTransferDotNet.Services;
using FileTransferDotNet.Infrastructure;
using FileTransferDotNet.Hubs;
using FileTransferDotNet.Configuration;
using Microsoft.OpenApi.Models;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Caching.Memory;
// HttpOverrides 命名空间下仍有同名旧类型，显式指向 .NET 10 推荐的 System.Net.IPNetwork
using IPNetwork = System.Net.IPNetwork;

// 安全工具自检：dotnet run -- --self-test
if (args.Contains("--self-test"))
{
    SafePath.RunSelfTest();
    ThrottledStream.RunSelfTest();
    JsonFileStore.RunSelfTest();
    RoomFileIndex.RunSelfTest();
    return;
}

var builder = WebApplication.CreateBuilder(args);

// HTTPS 开关：Https:Enabled=true 时整个服务改用 https 监听（默认端口 8443，可用 Https:Port 覆盖）。
// 证书优先读取 Https:CertPath 指向的 PFX；留空则使用 ASP.NET Core 开发证书
// （需先执行 dotnet dev-certs https，仅适合本机调试）。
var httpsEnabled = builder.Configuration.GetValue<bool>("Https:Enabled");
var httpsPort = builder.Configuration.GetValue<int?>("Https:Port") ?? 8443;
var certPath = builder.Configuration.GetValue<string>("Https:CertPath");
var certPassword = builder.Configuration.GetValue<string>("Https:CertPassword");

if (httpsEnabled && !string.IsNullOrWhiteSpace(certPath))
{
    var resolvedCertPath = Path.IsPathRooted(certPath)
        ? certPath
        : Path.Combine(builder.Environment.ContentRootPath, certPath);
    if (!File.Exists(resolvedCertPath))
    {
        throw new FileNotFoundException($"Https:CertPath 指定的证书不存在: {resolvedCertPath}");
    }

    // PFX 构造函数在 .NET 9+ 已过时，改用 X509CertificateLoader
    var certificate = X509CertificateLoader.LoadPkcs12FromFile(resolvedCertPath, certPassword);
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate);
    });
}

// 部署在 HTTPS 反向代理（Caddy/Nginx）后时开启：
// 只信任本机与内网代理地址转发来的 X-Forwarded-For/Proto，
// 让限流按真实客户端 IP 计算，而不是所有请求都算到代理头上。
var reverseProxyEnabled = builder.Configuration.GetValue<bool>("ReverseProxy:Enabled");
if (reverseProxyEnabled)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Add(IPAddress.Loopback);
        options.KnownProxies.Add(IPAddress.IPv6Loopback);
        // 容器网络与常见内网网段（含 Docker 默认 172.16.0.0/12）
        options.KnownIPNetworks.Add(new IPNetwork(IPAddress.Parse("10.0.0.0"), 8));
        options.KnownIPNetworks.Add(new IPNetwork(IPAddress.Parse("172.16.0.0"), 12));
        options.KnownIPNetworks.Add(new IPNetwork(IPAddress.Parse("192.168.0.0"), 16));
    });
}

// 添加服务到容器
builder.Services.AddControllersWithViews(); // 改为支持MVC视图
// 文本分享上限是 10 万字符（UTF-8 约 300KB），默认 32KB 上限会让超长消息直接掐断连接
builder.Services.AddSignalR(options => options.MaximumReceiveMessageSize = 512 * 1024);

// 基础鉴权：登录后写入 Cookie，页面 / API / SignalR 共用同一套授权。
// 关闭方式：appsettings.json 中 Auth:Enabled = false。
var authEnabled = builder.Configuration.GetValue<bool?>("Auth:Enabled") ?? true;
var authPassword = builder.Configuration["Auth:Password"] ?? string.Empty;

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Login";
        options.Cookie.Name = "filetransfer.auth";
        options.Cookie.HttpOnly = true;
        // SameSite=Lax 同时挡住大部分跨站 POST；本应用全部是同源请求。
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context =>
        {
            // 前端 fetch 和下载链接需要 401，而不是被重定向成登录页 HTML。
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorization(options =>
{
    if (authEnabled)
    {
        // 未显式标注 [AllowAnonymous] 的端点一律要求登录。
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();
    }
});

// 按 IP 限流：登录防爆破，建房防刷；分片上传不设限，避免大文件被误伤
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    static string PartitionKey(HttpContext context) =>
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    // 框架按分区新建的限流器不会回收，每个访问过的 IP 都会常驻一个（IPv6 地址空间大，
    // 被扫一轮就线性涨内存）。放进有滑动过期的 MemoryCache，空闲 10 分钟即释放；
    // SizeLimit 是硬上限，满了以后新建的限流器不缓存（限流仍然生效，只是不再累计计数）。
    var limiters = new MemoryCache(new MemoryCacheOptions { SizeLimit = 50_000 });

    RateLimitPartition<string> PerIp(HttpContext context, string policy, int permitLimit)
    {
        var key = PartitionKey(context);
        var limiter = limiters.GetOrCreate($"{policy}|{key}", entry =>
        {
            entry.SlidingExpiration = TimeSpan.FromMinutes(10);
            entry.Size = 1;
            return new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
        });

        return RateLimitPartition.Get(key, _ => limiter!);
    }

    options.AddPolicy("login", context => PerIp(context, "login", 5));

    options.AddPolicy("create-room", context => PerIp(context, "create-room", 10));
});

// 配置文件上传设置（从配置文件读取）
var fileUploadConfig = builder.Configuration.GetSection(FileUploadConfiguration.SectionName).Get<FileUploadConfiguration>() ?? new FileUploadConfiguration();
builder.Services.Configure<FileUploadConfiguration>(builder.Configuration.GetSection(FileUploadConfiguration.SectionName));

// 记录配置信息
Console.WriteLine($"文件上传配置: 最大文件大小={fileUploadConfig.MaxFileSizeMB}MB, 超时时间={fileUploadConfig.MaxRequestTimeoutMinutes}分钟, 缓冲区={fileUploadConfig.BufferSizeKB}KB");

// 配置文件上传限制（使用配置值）
builder.Services.Configure<IISServerOptions>(options =>
{
    options.MaxRequestBodySize = fileUploadConfig.MaxFileSizeBytes;
});

builder.Services.Configure<KestrelServerOptions>(options =>
{
    options.Limits.MaxRequestBodySize = fileUploadConfig.MaxFileSizeBytes;
    // 请求头超时与请求体超时是两回事：30 分钟的头上限会给慢速攻击留太大窗口。
    options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
});

// 配置Multipart请求限制
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = fileUploadConfig.MaxFileSizeBytes;
    options.ValueLengthLimit = 64 * 1024;
    options.ValueCountLimit = 1024;
    options.KeyLengthLimit = 1024;
    options.BufferBody = false; // 改为false，避免内存缓冲
    options.MemoryBufferThreshold = Math.Max(fileUploadConfig.BufferSizeBytes, 1024 * 1024); // 至少1MB
    options.MultipartHeadersLengthLimit = 16 * 1024;
    options.MultipartBoundaryLengthLimit = 256;
});

// 添加Swagger服务
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "文件快传 API",
        Version = "v1.0.0",
        Description = "文件中转与 WebRTC 桌面共享 API 文档",
        Contact = new Microsoft.OpenApi.Models.OpenApiContact
        {
            Name = "文件快传",
            Email = "support@example.com"
        }
    });
    
    // 包含XML注释文件（如果存在）
    var xmlFile = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        c.IncludeXmlComments(xmlPath);
    }
});

// 注册自定义服务
builder.Services.AddSingleton<IWebRTCService, WebRTCService>();
builder.Services.AddSingleton<IChunkUploadService, ChunkUploadService>();
builder.Services.AddSingleton<ITextMessageService, TextMessageService>();
builder.Services.AddSingleton<RoomFileIndex>();

// 注册后台服务
builder.Services.AddHostedService<FileTransferDotNet.BackgroundServices.ChunkUploadCleanupService>();

// 添加日志
builder.Services.AddLogging(logging =>
{
    logging.ClearProviders();
    logging.AddSimpleConsole(options => 
    {
        options.IncludeScopes = false;
        options.SingleLine = true;
        options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
        options.ColorBehavior = Microsoft.Extensions.Logging.Console.LoggerColorBehavior.Enabled;
    });
    logging.AddDebug();
});

var app = builder.Build();

// 鉴权配置自检提示：默认密码会明确告警，避免上线后仍然裸奔。
if (!authEnabled)
{
    Console.WriteLine("[鉴权] 已关闭（Auth:Enabled=false），所有页面与接口均可匿名访问");
}
else if (string.IsNullOrWhiteSpace(authPassword) || authPassword == "change-me")
{
    Console.WriteLine("[鉴权] 警告：Auth:Password 为空或仍是默认值 change-me，请修改 appsettings.json");
}
else
{
    Console.WriteLine("[鉴权] 已启用 Cookie 登录，账号见 appsettings.json 的 Auth 节点");
}

// 配置HTTP请求管道
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
    
    // 启用Swagger
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "文件快传 API v1.0.0");
        c.RoutePrefix = "api-docs"; // 设置Swagger UI的路由前缀
        c.DocumentTitle = "文件快传 API 文档";
        c.DefaultModelsExpandDepth(-1); // 隐藏模型展开
    });
}

// 反向代理后必须最先应用转发头，后续鉴权、限流、日志才能拿到真实 IP/协议
if (reverseProxyEnabled)
{
    app.UseForwardedHeaders();
    app.Logger.LogInformation("反向代理模式已启用：信任本机/内网转发的 X-Forwarded-For 与 X-Forwarded-Proto");
}

// 基础安全响应头（不引入 CSP，避免误伤现有内联资源）
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});

// 静态资源在鉴权之前提供，登录页才能正常加载样式；业务数据都在下方受保护。
app.UseStaticFiles(); // 使用标准静态文件支持

// 配置路由
app.UseRouting();

// 鉴权必须在路由之后、端点之前
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

// 带宽限速放在鉴权之后：被拒绝的请求不进入限速包装
app.UseMiddleware<BandwidthLimitMiddleware>();

// 配置API控制器和MVC路由
// 登录页固定为 /Login，Cookie 鉴权的 LoginPath 依赖这个地址
app.MapControllerRoute(
    name: "login",
    pattern: "Login",
    defaults: new { controller = "Home", action = "Login" });

// 添加自定义路由以支持 /Send 和 /Receive 直接访问
app.MapControllerRoute(
    name: "send",
    pattern: "Send",
    defaults: new { controller = "Home", action = "Send" });

app.MapControllerRoute(
    name: "receive",
    pattern: "Receive",
    defaults: new { controller = "Home", action = "Receive" });

// 添加文本消息相关路由
app.MapControllerRoute(
    name: "sendtext",
    pattern: "SendText",
    defaults: new { controller = "Home", action = "SendText" });

app.MapControllerRoute(
    name: "receivetext",
    pattern: "ReceiveText",
    defaults: new { controller = "Home", action = "ReceiveText" });

// 添加桌面共享路由
app.MapControllerRoute(
    name: "desktopshare",
    pattern: "DesktopShare",
    defaults: new { controller = "Home", action = "DesktopShare" });

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");
    
app.MapControllers(); // API控制器

// 配置SignalR Hub（Cookie 鉴权由回退策略覆盖）
// 文件 P2P 传输与桌面共享复用同一个信令 Hub，只是用一个语义清晰的路径。
app.MapHub<DesktopShareHub>("/signalr/desktop-share");
app.MapHub<DesktopShareHub>("/signalr/file-transfer");
app.MapHub<TextHub>("/textHub");

// 获取端口配置 - 支持多种配置方式；HTTPS 模式下默认改用 Https:Port
var port = httpsEnabled
    ? httpsPort
    : builder.Configuration.GetValue<int?>("Port")
        ?? int.Parse(Environment.GetEnvironmentVariable("PORT") ?? "8080");
// 监听地址：* / 0.0.0.0 / :: 统一按双栈处理，Kestrel 会同时接受 IPv4 与 IPv6；
// 反向代理同机部署时设为 127.0.0.1，避免客户端绕过 HTTPS 直连应用。
var bindAddress = builder.Configuration.GetValue<string>("BindAddress");
var host = string.IsNullOrWhiteSpace(bindAddress) || bindAddress is "0.0.0.0" or "::"
    ? "*"
    : bindAddress.Contains(':') && !bindAddress.StartsWith('[')
        ? $"[{bindAddress}]" // IPv6 字面量必须带方括号
        : bindAddress;
var scheme = httpsEnabled ? "https" : "http";
var urls = $"{scheme}://{host}:{port}";

app.Logger.LogInformation("=== 文件快传服务器 (.NET版本) ===");
app.Logger.LogInformation("监听地址: {Urls}（* 为双栈，IPv4/IPv6 均可访问）", urls);
app.Logger.LogInformation("传输协议: {Scheme}（appsettings.json 的 Https:Enabled 切换）", scheme);
if (httpsEnabled && string.IsNullOrWhiteSpace(certPath))
{
    app.Logger.LogInformation("HTTPS 证书: 未配置 Https:CertPath，使用 ASP.NET Core 开发证书（dotnet dev-certs https）");
}
app.Logger.LogInformation("本机访问: {Scheme}://localhost:{Port}，IPv6: {Scheme}://[::1]:{Port}；域名解析到本机后直接访问", scheme, port, scheme, port);
app.Logger.LogInformation("API接口: {Scheme}://localhost:{Port}/api", scheme, port);
app.Logger.LogInformation("Swagger文档: {Scheme}://localhost:{Port}/api-docs", scheme, port);
app.Logger.LogInformation("登录页: {Scheme}://localhost:{Port}/Login", scheme, port);
app.Logger.LogInformation("按 Ctrl+C 停止服务器");

app.Urls.Add(urls);
app.Run();

/// <summary>
/// 供集成测试（WebApplicationFactory）引用的入口类型；
/// 顶级语句生成的 Program 默认是 internal，测试项目看不到。
/// </summary>
public partial class Program { }
