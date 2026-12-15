using System.Net;
using System.Text;
using System.Text.Json;
using Aizuchi.Core;
using Aizuchi.OpenProject;

[TestClass]
public class OpenProjectTests
{
    public TestContext TestContext { get; set; } = null!;

    /// <summary>叩かれたパスに応じて決めた JSON を返す偽 OpenProject</summary>
    private sealed class FakeOp : HttpMessageHandler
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
            var (status, body) = key is null ? (HttpStatusCode.NotFound, "{}") : Routes[key];
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private const string Wp = """
        {"total":2,"count":1,"_embedded":{"elements":[
          {"id":42,"subject":"FAX の自動起票が失敗する","updatedAt":"2026-09-01T10:00:00Z","storyPoints":3,"percentageDone":40,
           "_links":{"status":{"title":"New"},"type":{"title":"Bug"},"assignee":{"title":"澤田 澪"},"sprint":{"title":"Sprint 12"}}}]}}
        """;

    // 実物と同じ形。スプリント API は他プロジェクト(#4)定義のものだけを返す
    private const string Sprints = """
        {"total":2,"_embedded":{"elements":[
          {"id":2,"name":"Rebuilt 1","startDate":"2026-07-18",
           "_links":{"status":{"href":"urn:openproject-org:api:v3:sprints:status:completed"},
                     "definingWorkspace":{"href":"/api/v3/projects/4"}}},
          {"id":1,"name":"Nissan 1","startDate":"2026-07-18",
           "_links":{"status":{"href":"urn:openproject-org:api:v3:sprints:status:active"},
                     "definingWorkspace":{"href":"/api/v3/projects/4"}}}]}}
        """;

    // 割当は一覧 API に出てこないスプリント。これが実態
    private const string Closed = """
        {"total":4,"_embedded":{"elements":[
          {"id":1,"subject":"a","storyPoints":3,"_links":{"status":{"title":"終了"},"sprint":{"href":"/api/v3/sprints/7","title":"Sprints 7"}}},
          {"id":2,"subject":"b","storyPoints":5,"_links":{"status":{"title":"終了"},"sprint":{"href":"/api/v3/sprints/7","title":"Sprints 7"}}},
          {"id":3,"subject":"c","_links":{"status":{"title":"終了"},"sprint":{"href":"/api/v3/sprints/6","title":"Sprints 6"}}},
          {"id":4,"subject":"d","storyPoints":2,"_links":{"status":{"title":"終了"}}}]}}
        """;

    private async Task<(OpenProjectToolPack Pack, FakeOp Fake)> Pack()
    {
        var fake = new FakeOp();
        fake.Routes["/api/v3/users/me"] = (HttpStatusCode.OK, """{"id":1,"name":"aizuchi bot"}""");
        var client = new OpenProjectClient(new HttpClient(fake), new OpenProjectOptions("https://op.example.com", "key123"));
        return (await OpenProjectToolPack.CreateAsync(client, TestContext.CancellationToken), fake);
    }

    private Task<ToolResult> Run(OpenProjectToolPack pack, string name, string args) =>
        pack.Tools.First(t => t.Name == name).InvokeAsync(
            JsonDocument.Parse(args).RootElement, TestContext.CancellationToken);

    [TestMethod]
    public void URLとAPIキーは両方要る()
    {
        static Func<string, string?> Env(params (string, string)[] pairs) => name => pairs.FirstOrDefault(p => p.Item1 == name).Item2;
        Assert.IsNull(OpenProjectOptions.FromEnvironment(Env()));
        Assert.Throws<ConfigException>(() => OpenProjectOptions.FromEnvironment(Env(("OPENPROJECT_URL", "https://op.example.com"))));
        Assert.Throws<ConfigException>(() => OpenProjectOptions.FromEnvironment(Env(("OPENPROJECT_API_KEY", "k"))));
        // セルフホスト前提。絶対 URL でなければ弾く
        Assert.Throws<ConfigException>(() => OpenProjectOptions.FromEnvironment(Env(("OPENPROJECT_URL", "op.example.com"), ("OPENPROJECT_API_KEY", "k"))));
        var o = OpenProjectOptions.FromEnvironment(Env(("OPENPROJECT_URL", "https://op.example.com/"), ("OPENPROJECT_API_KEY", "k")))!;
        Assert.AreEqual("https://op.example.com", o.Url); // 末尾のスラッシュは落とす
    }

    [TestMethod]
    public async Task APIキーはapikeyのパスワードとしてBasicで送る()
    {
        var (_, fake) = await Pack();
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(fake.Auths[0]!));
        Assert.AreEqual("apikey:key123", decoded);
        Assert.AreEqual("/api/v3/users/me", fake.Calls[0]);
    }

    [TestMethod]
    public async Task 道具のスキーマは正しいJSONで_プロンプトにURLが出る()
    {
        var (pack, _) = await Pack();
        Assert.AreEqual(6, pack.Tools.Count);
        foreach (var t in pack.Tools)
            Assert.AreEqual("object", JsonDocument.Parse(t.InputSchemaJson).RootElement.GetProperty("type").GetString());
        Assert.Contains("https://op.example.com", pack.PromptSection);
        Assert.Contains("aizuchi bot", pack.PromptSection);
    }

    [TestMethod]
    public async Task 一覧はリンク付きの1行にまとめる()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/api/v3/projects/shop/work_packages"] = (HttpStatusCode.OK, Wp);
        var r = await Run(pack, "openproject_list", """{"project":"shop"}""");
        Assert.IsFalse(r.IsError);
        Assert.Contains("#42 (New) FAX の自動起票が失敗する [Bug]", r.Content);
        Assert.Contains("担当: 澤田 澪", r.Content);
        Assert.Contains("<https://op.example.com/work_packages/42>", r.Content);
        Assert.StartsWith("2 件中", r.Content);
        // 既定は未完了だけ。status は値ではなく演算子で表す
        Assert.Contains("""{"status":{"operator":"o","values":[]}}""", Uri.UnescapeDataString(fake.Calls[^1]));
    }

    [TestMethod]
    public async Task 検索はsearchで試してから件名に落とす()
    {
        var (pack, fake) = await Pack();
        // search フィルタを知らないバージョンを模す(400 が返る)
        fake.Routes["/api/v3/work_packages"] = (HttpStatusCode.BadRequest, """{"message":"unknown filter"}""");
        var r = await Run(pack, "openproject_search", """{"query":"FAX"}""");
        Assert.IsTrue(r.IsError); // 2 回目も 400 なら素直に失敗する

        var tried = fake.Calls.TakeLast(2).Select(Uri.UnescapeDataString).ToList();
        Assert.Contains("""{"search":{"operator":"**","values":["FAX"]}}""", tried[0]);
        Assert.Contains("""{"subjectOrId":{"operator":"**","values":["FAX"]}}""", tried[1]);
    }

    [TestMethod]
    public async Task 検索がsearchで通れば落とさない()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/api/v3/work_packages"] = (HttpStatusCode.OK, Wp);
        var r = await Run(pack, "openproject_search", """{"query":"FAX","status":"all"}""");
        Assert.IsFalse(r.IsError);
        Assert.AreEqual(1, fake.Calls.Count(c => c.StartsWith("/api/v3/work_packages")));
        Assert.Contains("""{"status":{"operator":"*","values":[]}}""", Uri.UnescapeDataString(fake.Calls[^1]));
    }

    [TestMethod]
    public async Task 詳細は本文と人が書いたコメントだけを返す()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/api/v3/work_packages/42/activities"] = (HttpStatusCode.OK, """
            {"total":2,"_embedded":{"elements":[
              {"id":1,"comment":{"raw":"再現しました"},"createdAt":"2026-09-02T00:00:00Z","_links":{"user":{"title":"田中"}}},
              {"id":2,"comment":{"raw":""},"createdAt":"2026-09-03T00:00:00Z","_links":{"user":{"title":"田中"}}}]}}
            """);
        fake.Routes["/api/v3/work_packages/42"] = (HttpStatusCode.OK, """
            {"id":42,"subject":"FAX の自動起票が失敗する","description":{"raw":"月末だけ落ちる"},
             "createdAt":"2026-09-01T00:00:00Z","updatedAt":"2026-09-05T00:00:00Z",
             "_links":{"status":{"title":"New"},"type":{"title":"Bug"},"priority":{"title":"High"},"project":{"title":"店舗"}}}
            """);
        var r = await Run(pack, "openproject_get", """{"id":42}""");
        Assert.Contains("#42 (New) FAX の自動起票が失敗する", r.Content);
        Assert.Contains("Bug / High, プロジェクト: 店舗", r.Content);
        Assert.Contains("月末だけ落ちる", r.Content);
        Assert.Contains("コメント (1 件):", r.Content); // 属性変更だけの履歴は数えない
        Assert.Contains("[田中] (2026-09-02) 再現しました", r.Content);
    }

    [TestMethod]
    public async Task 一覧にストーリーポイントとスプリントが出る()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/api/v3/projects/shop/work_packages"] = (HttpStatusCode.OK, Wp);
        var r = await Run(pack, "openproject_list", """{"project":"shop"}""");
        Assert.Contains("SP3", r.Content);
        Assert.Contains("Sprint 12", r.Content);
        Assert.Contains("進捗 40%", r.Content);
    }

    [TestMethod]
    public async Task スプリントで絞れてページ番号で送る()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/api/v3/projects/shop/work_packages"] = (HttpStatusCode.OK, Wp);
        await Run(pack, "openproject_list", """{"project":"shop","sprint":8,"page":2}""");
        var call = Uri.UnescapeDataString(fake.Calls[^1]);
        Assert.Contains("""{"sprint":{"operator":"=","values":["8"]}}""", call);
        // offset はページ番号(1 始まり)。件数のオフセットではない
        Assert.Contains("offset=2", call);
    }

    [TestMethod]
    public async Task スプリント一覧はAPIの返しと実際の割当を並べる()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/api/v3/projects/shop/sprints"] = (HttpStatusCode.OK, Sprints);
        fake.Routes["/api/v3/projects/shop/work_packages"] = (HttpStatusCode.OK, Closed);
        var r = await Run(pack, "openproject_sprints", """{"project":"shop"}""");

        Assert.Contains("- #1 Nissan 1 (2026-07-18 〜 -) active (定義元プロジェクト #4) ← 進行中", r.Content);
        Assert.Contains("- #2 Rebuilt 1", r.Content);
        // 一覧 API に出てこないスプリントが実際には使われている、が見えること
        Assert.Contains("Sprints 7: 2 件", r.Content);
        Assert.Contains("Sprints 6: 1 件", r.Content);
        Assert.Contains("スプリント未割当: 1 件", r.Content);
    }

    [TestMethod]
    public async Task ベロシティは一覧APIではなく実際の割当で束ねる()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/api/v3/projects/shop/sprints"] = (HttpStatusCode.OK, Sprints);
        fake.Routes["/api/v3/projects/shop/work_packages"] = (HttpStatusCode.OK, Closed);
        var r = await Run(pack, "openproject_velocity", """{"project":"shop"}""");
        Assert.IsFalse(r.IsError);

        // 一覧 API が返す Nissan 1 / Rebuilt 1 ではなく、割当先で束ねる
        Assert.Contains("- Sprints 7: 8 SP / 完了 2 件", r.Content);
        Assert.Contains("- Sprints 6: 0 SP / 完了 1 件(storyPoints 設定済み 0 件)", r.Content);
        Assert.Contains("- スプリント未割当: 2 SP / 完了 1 件", r.Content);
        Assert.DoesNotContain("Nissan 1", r.Content);
        // 未割当は最後
        Assert.IsLessThan(r.Content.IndexOf("スプリント未割当"), r.Content.IndexOf("Sprints 6"));
        // クローズ扱いだけを数える
        Assert.Contains("""{"status":{"operator":"c","values":[]}}""", Uri.UnescapeDataString(fake.Calls[^1]));
    }

    [TestMethod]
    public async Task storyPointsが全部未設定なら算出できないと言う()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/api/v3/projects/shop/work_packages"] = (HttpStatusCode.OK, """
            {"total":2,"_embedded":{"elements":[
              {"id":1,"subject":"a","_links":{"status":{"title":"終了"},"sprint":{"href":"/api/v3/sprints/7","title":"Sprints 7"}}},
              {"id":2,"subject":"b","_links":{"status":{"title":"終了"},"sprint":{"href":"/api/v3/sprints/7","title":"Sprints 7"}}}]}}
            """);
        var r = await Run(pack, "openproject_velocity", """{"project":"shop"}""");
        Assert.Contains("storyPoints が 1 件も設定されていません", r.Content);
        Assert.Contains("Story types", r.Content);
    }

    [TestMethod]
    public async Task 詳細にストーリーポイントが出る()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/api/v3/work_packages/42/activities"] = (HttpStatusCode.OK, """{"total":0,"_embedded":{"elements":[]}}""");
        fake.Routes["/api/v3/work_packages/42"] = (HttpStatusCode.OK, """
            {"id":42,"subject":"件名","storyPoints":8,
             "_links":{"status":{"title":"New"},"version":{"title":"Sprint 12"}}}
            """);
        var r = await Run(pack, "openproject_get", """{"id":42}""");
        // sprint リンクが無ければ version で代用する
        Assert.Contains("ストーリーポイント: 8, スプリント: Sprint 12", r.Content);
    }

    [TestMethod]
    public async Task 認証と権限の失敗は理由が分かる文言で返す()
    {
        var (pack, fake) = await Pack();
        fake.Routes["/api/v3/work_packages/9"] = (HttpStatusCode.Unauthorized, "{}");
        var r = await Run(pack, "openproject_get", """{"id":9}""");
        Assert.IsTrue(r.IsError);
        Assert.Contains("API キーが通りません", r.Content);

        fake.Routes["/api/v3/work_packages/8"] = (HttpStatusCode.Forbidden, "{}");
        Assert.Contains("権限", (await Run(pack, "openproject_get", """{"id":8}""")).Content);
    }
}
