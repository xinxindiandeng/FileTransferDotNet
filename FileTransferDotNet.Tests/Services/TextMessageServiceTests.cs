using FileTransferDotNet.Infrastructure;
using FileTransferDotNet.Models;
using FileTransferDotNet.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace FileTransferDotNet.Tests.Services;

/// <summary>
/// 文本消息：只留最新一条、离线补发、非法取件码不落盘、过期清理。
/// </summary>
public class TextMessageServiceTests
{
    private static TextMessageService Create(string roomExpirationHours = "24") =>
        new(NullLogger<TextMessageService>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["TextRoomSettings:RoomExpirationHours"] = roomExpirationHours,
                    ["TextRoomSettings:MessageRetentionHours"] = "24"
                })
                .Build());

    private static string MessagePath(string code) =>
        Path.Combine(JsonFileStore.StateRoot, "text", $"{code}.json");

    private static TextMessage Message(string code, string content, bool isOnline = false) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        RoomCode = code,
        Content = content,
        Timestamp = DateTime.Now,
        IsOnline = isOnline
    };

    [Fact]
    public async Task SaveOfflineMessage_IsDeliveredLater()
    {
        var code = TestData.NewCode();
        using var service = Create();
        try
        {
            await service.SaveMessageAsync(Message(code, "hello"));

            var offline = await service.GetOfflineMessagesAsync(code);

            Assert.Single(offline);
            Assert.Equal("hello", offline[0].Content);
        }
        finally
        {
            JsonFileStore.Delete(MessagePath(code));
        }
    }

    [Fact]
    public async Task OnlineMessage_IsNotQueuedAsOffline()
    {
        var code = TestData.NewCode();
        using var service = Create();
        try
        {
            await service.SaveMessageAsync(Message(code, "online", isOnline: true));

            Assert.Empty(await service.GetOfflineMessagesAsync(code));
        }
        finally
        {
            JsonFileStore.Delete(MessagePath(code));
        }
    }

    [Fact]
    public async Task OnlyLatestMessageIsKept()
    {
        var code = TestData.NewCode();
        using var service = Create();
        try
        {
            await service.SaveMessageAsync(Message(code, "first"));
            await service.SaveMessageAsync(Message(code, "second"));

            var offline = await service.GetOfflineMessagesAsync(code);

            Assert.Single(offline);
            Assert.Equal("second", offline[0].Content);
        }
        finally
        {
            JsonFileStore.Delete(MessagePath(code));
        }
    }

    [Fact]
    public async Task InvalidRoomCode_IsNotPersisted()
    {
        using var service = Create();

        await service.SaveMessageAsync(Message("../etc", "evil"));

        Assert.Empty(await service.GetOfflineMessagesAsync("../etc"));
        Assert.False(File.Exists(Path.Combine(JsonFileStore.StateRoot, "text", "..", "etc.json")));
    }

    [Fact]
    public async Task LongMessage_Roundtrips()
    {
        var code = TestData.NewCode();
        using var service = Create();
        try
        {
            var content = new string('文', 100_000);
            await service.SaveMessageAsync(Message(code, content));

            var offline = await service.GetOfflineMessagesAsync(code);
            Assert.Equal(content.Length, offline.Single().Content.Length);
        }
        finally
        {
            JsonFileStore.Delete(MessagePath(code));
        }
    }

    [Fact]
    public async Task OnlineStatus_UpdatesAreVisibleInRoomStatus()
    {
        var code = TestData.NewCode();
        using var service = Create();

        await service.UpdateRoomOnlineStatusAsync(code, "sender", "conn-1", true);
        await service.UpdateRoomOnlineStatusAsync(code, "receiver", "conn-2", true);

        var status = await service.GetRoomStatusAsync(code);
        Assert.True(status.Exists);
        Assert.True(status.SenderOnline);
        Assert.True(status.ReceiverOnline);
        Assert.Equal(new List<string> { code }, await service.FindClientRoomsAsync("conn-1"));

        // 未指定角色时按连接 ID 回退定位
        await service.UpdateRoomOnlineStatusAsync(code, null, "conn-1", false);
        Assert.False((await service.GetRoomStatusAsync(code)).SenderOnline);
    }

    [Fact]
    public async Task CleanupExpiredRooms_RemovesMessageFile()
    {
        var code = TestData.NewCode();
        // 负数有效期：房间创建即过期，用于验证清理分支
        using var service = Create(roomExpirationHours: "-1");
        try
        {
            await service.SaveMessageAsync(Message(code, "expired"));
            Assert.True(File.Exists(MessagePath(code)));

            await service.CleanupExpiredRoomsAsync();

            Assert.False(File.Exists(MessagePath(code)));
            Assert.False((await service.GetRoomStatusAsync(code)).Exists);
        }
        finally
        {
            JsonFileStore.Delete(MessagePath(code));
        }
    }
}
