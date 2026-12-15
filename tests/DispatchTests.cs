using Aizuchi.Core;
using Aizuchi.Slack;
using System.Threading.Tasks;

[TestClass]
public class DispatchTests
{
    private const string Bot = "UBOT";

    private static SlackEvent Ev(string type = "message", string? text = "hi", string? user = "U1",
        string? channelType = "channel", string? threadTs = null, string? subtype = null, string? botId = null,
        string? channel = "C1") =>
        new() { Type = type, Text = text, User = user, Channel = channel, ChannelType = channelType, Ts = "2.0", ThreadTs = threadTs, Subtype = subtype, BotId = botId };

    /// <summary>既定はスレッド追従あり。切ったときの違いを見たいテストだけ false を渡す</summary>
    private static Decision Decide(SlackEvent ev, bool threadFollowUp = true) => Dispatch.Decide(ev, Bot, threadFollowUp);

    [TestMethod]
    public void DMは常に返す() => Assert.AreEqual(Decision.Reply, Decide(Ev(channelType: "im")));

    [TestMethod]
    public void DMはchannel_typeが無くてもチャンネルIDで分かる()
    {
        // app_mention には channel_type が付かない。先に届いた側で判定が揺れないよう ID の頭文字も見る
        Assert.IsTrue(Dispatch.IsDm(Ev(type: "app_mention", text: "<@UBOT> hi", channelType: null, channel: "D1")));
        Assert.IsTrue(Dispatch.IsDm(Ev(channelType: "im")));
        Assert.IsFalse(Dispatch.IsDm(Ev()));
        // グループ DM とプライベートチャンネルは DM 扱いしない(スレッドで返す)
        Assert.IsFalse(Dispatch.IsDm(Ev(channelType: "mpim", channel: "G1")));
        // channel_type が無い DM でも、メンション無しで返す
        Assert.AreEqual(Decision.Reply, Decide(Ev(channelType: null, channel: "D1")));
    }

    [TestMethod]
    public void メンションされたら返す()
    {
        Assert.AreEqual(Decision.Reply, Decide(Ev(type: "app_mention", text: "<@UBOT> hi", channelType: null)));
        Assert.AreEqual(Decision.Reply, Decide(Ev(text: "<@UBOT> hi")));
    }

    [TestMethod]
    public void メンション無しのチャンネル発言は無視()
        => Assert.AreEqual(Decision.Ignore, Decide(Ev()));

    [TestMethod]
    public void スレッド内の返信は親を見て判定()
        => Assert.AreEqual(Decision.ReplyIfOwnThread, Decide(Ev(threadTs: "1.0")));

    [TestMethod]
    public void 親がボットを呼んだスレッドだけ続きに返す()
    {
        static SlackMessage M(string ts, string text) => new() { Ts = ts, Text = text };
        // @aizuchi で始まったスレッド。人同士の続きにも返す
        List<SlackMessage> own = [M("1.0", "<@UBOT> これ調べて"), M("1.5", "ありがとう")];
        Assert.IsTrue(Dispatch.StartedByMention(own, "1.0", Bot));
        // 人同士のスレッドに途中から呼ばれただけ。親にメンションが無いので追従しない
        List<SlackMessage> joined = [M("1.0", "FAX の件どうする?"), M("1.5", "<@UBOT> 調べて")];
        Assert.IsFalse(Dispatch.StartedByMention(joined, "1.0", Bot));
        // 親が取れなくても落ちない
        Assert.IsFalse(Dispatch.StartedByMention([], "1.0", Bot));
        // 並び順が崩れていても ts で親を引く
        Assert.IsTrue(Dispatch.StartedByMention([.. own.AsEnumerable().Reverse()], "1.0", Bot));
    }

    [TestMethod]
    public void 追従を切るとスレッドの続きは無視()
    {
        Assert.AreEqual(Decision.Ignore, Decide(Ev(threadTs: "1.0"), threadFollowUp: false));
        // 呼ばれれば追従が切れていても返す
        Assert.AreEqual(Decision.Reply, Decide(Ev(threadTs: "1.0", text: "<@UBOT> hi"), threadFollowUp: false));
        Assert.AreEqual(Decision.Reply, Decide(Ev(threadTs: "1.0", channelType: "im"), threadFollowUp: false));
    }

    [TestMethod]
    public void スレッド親自身はスレッド返信扱いしない()
        => Assert.AreEqual(Decision.Ignore, Decide(Ev(threadTs: "2.0")));

    [TestMethod]
    public void 自分と他ボットとサブタイプ付きは無視()
    {
        Assert.AreEqual(Decision.Ignore, Decide(Ev(user: Bot, channelType: "im")));
        Assert.AreEqual(Decision.Ignore, Decide(Ev(botId: "B1", channelType: "im")));
        Assert.AreEqual(Decision.Ignore, Decide(Ev(subtype: "message_changed", channelType: "im")));
        Assert.AreEqual(Decision.Ignore, Decide(Ev(text: "  ", channelType: "im")));
        Assert.AreEqual(Decision.Ignore, Decide(Ev(type: "reaction_added", channelType: "im")));
    }

    [TestMethod]
    public async Task 重複キーは一度しか通らない()
    {
        var keys = new RecentKeys(2);
        Assert.IsTrue(keys.Add("a"));
        Assert.IsFalse(keys.Add("a"));
        Assert.IsTrue(keys.Add("b"));
        Assert.IsTrue(keys.Add("c")); // a が追い出される
        Assert.IsTrue(keys.Add("a"));
    }
}