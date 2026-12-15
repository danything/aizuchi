using Aizuchi.Claude;
using Aizuchi.Core;
using Aizuchi.Slack;
using System.Threading.Tasks;

[TestClass]
public class OptionsTests
{
    private static Func<string, string?> Env(params (string, string)[] pairs) =>
        name => pairs.FirstOrDefault(p => p.Item1 == name).Item2;

    [TestMethod]
    public void 必須が欠けると名前を挙げて失敗()
    {
        var ex = Assert.Throws<ConfigException>(() => SlackOptions.FromEnvironment(Env(("SLACK_BOT_TOKEN", "xoxb"))));
        Assert.Contains("SLACK_APP_TOKEN", ex.Message);
        Assert.Contains("ANTHROPIC_API_KEY", Assert.Throws<ConfigException>(() => ClaudeOptions.FromEnvironment(Env())).Message);
    }

    [TestMethod]
    public void スレッド追従は既定で入っていてoffで切れる()
    {
        var tokens = new[] { ("SLACK_BOT_TOKEN", "xoxb"), ("SLACK_APP_TOKEN", "xapp") };
        Assert.IsTrue(SlackOptions.FromEnvironment(Env(tokens)).ThreadFollowUp);
        Assert.IsFalse(SlackOptions.FromEnvironment(Env([.. tokens, ("SLACK_THREAD_FOLLOWUP", "off")])).ThreadFollowUp);
        Assert.IsTrue(SlackOptions.FromEnvironment(Env([.. tokens, ("SLACK_THREAD_FOLLOWUP", "on")])).ThreadFollowUp);
    }

    [TestMethod]
    public void Claudeの既定値()
    {
        var c = ClaudeOptions.FromEnvironment(Env(("ANTHROPIC_API_KEY", "k")));
        Assert.AreEqual("claude-opus-5", c.Model);
        Assert.AreEqual(16_000, c.MaxTokens);
        Assert.IsNull(c.Effort);
        Assert.IsTrue(c.Fallbacks);
        Assert.AreEqual(0, c.WebSearchMaxUses); // Web 検索は既定で無効
        Assert.AreEqual("https://api.anthropic.com", c.BaseUrl);
    }

    [TestMethod]
    public void Claudeの上書き()
    {
        var c = ClaudeOptions.FromEnvironment(Env(("ANTHROPIC_API_KEY", "k"),
            ("CLAUDE_MODEL", "claude-sonnet-5"), ("CLAUDE_EFFORT", "low"), ("CLAUDE_FALLBACKS", "off"),
            ("CLAUDE_MAX_TOKENS", "4096"), ("CLAUDE_WEB_SEARCH_MAX_USES", "8")));
        Assert.AreEqual("claude-sonnet-5", c.Model);
        Assert.AreEqual("low", c.Effort);
        Assert.IsFalse(c.Fallbacks);
        Assert.AreEqual(4096, c.MaxTokens);
        Assert.AreEqual(8, c.WebSearchMaxUses);
    }

    [TestMethod]
    public void Botの既定値と追加プロンプト()
    {
        var b = BotOptions.FromEnvironment(Env());
        Assert.AreEqual(BotOptions.DefaultSystemPrompt, b.SystemPrompt);
        Assert.AreEqual(50, b.MaxHistory);
        Assert.AreEqual(TimeSpan.FromMilliseconds(1500), b.UpdateInterval);
        Assert.AreEqual("data/memory", b.MemoryDir);
        Assert.AreEqual(8000, b.MemoryMaxChars);
        Assert.AreEqual(20, b.ChannelContext);
        Assert.IsNull(BotOptions.FromEnvironment(Env(("BOT_MEMORY_DIR", "off"), ("BOT_CHANNEL_CONTEXT", "0"))).MemoryDir);
        Assert.AreEqual(0, BotOptions.FromEnvironment(Env(("BOT_CHANNEL_CONTEXT", "0"))).ChannelContext);

        var custom = BotOptions.FromEnvironment(Env(("BOT_SYSTEM_PROMPT", "常に関西弁で。"), ("BOT_MAX_HISTORY", "10"), ("BOT_UPDATE_INTERVAL_MS", "500")));
        Assert.EndsWith("\n\n常に関西弁で。", custom.SystemPrompt);
        Assert.AreEqual(10, custom.MaxHistory);
        Assert.AreEqual(TimeSpan.FromMilliseconds(500), custom.UpdateInterval);
    }

    [TestMethod]
    public async Task 数値が壊れていたら失敗()
    {
        var ex = Assert.Throws<ConfigException>(() => BotOptions.FromEnvironment(Env(("BOT_MAX_HISTORY", "たくさん"))));
        Assert.Contains("BOT_MAX_HISTORY", ex.Message);
    }
}