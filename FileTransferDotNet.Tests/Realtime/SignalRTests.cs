using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace FileTransferDotNet.Tests.Realtime;

/// <summary>
/// SignalR 实时链路：文本房间收发、离线补发、非法参数、桌面共享角色占用与重连接管。
/// </summary>
public class SignalRTests : IClassFixture<TestApp>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly TestApp _app;

    public SignalRTests(TestApp app) => _app = app;

    private HubConnection Connect(string path) =>
        new HubConnectionBuilder()
            .WithUrl($"http://localhost{path}", options =>
            {
                // TestServer 不走真实端口：消息处理器直接接到内存管道
                options.HttpMessageHandlerFactory = _ => _app.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
            })
            .Build();

    private static Task<T> ExpectAsync<T>(HubConnection connection, string method)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<T>(method, value => tcs.TrySetResult(value));
        return WaitAsync(tcs.Task, method);
    }

    private static async Task<T> WaitAsync<T>(Task<T> task, string what)
    {
        var finished = await Task.WhenAny(task, Task.Delay(Timeout));
        Assert.True(finished == task, $"等待 {what} 超时");
        return await task;
    }

    private string CreateRoom() => _app.SeedRoom();

    [Fact]
    public async Task TextHub_DeliversMessageToPeer()
    {
        var code = CreateRoom();

        await using var sender = Connect("/textHub");
        var senderConnected = ExpectAsync<JsonElement>(sender, "Connected");
        await sender.StartAsync();
        await sender.InvokeAsync("JoinTextRoom", code, "sender");
        await senderConnected;

        await using var receiver = Connect("/textHub");
        var receiverConnected = ExpectAsync<JsonElement>(receiver, "Connected");
        var received = ExpectAsync<JsonElement>(receiver, "TextMessageReceived");
        await receiver.StartAsync();
        await receiver.InvokeAsync("JoinTextRoom", code, "receiver");
        await receiverConnected;

        await sender.InvokeAsync("SendTextMessage", code, "你好 SignalR");

        var payload = await received;
        Assert.Equal("你好 SignalR", payload.GetProperty("payload").GetProperty("content").GetString());
        Assert.True(payload.GetProperty("payload").GetProperty("isOnline").GetBoolean());
    }

    [Fact]
    public async Task TextHub_OfflineReceiver_GetsMessageOnJoin()
    {
        var code = CreateRoom();

        await using (var sender = Connect("/textHub"))
        {
            var connected = ExpectAsync<JsonElement>(sender, "Connected");
            var selfEcho = ExpectAsync<JsonElement>(sender, "TextMessageReceived");
            await sender.StartAsync();
            await sender.InvokeAsync("JoinTextRoom", code, "sender");
            await connected;

            await sender.InvokeAsync("SendTextMessage", code, "离线留言");
            // 发送方也在房间里，收到回显即表示消息已落盘
            await selfEcho;
        }

        await using var receiver = Connect("/textHub");
        var offline = ExpectAsync<JsonElement>(receiver, "OfflineMessages");
        await receiver.StartAsync();
        await receiver.InvokeAsync("JoinTextRoom", code, "receiver");

        var payload = await offline;
        var first = payload.GetProperty("payload").EnumerateArray().First();
        Assert.Equal("离线留言", first.GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("hacker")]
    [InlineData("")]
    public async Task TextHub_InvalidRole_ReportsError(string role)
    {
        var code = CreateRoom();
        await using var client = Connect("/textHub");
        var error = ExpectAsync<JsonElement>(client, "error");
        await client.StartAsync();

        await client.InvokeAsync("JoinTextRoom", code, role);

        var payload = await error;
        Assert.Equal("连接参数无效", payload.GetProperty("message").GetString());
    }

    [Fact]
    public async Task TextHub_UnknownRoom_ReportsError()
    {
        await using var client = Connect("/textHub");
        var error = ExpectAsync<JsonElement>(client, "error");
        await client.StartAsync();

        await client.InvokeAsync("JoinTextRoom", TestData.NewCode(10), "sender");

        Assert.Equal("房间不存在或已过期", (await error).GetProperty("message").GetString());
    }

    [Fact]
    public async Task TextHub_SendToUnknownRoom_ReportsErrorAndDoesNotPersist()
    {
        var code = TestData.NewCode(10);
        await using var client = Connect("/textHub");
        var error = ExpectAsync<JsonElement>(client, "error");
        await client.StartAsync();

        await client.InvokeAsync("SendTextMessage", code, "没有房间的消息");

        Assert.Equal("房间不存在或已过期", (await error).GetProperty("message").GetString());
        // 房间不存在就不该落盘：否则任意取件码都能往 state/text 下堆消息文件
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "state", "text", $"{code}.json")));
    }

    [Fact]
    public async Task DesktopHub_SecondSenderIsRejected()
    {
        var code = CreateRoom();

        await using var first = Connect("/signalr/desktop-share");
        var firstJoined = ExpectAsync<JsonElement>(first, "joined");
        await first.StartAsync();
        await first.InvokeAsync("JoinDesktopShareRoom", code, "sender", null);
        await firstJoined;

        await using var second = Connect("/signalr/desktop-share");
        var error = ExpectAsync<string>(second, "error");
        await second.StartAsync();
        await second.InvokeAsync("JoinDesktopShareRoom", code, "sender", null);

        Assert.Contains("占用", await error);
    }

    [Fact]
    public async Task DesktopHub_ReconnectToken_TakesOverRole()
    {
        var code = CreateRoom();

        await using var first = Connect("/signalr/desktop-share");
        var firstJoined = ExpectAsync<JsonElement>(first, "joined");
        await first.StartAsync();
        await first.InvokeAsync("JoinDesktopShareRoom", code, "sender", null);
        var token = (await firstJoined).GetProperty("reconnectToken").GetString();
        Assert.False(string.IsNullOrEmpty(token));

        // 自动重连：新连接带着原令牌，应接管而不是被"角色占用"拒绝
        await using var reconnect = Connect("/signalr/desktop-share");
        var rejoined = ExpectAsync<JsonElement>(reconnect, "joined");
        await reconnect.StartAsync();
        await reconnect.InvokeAsync("JoinDesktopShareRoom", code, "sender", token);

        Assert.Equal(code, (await rejoined).GetProperty("roomCode").GetString());
    }

    [Fact]
    public async Task DesktopHub_SignalMessage_ReachesPeer()
    {
        var code = CreateRoom();

        await using var sender = Connect("/signalr/desktop-share");
        var senderJoined = ExpectAsync<JsonElement>(sender, "joined");
        await sender.StartAsync();
        await sender.InvokeAsync("JoinDesktopShareRoom", code, "sender", null);
        await senderJoined;

        await using var receiver = Connect("/signalr/desktop-share");
        var receiverJoined = ExpectAsync<JsonElement>(receiver, "joined");
        var delivered = ExpectAsync<JsonElement>(receiver, "webrtc-message");
        await receiver.StartAsync();
        await receiver.InvokeAsync("JoinDesktopShareRoom", code, "receiver", null);
        await receiverJoined;

        await sender.InvokeAsync("SendWebRTCMessage", code, new { type = "offer", sdp = "v=0" });

        var message = await delivered;
        Assert.Equal("offer", message.GetProperty("type").GetString());
        Assert.False(string.IsNullOrEmpty(message.GetProperty("to").GetString()));
    }
}
