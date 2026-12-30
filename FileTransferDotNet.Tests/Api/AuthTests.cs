using System.Net;
using System.Text.RegularExpressions;
using FileTransferDotNet.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace FileTransferDotNet.Tests.Api;

/// <summary>
/// 鉴权链路：未登录 401、登录页防伪令牌、密码错误、登录后放行、开放重定向防护、登出失效。
/// </summary>
public class AuthTests : IDisposable
{
    /// <summary>
    /// 保留生产默认的"未登录一律 401"回退策略，只隔离上传目录。
    /// </summary>
    private sealed class AuthApp : WebApplicationFactory<Program>
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "ft-auth-tests", Guid.NewGuid().ToString("N"));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services => services.PostConfigure<FileUploadConfiguration>(config =>
            {
                config.UploadsDirectory = Path.Combine(_root, "uploads");
                config.TempDirectory = Path.Combine(_root, "temp");
                config.MaxFileSizeMB = 2;
            }));
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private readonly AuthApp _app = new();

    private HttpClient CreateClient() =>
        _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static async Task<string> GetAntiForgeryTokenAsync(HttpClient client)
    {
        var html = await client.GetStringAsync("/Login");
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(match.Success, "登录页应包含防伪令牌");
        return match.Groups[1].Value;
    }

    private static Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string username, string password, string? returnUrl, string token)
    {
        var url = returnUrl is null ? "/Login" : $"/Login?returnUrl={Uri.EscapeDataString(returnUrl)}";
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = username,
            ["password"] = password,
            ["__RequestVerificationToken"] = token
        });
        return client.PostAsync(url, form);
    }

    [Fact]
    public async Task AnonymousApi_IsUnauthorized()
    {
        using var client = CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/room-info?code=ABCD1234")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/files/download-all?roomCode=ABCD1234")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/create-room", null)).StatusCode);
    }

    [Fact]
    public async Task AnonymousPage_RedirectsToLogin()
    {
        using var client = CreateClient();

        var response = await client.GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Login", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task LoginPage_ServesAntiForgeryToken()
    {
        using var client = CreateClient();

        var response = await client.GetAsync("/Login");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(string.IsNullOrEmpty(await GetAntiForgeryTokenAsync(client)));
    }

    [Fact]
    public async Task WrongPassword_IsRejected()
    {
        using var client = CreateClient();
        var token = await GetAntiForgeryTokenAsync(client);

        var response = await PostLoginAsync(client, "admin", "definitely-wrong", null, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // 回到登录页并显示错误
        // Razor 会把非 ASCII 编成实体，这里只校验错误块本身
        Assert.Contains("alert-danger", await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/room-info?code=ABCD1234")).StatusCode);
    }

    [Fact]
    public async Task CorrectLogin_GrantsAccess_AndIgnoresOffsiteReturnUrl()
    {
        using var client = CreateClient();
        var token = await GetAntiForgeryTokenAsync(client);

        var response = await PostLoginAsync(client, "admin", "change-me", "https://evil.example/steal", token);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // 站外 returnUrl 必须被压回站内
        Assert.Equal("/", response.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/room-info?code=ABCD1234")).StatusCode);
    }

    [Fact]
    public async Task Logout_RevokesAccess()
    {
        using var client = CreateClient();
        var token = await GetAntiForgeryTokenAsync(client);
        await PostLoginAsync(client, "admin", "change-me", null, token);

        var logout = await client.GetAsync("/Home/Logout");

        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/room-info?code=ABCD1234")).StatusCode);
    }

    public void Dispose() => _app.Dispose();
}
