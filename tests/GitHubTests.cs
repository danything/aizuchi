using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aizuchi.Core;
using Aizuchi.GitHub;

[TestClass]
public class GitHubTests
{
    public TestContext TestContext { get; set; } = null!;

    /// <summary>叩かれたパスに応じて決めた JSON を返す偽 GitHub</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        public readonly Dictionary<string, (HttpStatusCode Status, string Body)> Routes = new();
        public readonly List<string> Calls = [];
        public readonly List<string?> Auths = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            Calls.Add(path);
            Auths.Add(request.Headers.Authorization?.Parameter);
            var key = Routes.Keys.Where(k => path.StartsWith(k, StringComparison.Ordinal)).OrderByDescending(k => k.Length).FirstOrDefault();
            var (status, body) = key is null ? (HttpStatusCode.NotFound, """{"message":"Not Found"}""") : Routes[key];
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class FixedAuth(Dictionary<string, string> owners) : IGitHubAuth
    {
        public Task<IReadOnlyDictionary<string, string>> OwnersAsync(CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<string, string>>(owners);
        public Task<string> TokenForAsync(string owner, CancellationToken ct) => Task.FromResult("tok-" + owner);
    }

    private async Task<(GitHubToolPack Pack, FakeGitHub Fake)> Pack()
    {
        var fake = new FakeGitHub();
        var client = new GitHubClient(new HttpClient(fake), new FixedAuth(new() { ["danything"] = "Organization", ["5ym"] = "User" }));
        return (await GitHubToolPack.CreateAsync(client, TestContext.CancellationToken), fake);
    }

    private static ITool Tool(GitHubToolPack pack, string name) => pack.Tools.Single(t => t.Name == name);
    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement;

    [TestMethod]
    public void JWTはRS256で署名され_iatが60秒戻っている()
    {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportRSAPrivateKeyPem();
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        var jwt = GitHubJwt.Create("12345", pem, now);
        var parts = jwt.Split('.');
        Assert.AreEqual(3, parts.Length);

        static byte[] FromB64Url(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        var header = JsonDocument.Parse(FromB64Url(parts[0])).RootElement;
        var payload = JsonDocument.Parse(FromB64Url(parts[1])).RootElement;
        Assert.AreEqual("RS256", header.GetProperty("alg").GetString());
        Assert.AreEqual("12345", payload.GetProperty("iss").GetString());
        Assert.AreEqual(1_700_000_000 - 60, payload.GetProperty("iat").GetInt64());
        Assert.AreEqual(1_700_000_000 + 540, payload.GetProperty("exp").GetInt64());
        var ok = rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromB64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        Assert.IsTrue(ok);
    }

    [TestMethod]
    public async Task Appはinstallationを拾いトークンを使い回す()
    {
        using var rsa = RSA.Create(2048);
        var fake = new FakeGitHub();
        fake.Routes["/app/installations"] = (HttpStatusCode.OK, """[{"id":11,"account":{"login":"danything","type":"Organization"}},{"id":22,"account":{"login":"5ym","type":"User"}},{"id":33,"account":{"login":"other","type":"Organization"}}]""");
        fake.Routes["/app/installations/11/access_tokens"] = (HttpStatusCode.OK, """{"token":"ghs_dany","expires_at":"2099-01-01T00:00:00Z"}""");
        var auth = new AppAuth(new HttpClient(fake), "1", rsa.ExportRSAPrivateKeyPem(), ["danything", "5ym"]);

        var owners = await auth.OwnersAsync(TestContext.CancellationToken);
        Assert.AreSequenceEqual(["danything", "5ym"], owners.Keys);
        Assert.AreEqual("Organization", owners["danything"]);

        Assert.AreEqual("ghs_dany", await auth.TokenForAsync("DanyThing", TestContext.CancellationToken));
        Assert.AreEqual("ghs_dany", await auth.TokenForAsync("danything", TestContext.CancellationToken));
        Assert.AreEqual(1, fake.Calls.Count(c => c.Contains("access_tokens")));
        Assert.AreEqual(3, fake.Auths[0]!.Split('.').Length); // installations は JWT で
    }

    [TestMethod]
    public async Task 読めないownerは断る()
    {
        var (pack, _) = await Pack();
        var r = await Tool(pack, "github_list").InvokeAsync(Args("""{"repo":"someone/else","kind":"issues"}"""), TestContext.CancellationToken);
        Assert.IsTrue(r.IsError);
        Assert.Contains("danything, 5ym", r.Content);
        var bad = await Tool(pack, "github_get").InvokeAsync(Args("""{"repo":"noslash","number":1}"""), TestContext.CancellationToken);
        Assert.IsTrue(bad.IsError);
    }

    [TestMethod]
    public async Task 一覧はPRを落として整形する()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/repos/danything/denpa/issues?state=open"] = (HttpStatusCode.OK, """
            [{"number":5,"title":"録画が落ちる","state":"open","user":{"login":"5ym"},"labels":[{"name":"bug"}],"updated_at":"2026-09-01T00:00:00Z","html_url":"https://github.com/danything/denpa/issues/5"},
             {"number":6,"title":"PR です","state":"open","user":{"login":"5ym"},"labels":[],"updated_at":"2026-09-02T00:00:00Z","html_url":"https://github.com/danything/denpa/pull/6","pull_request":{"url":"x"}}]
            """);
        var r = await Tool(pack, "github_list").InvokeAsync(Args("""{"repo":"danything/denpa","kind":"issues"}"""), TestContext.CancellationToken);
        Assert.IsFalse(r.IsError);
        Assert.AreEqual("- Issue #5 (open) 録画が落ちる [bug] by 5ym, updated 2026-09-01 <https://github.com/danything/denpa/issues/5>\n", r.Content);
        Assert.AreEqual("tok-danything", fake.Auths[0]);
    }

    [TestMethod]
    public async Task ファイルは行番号付きで範囲を切り出す()
    {
        var (pack, fake) = await Pack();
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes("line1\nline2\nline3\nline4\n"));
        fake.Routes["/repos/danything/aizuchi/contents/src/Bot.cs"] = (HttpStatusCode.OK, $$"""{"type":"file","size":24,"encoding":"base64","content":"{{content}}","path":"src/Bot.cs","html_url":"https://github.com/danything/aizuchi/blob/main/src/Bot.cs"}""");
        var r = await Tool(pack, "github_read_file").InvokeAsync(Args("""{"repo":"danything/aizuchi","path":"src/Bot.cs","start_line":2,"end_line":3}"""), TestContext.CancellationToken);
        Assert.AreEqual("<https://github.com/danything/aizuchi/blob/main/src/Bot.cs> 行 2-3 / 全 5 行\n```\n2: line2\n3: line3\n```\n…続きは start_line=4 で\n", r.Content);
    }

    [TestMethod]
    public async Task 検索はownerの種別で修飾子を変える()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/search/code"] = (HttpStatusCode.OK, """{"total_count":1,"items":[{"path":"src/a.cs","repository":{"full_name":"danything/aizuchi"},"html_url":"u"}]}""");
        var r = await Tool(pack, "github_search").InvokeAsync(Args("""{"kind":"code","query":"WebSocket","limit":5}"""), TestContext.CancellationToken);
        Assert.StartsWith("2 件中", r.Content);
        Assert.Contains("q=WebSocket%20org%3Adanything", fake.Calls[0]);
        Assert.Contains("q=WebSocket%20user%3A5ym", fake.Calls[1]);

        fake.Calls.Clear();
        fake.Routes["/search/issues"] = (HttpStatusCode.OK, """{"total_count":0,"items":[]}""");
        await Tool(pack, "github_search").InvokeAsync(Args("""{"kind":"prs","query":"fix","repo":"danything/denpa"}"""), TestContext.CancellationToken);
        Assert.Contains("q=fix%20repo%3Adanything%2Fdenpa%20is%3Apr", fake.Calls.Single());
    }

    [TestMethod]
    public async Task 見つからないときはツールの失敗として返し例外にしない()
    {
        var (pack, _) = await Pack();
        var r = await Tool(pack, "github_commits").InvokeAsync(Args("""{"repo":"danything/nothing"}"""), TestContext.CancellationToken);
        Assert.IsTrue(r.IsError);
        Assert.Contains("見つかりません", r.Content);
    }

    [TestMethod]
    public void 設定の解釈()
    {
        static Func<string, string?> Env(params (string, string)[] pairs) => name => pairs.FirstOrDefault(p => p.Item1 == name).Item2;
        Assert.IsNull(GitHubOptions.FromEnvironment(Env()));
        Assert.Throws<ConfigException>(() => GitHubOptions.FromEnvironment(Env(("GITHUB_APP_ID", "1"))));
        Assert.Throws<ConfigException>(() => GitHubOptions.FromEnvironment(Env(("GITHUB_TOKEN", "t"))));
        var app = GitHubOptions.FromEnvironment(Env(("GITHUB_APP_ID", "1"), ("GITHUB_APP_PRIVATE_KEY", "pem"), ("GITHUB_OWNERS", "DanyThing, 5ym")))!;
        Assert.AreSequenceEqual(["danything", "5ym"], app.Owners);
        var pat = GitHubOptions.FromEnvironment(Env(("GITHUB_TOKEN", "t"), ("GITHUB_OWNERS", "danything")))!;
        Assert.AreEqual("t", pat.Token);
    }

    [TestMethod]
    public async Task 道具のスキーマは正しいJSONで_プロンプトにownerが出る()
    {
        var (pack, _) = await Pack();
        Assert.AreEqual(6, pack.Tools.Count);
        foreach (var t in pack.Tools)
            Assert.AreEqual("object", JsonDocument.Parse(t.InputSchemaJson).RootElement.GetProperty("type").GetString());
        Assert.Contains("danything, 5ym", pack.PromptSection);
    }

    [TestMethod]
    public async Task レート上限は待ち時間を出し_ただの403はnull()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_000_000);
        static HttpResponseMessage Res(params (string, string)[] headers)
        {
            var res = new HttpResponseMessage(HttpStatusCode.Forbidden);
            foreach (var (k, v) in headers) res.Headers.TryAddWithoutValidation(k, v);
            return res;
        }

        // 二次上限は Retry-After 秒
        Assert.AreEqual(TimeSpan.FromSeconds(20), GitHubClient.RateLimitWait(Res(("Retry-After", "20")), now));
        // 一次上限は残り 0 + リセット時刻
        Assert.AreEqual(TimeSpan.FromSeconds(45), GitHubClient.RateLimitWait(
            Res(("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", "1000045")), now));
        // 過ぎたリセット時刻は 0 に丸める
        Assert.AreEqual(TimeSpan.Zero, GitHubClient.RateLimitWait(
            Res(("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", "999900")), now));
        // 残りがあるならレート上限ではない(権限不足)
        Assert.IsNull(GitHubClient.RateLimitWait(Res(("X-RateLimit-Remaining", "42")), now));
        Assert.IsNull(GitHubClient.RateLimitWait(Res(), now));
    }
}
