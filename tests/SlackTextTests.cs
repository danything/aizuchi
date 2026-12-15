using Aizuchi.Slack;
using System.Threading.Tasks;

[TestClass]
public class SlackTextTests
{
    [TestMethod]
    public void メンションを剥がしてエンティティを戻す()
    {
        Assert.AreEqual("a < b を教えて", SlackText.StripMention("<@U123> a &lt; b を教えて", "U123"));
        Assert.AreEqual("こんにちは", SlackText.StripMention("こんにちは <@U123|bot>", "U123"));
        Assert.AreEqual("<@U999> へ", SlackText.StripMention("<@U999> へ <@U123>", "U123"));
    }

    [TestMethod]
    public void メンション判定()
    {
        Assert.IsTrue(SlackText.MentionsBot("hey <@U123>", "U123"));
        Assert.IsTrue(SlackText.MentionsBot("<@U123|claude> hi", "U123"));
        Assert.IsFalse(SlackText.MentionsBot("<@U1234>", "U123"));
        Assert.IsFalse(SlackText.MentionsBot(null, "U123"));
    }

    [TestMethod]
    public void 分割は改行位置で行われ短ければそのまま()
    {
        Assert.AreSequenceEqual(["short"], SlackText.Split("short", 10));
        var parts = SlackText.Split("aaaa\nbbbb\ncccc", 10);
        Assert.AreSequenceEqual(["aaaa\nbbbb", "cccc"], parts);
    }

    [TestMethod]
    public void 既定の分割幅はバイト数で収まり中身を落とさない()
    {
        // chat.update の上限は 4,000 バイト(文字数ではない)。日本語 1,334 文字で msg_too_long
        var japanese = string.Concat(Enumerable.Repeat("あ", 10_000));
        var parts = SlackText.Split(japanese);
        Assert.IsGreaterThan(1, parts.Count);
        Assert.IsTrue(parts.All(p => System.Text.Encoding.UTF8.GetByteCount(p) <= SlackText.DefaultMaxBytes));
        Assert.AreEqual(japanese, string.Concat(parts));

        var ascii = new string('x', 20_000);
        Assert.IsTrue(SlackText.Split(ascii).All(p => System.Text.Encoding.UTF8.GetByteCount(p) <= SlackText.DefaultMaxBytes));
        Assert.AreEqual(ascii, string.Concat(SlackText.Split(ascii)));
    }

    [TestMethod]
    public void 絵文字のサロゲートペアを割らない()
    {
        var parts = SlackText.Split(string.Concat(Enumerable.Repeat("🙂", 2_000)), 100);
        Assert.IsTrue(parts.All(p => !p.Any(char.IsLowSurrogate) || p.Length % 2 == 0));
        Assert.AreEqual(string.Concat(Enumerable.Repeat("🙂", 2_000)), string.Concat(parts));
    }

    [TestMethod]
    public async Task 改行が無ければ固定長で切る()
    {
        var parts = SlackText.Split(new string('x', 25), 10);
        Assert.AreEqual(3, parts.Count);
        Assert.IsTrue(parts.All(p => p.Length <= 10));
        Assert.AreEqual(25, parts.Sum(p => p.Length));
    }
}