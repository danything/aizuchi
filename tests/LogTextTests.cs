using Aizuchi.Core;

[TestClass]
public class LogTextTests
{
    [TestMethod]
    [DataRow("anarlog", "anarlog")]
    [DataRow("処理済み abc-123", "処理済み abc-123")]
    [DataRow("a\r\nINFO 偽の行", "a??INFO 偽の行")]
    [DataRow("a\tb\0c\u001bd", "a?b?c?d")]
    [DataRow("a\u2028b\u2029c\u0085d", "a?b?c?d")]
    public void 制御文字と行の区切りを置き換える(string text, string expected) =>
        Assert.AreEqual(expected, LogText.Clean(text));

    [TestMethod]
    public async Task null_は空にする() =>
        Assert.AreEqual("", LogText.Clean(null));
}
