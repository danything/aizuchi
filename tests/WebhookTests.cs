using System.Net;
using System.Text;
using Aizuchi.Core;
using Aizuchi.Slack;
using Microsoft.Extensions.Logging.Abstractions;

[TestClass]
public class WebhookTests
{
    public TestContext TestContext { get; set; } = null!;

    private sealed class FakeSource(string name, WebhookOutcome outcome) : IWebhookSource
    {
        public string Name => name;
        public WebhookRequest? Last;
        public Task<WebhookOutcome> HandleAsync(WebhookRequest request, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult(outcome);
        }
    }

    private sealed class FakePoster(Exception? fail = null) : IChannelPoster
    {
        public readonly List<(string Channel, string Markdown)> Posts = [];
        public Task PostAsync(string channel, string markdown, CancellationToken ct)
        {
            if (fail is not null) throw fail;
            Posts.Add((channel, markdown));
            return Task.CompletedTask;
        }
    }

    private static WebhookRequest Req(string body = "{}") =>
        new(_ => null, Encoding.UTF8.GetBytes(body));

    private Task<WebhookEndpoint.Reply> Handle(WebhookEndpoint ep, string name, WebhookRequest? req = null) =>
        ep.HandleAsync(name, req ?? Req(), TestContext.CancellationToken);

    [TestMethod]
    public async Task 知らない送り元は404_大きすぎる本文は413()
    {
        var ep = new WebhookEndpoint([new FakeSource("a", new WebhookOutcome.Ignore("x"))], new FakePoster(), NullLogger.Instance);
        Assert.AreEqual(404, (await Handle(ep, "b")).Status);
        Assert.AreEqual(200, (await Handle(ep, "A")).Status); // 名前の大小は見ない
        var huge = new WebhookRequest(_ => null, new byte[WebhookEndpoint.MaxBodyBytes + 1]);
        Assert.AreEqual(413, (await Handle(ep, "a", huge)).Status);
    }

    [TestMethod]
    public async Task 投稿は200_拒否はその状態コード_投稿失敗は503で再送に任せる()
    {
        var poster = new FakePoster();
        var ok = new WebhookEndpoint([new FakeSource("a", new WebhookOutcome.Post("C1", "hi"))], poster, NullLogger.Instance);
        Assert.AreEqual(200, (await Handle(ok, "a")).Status);
        Assert.HasCount(1, poster.Posts);
        Assert.AreEqual(("C1", "hi"), poster.Posts[0]);

        var rejected = new WebhookEndpoint([new FakeSource("a", new WebhookOutcome.Reject(401, "bad"))], poster, NullLogger.Instance);
        var r = await Handle(rejected, "a");
        Assert.AreEqual(401, r.Status);
        Assert.AreEqual("bad", r.Text);
        Assert.HasCount(1, poster.Posts); // 拒否では投稿しない

        var broken = new WebhookEndpoint([new FakeSource("a", new WebhookOutcome.Post("C1", "hi"))],
            new FakePoster(new SlackApiException("chat.postMessage", "channel_not_found")), NullLogger.Instance);
        Assert.AreEqual(503, (await Handle(broken, "a")).Status);
    }

    // ---- Slack 側の投稿口 ----

    private sealed class FakeSlack : HttpMessageHandler
    {
        public readonly List<string> Bodies = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"ts":"1700000000.000100"}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    [TestMethod]
    public async Task Slackへの投稿は長ければ続きを最初の投稿のスレッドに入れる()
    {
        var fake = new FakeSlack();
        var connector = new SlackConnector(
            new SlackApi(new HttpClient(fake), "xoxb", NullLogger.Instance),
            new SlackOptions("xoxb", "xapp", true), 0, NullLogger.Instance);

        // 3,800 バイトを超えるので 2 通に分かれる
        var markdown = "**題名**\n\n" + new string('x', 3000) + "\n" + new string('y', 3000);
        await connector.PostAsync("C1", markdown, TestContext.CancellationToken);

        Assert.HasCount(2, fake.Bodies);
        // 非 ASCII は \uXXXX でエスケープされて出るので、文字列比較ではなく JSON として読む
        var first = System.Text.Json.JsonDocument.Parse(fake.Bodies[0]).RootElement;
        var second = System.Text.Json.JsonDocument.Parse(fake.Bodies[1]).RootElement;
        Assert.AreEqual("C1", first.GetProperty("channel").GetString());
        Assert.StartsWith("*題名*", first.GetProperty("text").GetString()!);       // Markdown → mrkdwn
        Assert.IsFalse(first.TryGetProperty("thread_ts", out _));                  // 最初はトップレベル
        Assert.AreEqual("1700000000.000100", second.GetProperty("thread_ts").GetString());
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public readonly List<string> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state,
            Exception? ex, Func<TState, Exception?, string> format) => Lines.Add(format(state, ex));
    }

    [TestMethod]
    public async Task ログには設定の名前を書き_理由の改行は置き換える()
    {
        var log = new ListLogger();
        var ep = new WebhookEndpoint([new FakeSource("anarlog", new WebhookOutcome.Ignore("処理済み x\nINFO 偽の行"))], new FakePoster(), log);
        Assert.AreEqual(200, (await Handle(ep, "AnArLog")).Status);
        Assert.HasCount(1, log.Lines);
        Assert.AreEqual("webhook 受信 source=anarlog 投稿なし: 処理済み x?INFO 偽の行", log.Lines[0]);
    }
}
