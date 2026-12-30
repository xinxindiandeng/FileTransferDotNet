using System.Runtime.CompilerServices;
using Xunit;

// 所有测试共享 bin/state 目录与 rooms.json，且性能用例需要稳定的计时环境，
// 因此整体串行执行；并发能力由用例内部的并行任务验证（多用户并行上传等）。
[assembly: CollectionBehavior(DisableTestParallelization = true)]

internal static class TestEnvironment
{
    /// <summary>
    /// 每轮测试从空的 state 目录开始：房间索引/上传会话/文本消息都是跨进程持久化的，
    /// 不清会让上一轮残留的房间把 MaxRooms 上限吃掉，导致用例互相污染。
    /// </summary>
    [ModuleInitializer]
    internal static void ResetStateDirectory()
    {
        var stateRoot = Path.Combine(AppContext.BaseDirectory, "state");
        try
        {
            if (Directory.Exists(stateRoot))
            {
                Directory.Delete(stateRoot, true);
            }
        }
        catch (IOException)
        {
            // 还有句柄没释放就放弃清理，本轮用例用不同取件码，不会互相踩
        }
    }
}
