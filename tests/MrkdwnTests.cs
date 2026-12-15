using Aizuchi.Slack;
using System.Threading.Tasks;

[TestClass]
public class MrkdwnTests
{
    [TestMethod]
    public void 太字は二重アスタリスクから一重に()
    {
        Assert.AreEqual("これは *重要* です", Mrkdwn.FromMarkdown("これは **重要** です"));
        Assert.AreEqual("*a* と *b*", Mrkdwn.FromMarkdown("__a__ と **b**"));
    }

    [TestMethod]
    public void 斜体はアンダースコアに()
    {
        Assert.AreEqual("_強調_ する", Mrkdwn.FromMarkdown("*強調* する"));
    }

    [TestMethod]
    public void 太字と斜体が混ざっても壊れない()
    {
        Assert.AreEqual("*太字* と _斜体_", Mrkdwn.FromMarkdown("**太字** と *斜体*"));
    }

    [TestMethod]
    public void 見出しは太字に()
    {
        Assert.AreEqual("*概要*\n本文", Mrkdwn.FromMarkdown("## 概要\n本文"));
    }

    [TestMethod]
    public void 箸条書きは中黒に_番号付きはそのまま()
    {
        Assert.AreEqual("• one\n• two\n  • nested\n1. three", Mrkdwn.FromMarkdown("- one\n* two\n  - nested\n1. three"));
    }

    [TestMethod]
    public void リンクはSlack形式に()
    {
        Assert.AreEqual("<https://example.com/a?b=1&amp;c=2|例>", Mrkdwn.FromMarkdown("[例](https://example.com/a?b=1&c=2)"));
    }

    [TestMethod]
    public void 本文のアンパサンドと角括弧はエスケープ()
    {
        Assert.AreEqual("a &lt; b &amp;&amp; c &gt; d", Mrkdwn.FromMarkdown("a < b && c > d"));
    }

    [TestMethod]
    public void コードブロックは言語名を落として中身をエスケープし装飾しない()
    {
        var md = "前\n```csharp\nvar x = a<b> && **c**;\n```\n後";
        Assert.AreEqual("前\n```\nvar x = a&lt;b&gt; &amp;&amp; **c**;\n```\n後", Mrkdwn.FromMarkdown(md));
    }

    [TestMethod]
    public void インラインコードは装飾しない()
    {
        Assert.AreEqual("`**raw**` と *b*", Mrkdwn.FromMarkdown("`**raw**` と **b**"));
    }

    [TestMethod]
    public void 表は等幅ブロックに変換され区切り行は消える()
    {
        var md = "| 名前 | 値 |\n|---|---|\n| a | 1 |\n| bb | 22 |";
        var expected = "```\n名前  値\na     1\nbb    22\n```";
        Assert.AreEqual(expected, Mrkdwn.FromMarkdown(md));
    }

    [TestMethod]
    public void 引用と取り消し線と水平線()
    {
        Assert.AreEqual("> 引用\n~消す~\n──────────", Mrkdwn.FromMarkdown("> 引用\n~~消す~~\n---"));
    }

    [TestMethod]
    public async Task 数式の乗算は斜体にならない()
    {
        Assert.AreEqual("2 * 3 * 4", Mrkdwn.FromMarkdown("2 * 3 * 4"));
    }
}