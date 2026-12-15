using Aizuchi.Core;
using Microsoft.Extensions.Logging.Abstractions;
using System.Threading.Tasks;

/// <summary>コネクタもプロバイダも偽物にして、返信の流れ本体だけを確かめる</summary>
[TestClass]
public class BotTests
{
    public TestContext TestContext { get; set; } = null!;

    private sealed class FakeProvider(string[] chunks, StopKind stop = StopKind.Completed, Exception? fail = null) : ILlmProvider
    {
        public LlmRequest? LastRequest;
        public string Name => "fake";
        public async Task<LlmResult> StreamAsync(LlmRequest request, Func<string, Task> onText, CancellationToken ct)
        {
            LastRequest = request;
            foreach (var c in chunks) await onText(c);
            if (fail is not null) throw fail;
            return new LlmResult(string.Concat(chunks), stop, "fake-1", 10, 20);
        }
    }

    private sealed class FakeConversation(IReadOnlyList<ChatMessage> history) : IConversation, IReplyDraft
    {
        public readonly List<string> Updates = [];
        public string? Final;
        public string? Failure;
        public bool Began;

        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(int max, CancellationToken ct) => Task.FromResult(history);
        public Task<IReplyDraft> BeginReplyAsync(CancellationToken ct) { Began = true; return Task.FromResult<IReplyDraft>(this); }
        public Task UpdateAsync(string markdown, CancellationToken ct) { Updates.Add(markdown); return Task.CompletedTask; }
        public Task FinishAsync(string markdown, CancellationToken ct) { Final = markdown; return Task.CompletedTask; }
        public Task FailAsync(string reason, CancellationToken ct) { Failure = reason; return Task.CompletedTask; }
    }

    private static readonly BotOptions Options = new("sys", 50, TimeSpan.Zero, null, 8000, 0);
    private static readonly IReadOnlyList<ChatMessage> History = [new("user", "hi")];

    [TestMethod]
    public async Task ストリームを流し込んで確定する()
    {
        var provider = new FakeProvider(["こん", "にちは"]);
        var conv = new FakeConversation(History);
        await new Bot(provider, Options, null, [], NullLogger.Instance).HandleAsync(new IncomingMessage("c", "C1", "hi", conv), TestContext.CancellationToken);

        Assert.AreEqual("sys", provider.LastRequest!.SystemPrompt);
        Assert.AreSequenceEqual(History, provider.LastRequest.Messages);
        Assert.AreSequenceEqual(["こん", "こんにちは"], conv.Updates); // 間隔 0 なので毎回更新
        Assert.AreEqual("こんにちは", conv.Final);
        Assert.IsNull(conv.Failure);
    }

    [TestMethod]
    public async Task 履歴が空なら何もしない()
    {
        var conv = new FakeConversation([]);
        await new Bot(new FakeProvider(["x"]), Options, null, [], NullLogger.Instance).HandleAsync(new IncomingMessage("c", "C1", "hi", conv), TestContext.CancellationToken);
        Assert.IsFalse(conv.Began);
    }

    [TestMethod]
    public async Task 途中切れと拒絶は文言を添える()
    {
        var truncated = new FakeConversation(History);
        await new Bot(new FakeProvider(["長い"], StopKind.Truncated), Options, null, [], NullLogger.Instance).HandleAsync(new IncomingMessage("c", "C1", "hi", truncated), TestContext.CancellationToken);
        Assert.StartsWith("長い\n\n_(出力上限", truncated.Final);

        var refused = new FakeConversation(History);
        await new Bot(new FakeProvider(["途中"], StopKind.Refused), Options, null, [], NullLogger.Instance).HandleAsync(new IncomingMessage("c", "C1", "hi", refused), TestContext.CancellationToken);
        Assert.AreEqual("この依頼には応答できませんでした。", refused.Final);
    }

    [TestMethod]
    public async Task ツール上限は途中までを残して打ち切りを添える()
    {
        var some = new FakeConversation(History);
        await new Bot(new FakeProvider(["ここまで分かった"], StopKind.ToolLimited), Options, null, [], NullLogger.Instance).HandleAsync(new IncomingMessage("c", "C1", "hi", some), TestContext.CancellationToken);
        Assert.StartsWith("ここまで分かった\n\n_(調べもの", some.Final);
        Assert.IsNull(some.Failure);

        // 一言も出せずに尽きたときは、依頼を分けるよう促す
        var empty = new FakeConversation(History);
        await new Bot(new FakeProvider([], StopKind.ToolLimited), Options, null, [], NullLogger.Instance).HandleAsync(new IncomingMessage("c", "C1", "hi", empty), TestContext.CancellationToken);
        Assert.Contains("依頼を分けて", empty.Final!);
    }

    [TestMethod]
    public async Task 履歴に貼られた鍵はLLMに渡す前に伏せる()
    {
        var provider = new FakeProvider(["ok"]);
        var conv = new FakeConversation([new("user", "anarlog add whsec_0123456789abcdef お願い"), new("user", "hi")]);
        await new Bot(provider, Options, null, [], NullLogger.Instance).HandleAsync(new IncomingMessage("c", "C1", "hi", conv), TestContext.CancellationToken);
        Assert.DoesNotContain("0123456789abcdef", provider.LastRequest!.Messages[0].Content);
        Assert.Contains("whsec_…(伏せ)", provider.LastRequest.Messages[0].Content);
    }

    private sealed class EchoCommand : IChatCommand
    {
        public Task<string?> TryHandleAsync(IncomingMessage m, CancellationToken ct) =>
            Task.FromResult(m.Text.StartsWith("echo ") ? m.Text[5..] : null);
    }

    [TestMethod]
    public async Task 手動コマンドはLLMを通らずに返す()
    {
        var provider = new FakeProvider(["LLM が答えた"]);
        var conv = new FakeConversation(History);
        var bot = new Bot(provider, Options, null, [], NullLogger.Instance, [new EchoCommand()]);
        await bot.HandleAsync(new IncomingMessage("c", "C1", "echo そのまま", conv), TestContext.CancellationToken);
        Assert.AreEqual("そのまま", conv.Final);
        Assert.IsNull(provider.LastRequest);     // LLM は呼ばれていない
    }

    [TestMethod]
    public async Task 失敗したら下書きにエラーを書く()
    {
        var conv = new FakeConversation(History);
        var provider = new FakeProvider(["a"], fail: new LlmException("Claude API HTTP 529", "overloaded"));
        await new Bot(provider, Options, null, [], NullLogger.Instance).HandleAsync(new IncomingMessage("c", "C1", "hi", conv), TestContext.CancellationToken);
        Assert.IsNull(conv.Final);
        Assert.AreEqual("Claude API HTTP 529", conv.Failure);
    }

    private sealed class FakeClock : TimeProvider
    {
        public long Now;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => 1000; // 1 tick = 1ms
    }

    [TestMethod]
    public void 間引きは初回即通し以後は間隔ごと()
    {
        var clock = new FakeClock();
        var t = new Throttle(TimeSpan.FromMilliseconds(100), clock);
        Assert.IsTrue(t.Due());
        clock.Now = 50; Assert.IsFalse(t.Due());
        clock.Now = 100; Assert.IsTrue(t.Due());
        clock.Now = 150; Assert.IsFalse(t.Due());
    }

    [TestMethod]
    public async Task stop_reasonの対応()
    {
        Assert.AreEqual(StopKind.Truncated, Aizuchi.Claude.ClaudeProvider.ToStopKind("max_tokens"));
        Assert.AreEqual(StopKind.Refused, Aizuchi.Claude.ClaudeProvider.ToStopKind("refusal"));
        Assert.AreEqual(StopKind.Completed, Aizuchi.Claude.ClaudeProvider.ToStopKind("end_turn"));
        Assert.AreEqual(StopKind.Completed, Aizuchi.Claude.ClaudeProvider.ToStopKind(null));
    }
}