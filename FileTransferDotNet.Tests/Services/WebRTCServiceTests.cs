using FileTransferDotNet.Configuration;
using FileTransferDotNet.Models;
using FileTransferDotNet.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace FileTransferDotNet.Tests.Services;

/// <summary>
/// 房间服务：取件码生成、角色占用与重连接管、过期判定、重启恢复。
/// </summary>
public class WebRTCServiceTests
{
    private static WebRTCService Create(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>
        {
            ["RoomSettings:RoomExpirationHours"] = "24",
            ["RoomSettings:EmptyRoomCleanupMinutes"] = "5",
            ["RoomSettings:MaxRooms"] = "500"
        };
        foreach (var (key, value) in settings)
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var root = Path.Combine(Path.GetTempPath(), "ft-webrtc-tests", Guid.NewGuid().ToString("N"));
        var fileConfig = new FileUploadConfiguration
        {
            UploadsDirectory = Path.Combine(root, "uploads"),
            TempDirectory = Path.Combine(root, "temp"),
            MaxFileSizeMB = 2
        };

        return new WebRTCService(
            NullLogger<WebRTCService>.Instance,
            configuration,
            Options.Create(fileConfig),
            new RoomFileIndex(NullLogger<RoomFileIndex>.Instance));
    }

    private static ClientInfo Client(string role, string connectionId, string? token = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Role = role,
        ConnectionId = connectionId,
        ReconnectToken = token
    };

    [Fact]
    public void CreateNewRoom_ReturnsSixCharCode()
    {
        using var service = Create();
        var code = service.CreateNewRoom();

        Assert.True(FileTransferDotNet.Infrastructure.SafePath.IsValidCode(code));
        Assert.Equal(6, code.Length);
        Assert.True(service.GetRoomStatus(code).Exists);
    }

    [Fact]
    public void CreateNewRoom_IsUniqueAcrossManyRooms()
    {
        using var service = Create();
        var codes = Enumerable.Range(0, 200).Select(_ => service.CreateNewRoom()).ToList();

        Assert.Equal(200, codes.Distinct().Count());
    }

    [Fact]
    public void CreateRoom_WithInvalidCode_IsIgnored()
    {
        using var service = Create();
        service.CreateRoom("..");

        Assert.False(service.GetRoomStatus("..").Exists);
        Assert.False(service.IsRoomValid(".."));
    }

    [Fact]
    public void CreateRoom_Twice_KeepsOriginalCreatedAt()
    {
        using var service = Create();
        var code = TestData.NewCode();

        service.CreateRoom(code);
        var first = service.GetRoomStatus(code).CreatedAt;
        service.CreateRoom(code);

        Assert.Equal(first, service.GetRoomStatus(code).CreatedAt);
    }

    [Fact]
    public async Task AddClient_SameRoleSecondConnection_IsRejected()
    {
        using var service = Create();
        var code = TestData.NewCode();
        service.CreateRoom(code);

        Assert.True(await service.AddClientToRoomAsync(code, Client("sender", "conn-1")));

        // 知道取件码的第三方不能把正在共享的发送端顶掉
        Assert.False(await service.AddClientToRoomAsync(code, Client("sender", "conn-2")));
        Assert.True(service.GetRoomStatus(code).SenderOnline);
    }

    [Fact]
    public async Task AddClient_ReconnectToken_CanTakeOverOwnRole()
    {
        using var service = Create();
        var code = TestData.NewCode();
        service.CreateRoom(code);

        Assert.True(await service.AddClientToRoomAsync(code, Client("sender", "conn-1", "token-abc")));
        // 自动重连换了 connectionId，但带着原令牌，应当接管而不是被拒
        Assert.True(await service.AddClientToRoomAsync(code, Client("sender", "conn-2", "token-abc")));
    }

    [Fact]
    public async Task AddClient_UnknownRoomOrRole_IsRejected()
    {
        using var service = Create();
        var code = TestData.NewCode();
        service.CreateRoom(code);

        Assert.False(await service.AddClientToRoomAsync(TestData.NewCode(), Client("sender", "conn-1")));
        Assert.False(await service.AddClientToRoomAsync(code, Client("hacker", "conn-1")));
    }

    [Fact]
    public async Task RemoveClient_EmptiesRoom_AndRoomDisappears()
    {
        using var service = Create();
        var code = TestData.NewCode();
        service.CreateRoom(code);

        var sender = Client("sender", "conn-1");
        await service.AddClientToRoomAsync(code, sender);
        await service.RemoveClientFromRoomAsync(code, sender.Id);

        Assert.False(service.GetRoomStatus(code).Exists);
    }

    [Fact]
    public void ExpiredRoom_IsReportedAsMissing()
    {
        // 负数有效期：建房即过期，用来验证过期分支而不是真等 24 小时
        using var service = Create(("RoomSettings:RoomExpirationHours", "-1"));
        var code = TestData.NewCode();

        service.CreateRoom(code);

        Assert.False(service.GetRoomStatus(code).Exists);
        Assert.False(service.IsRoomValid(code));
    }

    [Fact]
    public void RecreateRoomIfNeeded_RejectsInvalidCode_AndRecreatesValidOne()
    {
        using var service = Create();

        Assert.False(service.RecreateRoomIfNeeded("../x"));

        var code = TestData.NewCode();
        Assert.True(service.RecreateRoomIfNeeded(code));
        Assert.True(service.GetRoomStatus(code).Exists);
    }

    [Fact]
    public void PersistedRooms_AreRestoredByNewInstance()
    {
        var code = TestData.NewCode();
        using (var first = Create())
        {
            first.CreateRoom(code);
        }

        using var second = Create();
        var status = second.GetRoomStatus(code);

        Assert.True(status.Exists, "重启后未从 rooms.json 恢复房间");
    }

    [Fact]
    public void GenerateClientId_IsUnique()
    {
        using var service = Create();
        var ids = Enumerable.Range(0, 100).Select(_ => service.GenerateClientId()).ToList();

        Assert.Equal(100, ids.Distinct().Count());
        Assert.All(ids, id => Assert.False(string.IsNullOrWhiteSpace(id)));
    }
}
