using System.Text;
using Aizuchi.Anarlog;
using Aizuchi.Core;

[TestClass]
public class AnarlogTests
{
    public TestContext TestContext { get; set; } = null!;

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private const string Secret = "whsec_test";
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly AnarlogOptions Opt = new("C1", "unused", "https://azc.example.com/webhooks/anarlog");

    private static AnarlogStore TempStore() =>
        new(Path.Combine(Path.GetTempPath(), "aizuchi-tests", Guid.NewGuid().ToString("N")));

    /// <summary>鍵を 1 本登録した状態の受け口</summary>
    private static AnarlogWebhook Hook(AnarlogStore? store = null)
    {
        store ??= TempStore();
        if (store.All().Count == 0) store.Add(Secret, "U1");
        return new AnarlogWebhook(store, Opt, new FixedClock(Now));
    }

    private static WebhookRequest Signed(string body, string? signature = null, long? timestamp = null)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-anarlog-signature"] = signature ?? Signature.Compute(Secret, bytes),
            ["x-anarlog-timestamp"] = (timestamp ?? Now.ToUnixTimeSeconds()).ToString(),
        };
        return new WebhookRequest(h => headers.GetValueOrDefault(h), bytes);
    }

    private Task<WebhookOutcome> Run(WebhookRequest req, AnarlogWebhook? hook = null) =>
        (hook ?? Hook()).HandleAsync(req, TestContext.CancellationToken);

    private const string Enhanced = """
        {"id":"evt_1","event":"note.enhanced","created_at":"2026-07-28T09:00:00.000Z","data":{
          "meeting":{"id":"m1","title":"週次定例","started_at":"2026-07-28T08:00:00Z",
            "note":{"title":"","markdown":"手書きメモ"},
            "summaries":[{"title":"Summary","markdown":"## 決まったこと\n- FAX を廃止"}],
            "action_items":[
              {"text":"移行手順を書く","status":"open","completed_at":null},
              {"text":"済んだやつ","status":"done","completed_at":"2026-07-28T09:00:00Z"}]},
          "transcript_text":"..."}}
        """;

    [TestMethod]
    public void 署名はAnarlog自身のテストベクタと一致する()
    {
        // anarlog の plugins/local-api/src/dispatch.rs の signature_matches_reference_hmac と同じ値
        Assert.AreEqual("sha256=51426af50a41dd7ff2cd3f116594734766d4018d15d6fb07169aee5d2959adf5", Signature.Compute("whsec_test", Encoding.UTF8.GetBytes("""{"a":1}""")));
    }

    [TestMethod]
    public async Task 署名が無い_違う_鍵が違うは全部401()
    {
        Assert.IsExactInstanceOfType<WebhookOutcome.Reject>(await Run(Signed(Enhanced, signature: "")));
        Assert.IsExactInstanceOfType<WebhookOutcome.Reject>(await Run(Signed(Enhanced, signature: "sha256=00")));
        var wrongKey = Signature.Compute("whsec_other", Encoding.UTF8.GetBytes(Enhanced));
        var r = (WebhookOutcome.Reject)await Run(Signed(Enhanced, signature: wrongKey));
        Assert.AreEqual(401, r.Status);
        // 本文を 1 バイトでも変えれば通らない
        Assert.IsExactInstanceOfType<WebhookOutcome.Reject>(await Run(new WebhookRequest(
            Signed(Enhanced).Header, Encoding.UTF8.GetBytes(Enhanced + " "))));
    }

    [TestMethod]
    public async Task 古いタイムスタンプは署名が正しくても捨てる()
    {
        var stale = Now.AddMinutes(-6).ToUnixTimeSeconds();
        var r = (WebhookOutcome.Reject)await Run(Signed(Enhanced, timestamp: stale));
        Assert.AreEqual(401, r.Status);
        Assert.Contains("タイムスタンプ", r.Reason);
        // 5 分以内なら通る。未来も同じ幅まで許す(時計のずれ)
        Assert.IsExactInstanceOfType<WebhookOutcome.Post>(await Run(Signed(Enhanced, timestamp: Now.AddMinutes(-4).ToUnixTimeSeconds())));
        Assert.IsExactInstanceOfType<WebhookOutcome.Post>(await Run(Signed(Enhanced, timestamp: Now.AddMinutes(4).ToUnixTimeSeconds())));
    }

    [TestMethod]
    public async Task note_enhancedはタイトルと先頭の要約とアクションアイテムを投稿する()
    {
        var p = (WebhookOutcome.Post)await Run(Signed(Enhanced));
        Assert.AreEqual("C1", p.Channel);
        Assert.StartsWith("**週次定例**\n\n## 決まったこと\n- FAX を廃止", p.Markdown);
        Assert.Contains("**アクションアイテム**\n- 移行手順を書く", p.Markdown);
        Assert.DoesNotContain("済んだやつ", p.Markdown);        // 完了済みは出さない
        Assert.DoesNotContain("手書きメモ", p.Markdown);        // 要約があればメモは使わない
        Assert.EndsWith("_Anarlog の会議メモ · 2026-07-28_", p.Markdown);
    }

    [TestMethod]
    public async Task 要約が会議名の見出しで始まってもタイトルは一度だけ()
    {
        // Anarlog の AI 要約は「# 会議名」で始まることがある。そのまま足すとタイトルが二度出る
        var headed = Enhanced.Replace("""{"title":"Summary","markdown":"## 決まったこと\n- FAX を廃止"}""",
                                      """{"title":"Summary","markdown":"# 週次定例\n\n## 決まったこと\n- FAX を廃止"}""");
        var p = (WebhookOutcome.Post)await Run(Signed(headed));
        Assert.StartsWith("**週次定例**\n\n## 決まったこと\n- FAX を廃止", p.Markdown);

        // 太字で書かれていても、見出しの飾りや空白の違いも同じタイトルとみなす
        var bold = Enhanced.Replace("""markdown":"## 決まったこと""", """markdown":"**週 次 定例**\n\n## 決まったこと""")
                           .Replace("evt_1", "evt_b");
        Assert.StartsWith("**週次定例**\n\n## 決まったこと", ((WebhookOutcome.Post)await Run(Signed(bold))).Markdown);

        // 「会議名 ⏎ ====」形式でも下線ごと落とす
        var setext = Enhanced.Replace("""markdown":"## 決まったこと""", """markdown":"週次定例\n====\n\n## 決まったこと""")
                             .Replace("evt_1", "evt_s");
        Assert.StartsWith("**週次定例**\n\n## 決まったこと", ((WebhookOutcome.Post)await Run(Signed(setext))).Markdown);

        // CRLF で書かれていても空行が増えない
        var crlf = Enhanced.Replace("""markdown":"## 決まったこと""", """markdown":"# 週次定例\r\n\r\n## 決まったこと""")
                           .Replace("evt_1", "evt_c");
        Assert.StartsWith("**週次定例**\n\n## 決まったこと", ((WebhookOutcome.Post)await Run(Signed(crlf))).Markdown);

        // 違う見出しで始まる要約はそのまま残す
        var other = Enhanced.Replace("## 決まったこと", "# 別の見出し").Replace("evt_1", "evt_o");
        Assert.StartsWith("**週次定例**\n\n# 別の見出し", ((WebhookOutcome.Post)await Run(Signed(other))).Markdown);
    }

    [TestMethod]
    public async Task 会議名しか無い要約は中身が無いものとして扱う()
    {
        // 見出しを落とすと何も残らない要約は、手書きメモに落ちる
        var titleOnly = Enhanced.Replace("""markdown":"## 決まったこと\n- FAX を廃止""", """markdown":"# 週次定例""");
        Assert.StartsWith("**週次定例**\n\n手書きメモ", ((WebhookOutcome.Post)await Run(Signed(titleOnly))).Markdown);

        // メモも無ければ投稿しない
        var nothing = titleOnly.Replace("""{"title":"","markdown":"手書きメモ"}""", "null").Replace("evt_1", "evt_n");
        Assert.IsExactInstanceOfType<WebhookOutcome.Ignore>(await Run(Signed(nothing)));
    }

    [TestMethod]
    public async Task 要約が無ければメモ_それも無ければ投稿しない()
    {
        var noteOnly = Enhanced.Replace("""[{"title":"Summary","markdown":"## 決まったこと\n- FAX を廃止"}]""", "[]");
        var p = (WebhookOutcome.Post)await Run(Signed(noteOnly));
        Assert.Contains("手書きメモ", p.Markdown);

        var empty = noteOnly.Replace("""{"title":"","markdown":"手書きメモ"}""", "null");
        Assert.IsExactInstanceOfType<WebhookOutcome.Ignore>(await Run(Signed(empty)));
    }

    [TestMethod]
    public async Task 再送は一度しか投稿しない()
    {
        var hook = Hook();
        Assert.IsExactInstanceOfType<WebhookOutcome.Post>(await Run(Signed(Enhanced), hook));
        var again = await Run(Signed(Enhanced), hook);
        Assert.IsExactInstanceOfType<WebhookOutcome.Ignore>(again);
        Assert.Contains("evt_1", ((WebhookOutcome.Ignore)again).Reason);
    }

    [TestMethod]
    public async Task テスト配信は投稿し_録音終了と未知のイベントは黙って200()
    {
        var test = """{"id":"evt_t","event":"webhook.test","created_at":"x","data":{"message":"This is a test delivery from Anarlog."}}""";
        Assert.Contains("テスト配信", ((WebhookOutcome.Post)await Run(Signed(test))).Markdown);

        var completed = Enhanced.Replace("note.enhanced", "meeting.completed").Replace("evt_1", "evt_2");
        Assert.IsExactInstanceOfType<WebhookOutcome.Ignore>(await Run(Signed(completed)));

        var unknown = Enhanced.Replace("note.enhanced", "something.new").Replace("evt_1", "evt_3");
        Assert.IsExactInstanceOfType<WebhookOutcome.Ignore>(await Run(Signed(unknown)));
    }

    [TestMethod]
    public async Task 壊れた本文は400_署名が合っていても()
    {
        var r = (WebhookOutcome.Reject)await Run(Signed("{not json"));
        Assert.AreEqual(400, r.Status);
        var noId = (WebhookOutcome.Reject)await Run(Signed("""{"event":"note.enhanced"}"""));
        Assert.AreEqual(400, noId.Status);
    }

    [TestMethod]
    public void 設定はチャンネルだけで有効になり_鍵は環境変数に持たない()
    {
        static Func<string, string?> Env(params (string, string)[] pairs) => name => pairs.FirstOrDefault(p => p.Item1 == name).Item2;
        Assert.IsNull(AnarlogOptions.FromEnvironment(Env()));
        var o = AnarlogOptions.FromEnvironment(Env(("ANARLOG_SLACK_CHANNEL", "C1")))!;
        Assert.AreEqual("C1", o.Channel);
        Assert.AreEqual("data/anarlog", o.StoreDir);
        Assert.IsNull(o.PublicUrl);
    }

    [TestMethod]
    public async Task 登録が無ければ401_複数の鍵はどれかが合えば通る()
    {
        var empty = new AnarlogWebhook(TempStore(), Opt, new FixedClock(Now));
        var r = (WebhookOutcome.Reject)await Run(Signed(Enhanced), empty);
        Assert.AreEqual(401, r.Status);
        Assert.Contains("登録された署名鍵がありません", r.Reason);

        // 別デバイスの鍵で署名された配信も、その鍵が登録されていれば通る
        var store = TempStore();
        store.Add("whsec_deviceA", "U1");
        store.Add("whsec_deviceB", "U2");
        var hook = new AnarlogWebhook(store, Opt, new FixedClock(Now));
        var body = Encoding.UTF8.GetBytes(Enhanced);
        var byB = new WebhookRequest(Signed(Enhanced, signature: Signature.Compute("whsec_deviceB", body)).Header, body);
        Assert.IsExactInstanceOfType<WebhookOutcome.Post>(await Run(byB, hook));
    }

    [TestMethod]
    public void 鍵の置き場は再起動しても残り_自分の登録しか消せない()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aizuchi-tests", Guid.NewGuid().ToString("N"));
        var a = new AnarlogStore(dir);
        var reg = a.Add("whsec_persist00", "U1");
        Assert.AreEqual(6, reg.Id.Length);

        var b = new AnarlogStore(dir);                      // 別インスタンス = 再起動後
        Assert.HasCount(1, b.All());
        Assert.AreEqual("whsec_persist00", b.All()[0].Secret);
        Assert.IsFalse(b.Remove(reg.Id, "U2"));   // 他人は消せない
        Assert.IsTrue(b.Remove(reg.Id, "U1"));
        Assert.IsEmpty(new AnarlogStore(dir).All());
    }

    // ---- Slack の手動コマンド ----

    private Task<string?> Cmd(AnarlogCommand cmd, string text, string? user = "U1", bool dm = true) =>
        cmd.TryHandleAsync(new IncomingMessage("c", "C1", text, null!, user, dm), TestContext.CancellationToken);

    [TestMethod]
    public async Task 鍵の登録はDMでしか受け付けず_登録すると受け口が通るようになる()
    {
        var store = TempStore();
        var cmd = new AnarlogCommand(store, Opt);

        Assert.IsNull(await Cmd(cmd, "こんにちは"));                       // 関係ない発言は素通し
        var inChannel = await Cmd(cmd, "anarlog add whsec_0123456789abcdef", dm: false);
        Assert.Contains("DM で", inChannel!);
        Assert.IsEmpty(store.All());                          // チャンネルでは保存しない

        Assert.Contains("形が違います", (await Cmd(cmd, "anarlog add whsec_"))!);
        var ok = (await Cmd(cmd, "anarlog add whsec_0123456789abcdef"))!;
        Assert.Contains("登録しました", ok);
        Assert.Contains("<#C1>", ok);
        Assert.DoesNotContain("0123456789abcdef", ok);                    // 鍵は返信に出さない
        Assert.AreEqual("U1", store.All()[0].SlackUser);

        // その鍵で署名された配信が通る
        var body = Encoding.UTF8.GetBytes(Enhanced);
        var req = new WebhookRequest(Signed(Enhanced, signature: Signature.Compute("whsec_0123456789abcdef", body)).Header, body);
        Assert.IsExactInstanceOfType<WebhookOutcome.Post>(await Run(req, new AnarlogWebhook(store, Opt, new FixedClock(Now))));
    }

    [TestMethod]
    public async Task 一覧と削除は自分の分だけ_案内にはURLが入る()
    {
        var store = TempStore();
        var mine = store.Add("whsec_aaaaaaaaaa", "U1");
        store.Add("whsec_bbbbbbbbbb", "U2");
        var cmd = new AnarlogCommand(store, Opt);

        var list = (await Cmd(cmd, "anarlog"))!;
        Assert.Contains("1 件", list);
        Assert.Contains(mine.Id, list);
        Assert.Contains("https://azc.example.com/webhooks/anarlog", list);
        Assert.DoesNotContain("whsec_aaaaaaaaaa", list);

        Assert.Contains("ありません", (await Cmd(cmd, $"anarlog remove {mine.Id}", user: "U2"))!);
        Assert.Contains("消しました", (await Cmd(cmd, $"anarlog remove {mine.Id}"))!);
        Assert.HasCount(1, store.All());
    }
}
