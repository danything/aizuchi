using System.Text.Json;
using Aizuchi.Core;
using Microsoft.Extensions.Logging.Abstractions;

[TestClass]
public class MemoryTests
{
    public TestContext TestContext { get; set; } = null!;

    private static string TempDir() => Directory.CreateTempSubdirectory("aizuchi-mem-").FullName;

    [TestMethod]
    public async Task ファイルに書いて読み戻せる_無ければ空()
    {
        var store = new FileMemoryStore(TempDir());
        Assert.AreEqual("", await store.ReadAsync("shared", TestContext.CancellationToken));
        await store.WriteAsync("shared", "- a\n", TestContext.CancellationToken);
        await store.WriteAsync("C0123/../x", "- ch\n", TestContext.CancellationToken);
        Assert.AreEqual("- a\n", await store.ReadAsync("shared", TestContext.CancellationToken));
        Assert.AreEqual("- ch\n", await store.ReadAsync("C0123/../x", TestContext.CancellationToken));
        Assert.EndsWith(Path.Combine("channels", "C0123____x.md"), store.PathFor("C0123/../x"));
    }

    [TestMethod]
    public async Task 追記は末尾に足し_上限を超えたら断る()
    {
        var store = new FileMemoryStore(TempDir());
        var tools = MemoryTools.For(store, "C1", 30);
        var append = tools.Single(t => t.Name == "memory_append");

        var r1 = await append.InvokeAsync(JsonDocument.Parse("""{"scope":"shared","text":"- 社名は danything"}""").RootElement, TestContext.CancellationToken);
        Assert.IsFalse(r1.IsError);
        var r2 = await append.InvokeAsync(JsonDocument.Parse("""{"scope":"channel","text":"- ch"}""").RootElement, TestContext.CancellationToken);
        Assert.IsFalse(r2.IsError);
        Assert.AreEqual("- 社名は danything\n", await store.ReadAsync("shared", TestContext.CancellationToken));
        Assert.AreEqual("- ch\n", await store.ReadAsync("C1", TestContext.CancellationToken));

        var r3 = await append.InvokeAsync(JsonDocument.Parse("""{"scope":"shared","text":"- とても長い追記でいっぱいいっぱいになる文章"}""").RootElement, TestContext.CancellationToken);
        Assert.IsTrue(r3.IsError);
        Assert.Contains("memory_replace", r3.Content);
        Assert.AreEqual("- 社名は danything\n", await store.ReadAsync("shared", TestContext.CancellationToken));

        var empty = await append.InvokeAsync(JsonDocument.Parse("""{"scope":"shared","text":""}""").RootElement, TestContext.CancellationToken);
        Assert.IsTrue(empty.IsError);
    }

    [TestMethod]
    public async Task 置き換えと全消去()
    {
        var store = new FileMemoryStore(TempDir());
        var replace = MemoryTools.For(store, "C1", 100).Single(t => t.Name == "memory_replace");
        await replace.InvokeAsync(JsonDocument.Parse("""{"scope":"shared","content":"- x\n- y"}""").RootElement, TestContext.CancellationToken);
        Assert.AreEqual("- x\n- y\n", await store.ReadAsync("shared", TestContext.CancellationToken));
        var r = await replace.InvokeAsync(JsonDocument.Parse("""{"scope":"shared","content":""}""").RootElement, TestContext.CancellationToken);
        Assert.Contains("消去", r.Content);
        Assert.AreEqual("", await store.ReadAsync("shared", TestContext.CancellationToken));
    }

    [TestMethod]
    public void ツールのスキーマは正しいJSON()
    {
        foreach (var t in MemoryTools.For(new FileMemoryStore(TempDir()), "C1", 100))
        {
            var schema = JsonDocument.Parse(t.InputSchemaJson).RootElement;
            Assert.AreEqual("object", schema.GetProperty("type").GetString());
            Assert.AreEqual(2, schema.GetProperty("properties").GetProperty("scope").GetProperty("enum").GetArrayLength());
        }
    }

    [TestMethod]
    public void system_promptの記憶セクション()
    {
        var section = MemoryPrompt.Section(new MemorySnapshot("- 用語: denpa = 録画アプリ\n", ""), 8000);
        Assert.Contains("## shared\n- 用語: denpa = 録画アプリ", section);
        Assert.Contains("## channel\n(まだ何もありません)", section);
        Assert.Contains("8000 文字", section);
    }

    [TestMethod]
    [DataRow("memory", false, null)]
    [DataRow("記憶", false, null)]
    [DataRow("memory channel", true, null)]
    [DataRow("記憶 チャンネル", true, null)]
    [DataRow("Memory ```\n- a\n- b\n```", false, "- a\n- b")]
    [DataRow("memory channel\n```md\n- c\n```", true, "- c")]
    [DataRow("memory ```\n```", false, "")]
    public void 手動コマンドの解釈(string text, bool isChannel, string? replacement)
    {
        Assert.IsTrue(MemoryCommand.TryParse(text, out var cmd));
        Assert.AreEqual(isChannel, cmd.IsChannel);
        Assert.AreEqual(replacement, cmd.Replacement);
    }

    [TestMethod]
    [DataRow("memory とは何ですか")]
    [DataRow("記憶力を上げるには")]
    [DataRow("こんにちは")]
    public void 手動コマンドでないもの(string text)
    {
        Assert.IsFalse(MemoryCommand.TryParse(text, out _));
    }

    private sealed class SpyProvider : ILlmProvider
    {
        public LlmRequest? Last;
        public string Name => "spy";
        public Task<LlmResult> StreamAsync(LlmRequest request, Func<string, Task> onText, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult(new LlmResult("ok", StopKind.Completed, "m", 1, 1));
        }
    }

    private sealed class FakeConversation : IConversation, IReplyDraft
    {
        public string? Final;
        public Task<IReadOnlyList<ChatMessage>> HistoryAsync(int max, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ChatMessage>>([new("user", "hi")]);
        public Task<IReplyDraft> BeginReplyAsync(CancellationToken ct) => Task.FromResult<IReplyDraft>(this);
        public Task UpdateAsync(string markdown, CancellationToken ct) => Task.CompletedTask;
        public Task FinishAsync(string markdown, CancellationToken ct) { Final = markdown; return Task.CompletedTask; }
        public Task FailAsync(string reason, CancellationToken ct) => Task.CompletedTask;
    }

    [TestMethod]
    public async Task Botは記憶をsystem_promptに差し込みツールを渡す()
    {
        var store = new FileMemoryStore(TempDir());
        await store.WriteAsync("shared", "- 社名は danything\n", TestContext.CancellationToken);
        var provider = new SpyProvider();
        var bot = new Bot(provider, new BotOptions("base", 50, TimeSpan.Zero, "x", 8000, 0), store, [], NullLogger.Instance);
        var conv = new FakeConversation();

        await bot.HandleAsync(new IncomingMessage("c", "C1", "教えて", conv), TestContext.CancellationToken);

        Assert.StartsWith("base", provider.Last!.SystemPrompt);
        Assert.Contains("- 社名は danything", provider.Last.SystemPrompt);
        Assert.AreSequenceEqual(["memory_append", "memory_replace"], provider.Last.Tools.Select(t => t.Name));
        Assert.AreEqual("ok", conv.Final);
    }

    [TestMethod]
    public async Task 手動コマンドはLLMを通さず表示と置き換えをする()
    {
        var store = new FileMemoryStore(TempDir());
        var provider = new SpyProvider();
        var bot = new Bot(provider, new BotOptions("base", 50, TimeSpan.Zero, "x", 8000, 0), store, [], NullLogger.Instance);

        var show = new FakeConversation();
        await bot.HandleAsync(new IncomingMessage("c", "C1", "memory", show), TestContext.CancellationToken);
        Assert.IsNull(provider.Last);
        Assert.Contains("まだ何もありません", show.Final!);

        var replace = new FakeConversation();
        await bot.HandleAsync(new IncomingMessage("c", "C1", "memory channel ```\n- ここは開発チャンネル\n```", replace), TestContext.CancellationToken);
        Assert.AreEqual("- ここは開発チャンネル\n", await store.ReadAsync("C1", TestContext.CancellationToken));
        Assert.Contains("- ここは開発チャンネル", replace.Final!);
        Assert.IsNull(provider.Last);
    }
}
