using System.Net;
using FileTransferDotNet.Infrastructure;
using Xunit;

namespace FileTransferDotNet.Tests.Api;

/// <summary>
/// 房间接口：自定义取件码、只读查询、非法输入、限流。
/// </summary>
public class RoomApiTests : IClassFixture<TestApp>
{
    private readonly TestApp _app;

    public RoomApiTests(TestApp app) => _app = app;

    [Fact]
    public async Task CreateRoom_WithoutCode_ReturnsServerGeneratedCode()
    {
        using var client = _app.CreateClient();

        var response = await client.PostAsync("/api/create-room", null);
        var dto = await TestData.ReadJsonAsync<CreateRoomDto>(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(dto.Success);
        Assert.Equal(6, dto.RoomCode.Length);
        Assert.True(SafePath.IsValidCode(dto.RoomCode));
        Assert.True(dto.ExpirationHours > 0);
    }

    [Fact]
    public async Task CreateRoom_WithCustomCode_ReusesExistingRoom()
    {
        using var client = _app.CreateClient();
        var code = TestData.NewCode();

        var first = await TestData.ReadJsonAsync<CreateRoomDto>(await client.PostAsync($"/api/create-room?code={code}", null));
        var second = await TestData.ReadJsonAsync<CreateRoomDto>(await client.PostAsync($"/api/create-room?code={code}", null));

        Assert.Equal(code, first.RoomCode);
        Assert.Equal(code, second.RoomCode);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("../../etc")]
    [InlineData("with space")]
    [InlineData("100%bad")]
    public async Task CreateRoom_InvalidCode_ReturnsBadRequest(string code)
    {
        using var client = _app.CreateClient();

        var response = await client.PostAsync($"/api/create-room?code={Uri.EscapeDataString(code)}", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RoomInfo_ForExistingRoom_ReportsOnlineFlags()
    {
        using var client = _app.CreateClient();
        var code = TestData.NewCode();
        await client.PostAsync($"/api/create-room?code={code}", null);

        var status = await TestData.ReadJsonAsync<RoomStatusDto>(await client.GetAsync($"/api/room-info?code={code}"));

        Assert.True(status.Success);
        Assert.True(status.Exists);
        Assert.Equal(code, status.Code);
        Assert.False(status.SenderOnline);
        Assert.False(status.ReceiverOnline);
    }

    [Fact]
    public async Task RoomInfo_ForUnknownRoom_ReportsMissing()
    {
        using var client = _app.CreateClient();

        var status = await TestData.ReadJsonAsync<RoomStatusDto>(await client.GetAsync($"/api/room-info?code={TestData.NewCode(10)}"));

        Assert.False(status.Exists);
    }

    [Fact]
    public async Task RoomInfo_MissingOrIllegalCode_ReturnsBadRequest()
    {
        using var client = _app.CreateClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/room-info")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/room-info?code=../x")).StatusCode);
    }

    [Fact]
    public async Task RoomInfo_DoesNotCreateRoom()
    {
        // GET 只读：不能借查询接口绕开 create-room 的限流把房间上限打满
        using var client = _app.CreateClient();
        var code = TestData.NewCode(10);

        await client.GetAsync($"/api/room-info?code={code}");

        Assert.False((await TestData.ReadJsonAsync<RoomStatusDto>(await client.GetAsync($"/api/room-info?code={code}"))).Exists);
    }
}

/// <summary>
/// 建房限流：单独宿主，避免把其他用例的房间创建额度用光。
/// </summary>
public class RoomRateLimitTests : IDisposable
{
    private readonly TestApp _app = new();

    [Fact]
    public async Task CreateRoom_BeyondTenPerMinute_IsThrottled()
    {
        using var client = _app.CreateClient();
        var statuses = new List<HttpStatusCode>();

        for (var i = 0; i < 12; i++)
        {
            var response = await client.PostAsync($"/api/create-room?code={TestData.NewCode()}", null);
            statuses.Add(response.StatusCode);
        }

        Assert.Equal(10, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(2, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
    }

    public void Dispose() => _app.Dispose();
}
