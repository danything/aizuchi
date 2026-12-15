using System.Text.Json;
using Aizuchi.Claude;
using System.Threading.Tasks;

[TestClass]
public class ClaudeTests
{
    [TestMethod]
    public void SSEは空行でイベントが閉じ_コメントとevent行は無視()
    {
        var p = new SseParser();
        Assert.IsNull(p.Feed("event: content_block_delta"));
        Assert.IsNull(p.Feed(": keep-alive"));
        Assert.IsNull(p.Feed("""data: {"a":1}"""));
        Assert.AreEqual("""{"a":1}""", p.Feed(""));
        Assert.IsNull(p.Feed("")); // 連続空行は何も返さない
    }

    [TestMethod]
    public void 複数dataは改行で結合される()
    {
        var p = new SseParser();
        p.Feed("data: 1");
        p.Feed("data:2");
        Assert.AreEqual("1\n2", p.Feed(""));
    }

    [TestMethod]
    public void ストリームイベントを読める()
    {
        var delta = JsonSerializer.Deserialize(
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"こん"}}""",
            ClaudeJson.Default.StreamEvent)!;
        Assert.AreEqual("text_delta", delta.Delta!.Type);
        Assert.AreEqual("こん", delta.Delta.Text);

        var stop = JsonSerializer.Deserialize(
            """{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":42}}""",
            ClaudeJson.Default.StreamEvent)!;
        Assert.AreEqual("end_turn", stop.Delta!.StopReason);
        Assert.AreEqual(42, stop.Usage!.OutputTokens);

        var start = JsonSerializer.Deserialize(
            """{"type":"message_start","message":{"id":"m1","model":"claude-opus-5","usage":{"input_tokens":10,"cache_read_input_tokens":0}}}""",
            ClaudeJson.Default.StreamEvent)!;
        Assert.AreEqual("claude-opus-5", start.Message!.Model);
        Assert.AreEqual(10, start.Message.Usage!.InputTokens);
    }

    [TestMethod]
    public void リクエスト本文は必要な項目だけsnake_caseで出る()
    {
        var req = new MessagesRequest
        {
            Model = "claude-opus-5", MaxTokens = 16000, System = "sys",
            Messages = [MessageParam.Text("user", "hi")],
            Tools = [new ToolParam { Name = "t", Description = "d", InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement }],
            OutputConfig = new() { Effort = "high" },
            Fallbacks = "default",
        };
        var json = JsonSerializer.Serialize(req, ClaudeJson.Default.MessagesRequest);
        Assert.AreEqual(
            """{"model":"claude-opus-5","max_tokens":16000,"stream":true,"system":"sys","messages":[{"role":"user","content":[{"type":"text","text":"hi"}]}],"tools":[{"name":"t","description":"d","input_schema":{"type":"object"}}],"output_config":{"effort":"high"},"fallbacks":"default"}""", json);

        var minimal = JsonSerializer.Serialize(
            new MessagesRequest { Model = "m", MaxTokens = 1, Messages = [] }, ClaudeJson.Default.MessagesRequest);
        Assert.DoesNotContain("output_config", minimal);
        Assert.DoesNotContain("fallbacks", minimal);
        Assert.DoesNotContain("tools", minimal);
        Assert.DoesNotContain("thinking", minimal);
    }

    [TestMethod]
    public void ツール呼び出しのブロックを組み立てて次の要求に返せる形にする()
    {
        var b = new BlockBuilder();
        b.Start(0, new StreamContentBlock { Type = "thinking", Thinking = "" });
        b.Delta(0, new StreamDelta { Type = "signature_delta", Signature = "sig==" });
        b.Start(1, new StreamContentBlock { Type = "text", Text = "" });
        b.Delta(1, new StreamDelta { Type = "text_delta", Text = "覚え" });
        b.Delta(1, new StreamDelta { Type = "text_delta", Text = "ます" });
        b.Start(2, new StreamContentBlock { Type = "tool_use", Id = "toolu_1", Name = "memory_append" });
        b.Delta(2, new StreamDelta { Type = "input_json_delta", PartialJson = """{"scope":"sha""" });
        b.Delta(2, new StreamDelta { Type = "input_json_delta", PartialJson = """red","text":"x"}""" });
        var blocks = b.Finish();

        Assert.AreEqual(3, blocks.Count);
        Assert.AreEqual("thinking", blocks[0].Type);
        Assert.AreEqual("text", blocks[1].Type);
        Assert.AreEqual("覚えます", blocks[1].Raw.GetProperty("text").GetString());
        Assert.AreEqual("memory_append", blocks[2].Name);
        Assert.AreEqual("shared", blocks[2].Input!.Value.GetProperty("scope").GetString());

        // 返すときの形: thinking は署名付き、tool_use は input がオブジェクト
        var json = JsonSerializer.Serialize(
            new MessageParam { Role = "assistant", Content = [.. blocks.Select(x => x.Raw)] },
            ClaudeJson.Default.MessagesRequest.Options.GetTypeInfo(typeof(MessageParam)));
        Assert.Contains("""{"type":"thinking","thinking":"","signature":"sig=="}""", json);
        Assert.Contains("""{"type":"tool_use","id":"toolu_1","name":"memory_append","input":{"scope":"shared","text":"x"}}""", json);
        Assert.DoesNotContain("is_error", json);

        var result = JsonSerializer.Serialize(
            new ContentBlockParam { Type = "tool_result", ToolUseId = "toolu_1", Content = "ok", IsError = true },
            ClaudeJson.Default.ContentBlockParam);
        Assert.AreEqual("""{"type":"tool_result","tool_use_id":"toolu_1","content":"ok","is_error":true}""", result);
    }

    [TestMethod]
    public void サーバーツールのブロックは解釈せずそのまま返す()
    {
        // web_search は Anthropic 側で実行される。server_tool_use と結果を落とすと会話が壊れるので素通しする
        var resultBlock = """{"type":"web_search_tool_result","tool_use_id":"srvtoolu_1","content":[{"type":"web_search_result","url":"https://example.com","title":"例"}]}""";
        var b = new BlockBuilder();
        b.Start(0, new StreamContentBlock { Type = "server_tool_use", Id = "srvtoolu_1", Name = "web_search" });
        b.Delta(0, new StreamDelta { Type = "input_json_delta", PartialJson = """{"query":"slack chat.update"}""" });
        b.Start(1, new StreamContentBlock { Type = "web_search_tool_result" }, JsonDocument.Parse(resultBlock).RootElement);
        var blocks = b.Finish();

        Assert.AreEqual(2, blocks.Count);
        // server_tool_use は自前の道具ではないので実行対象にならない
        Assert.AreEqual(0, blocks.Count(x => x.Type == "tool_use"));

        var json = JsonSerializer.Serialize(
            new MessageParam { Role = "assistant", Content = [.. blocks.Select(x => x.Raw)] },
            ClaudeJson.Default.MessagesRequest.Options.GetTypeInfo(typeof(MessageParam)));
        Assert.Contains("""{"type":"server_tool_use","id":"srvtoolu_1","name":"web_search","input":{"query":"slack chat.update"}}""", json);
        Assert.Contains("web_search_tool_result", json);
        Assert.Contains("https://example.com", json);
    }

    [TestMethod]
    public void 素通しできないブロックは落とす()
    {
        // 生 JSON を取れなかった未知のブロックは、組み立て直せないので返さない(壊れた形で送らない)
        var b = new BlockBuilder();
        b.Start(0, new StreamContentBlock { Type = "何かの新しいブロック" });
        Assert.AreEqual(0, b.Finish().Count);
    }

    [TestMethod]
    public void web_searchはtypeとnameとmax_usesだけで宣言する()
    {
        var req = new MessagesRequest
        {
            Model = "claude-opus-5", MaxTokens = 16000, Messages = [],
            Tools = [new ToolParam { Type = "web_search_20260209", Name = "web_search", MaxUses = 8 }],
        };
        var json = JsonSerializer.Serialize(req, ClaudeJson.Default.MessagesRequest);
        Assert.Contains("""{"name":"web_search","type":"web_search_20260209","max_uses":8}""", json);
        Assert.DoesNotContain("input_schema", json);
        Assert.DoesNotContain("description", json);
    }

    [TestMethod]
    public async Task tool_useのストリームイベントを読める()
    {
        var start = JsonSerializer.Deserialize(
            """{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_1","name":"memory_append","input":{}}}""",
            ClaudeJson.Default.StreamEvent)!;
        Assert.AreEqual("memory_append", start.ContentBlock!.Name);
        var delta = JsonSerializer.Deserialize(
            """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"a\":"}}""",
            ClaudeJson.Default.StreamEvent)!;
        Assert.AreEqual("{\"a\":", delta.Delta!.PartialJson);
        var stop = JsonSerializer.Deserialize(
            """{"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":5}}""",
            ClaudeJson.Default.StreamEvent)!;
        Assert.AreEqual("tool_use", stop.Delta!.StopReason);
    }
}
