using LMP.Tests.Framework;
using LMP.UI.Features.Shared;

namespace LMP.Tests.Unit;

public static class TrackCopyTests
{
    [TestMethod(TestCategory.Unit, "Track copy formats and orders selected metadata", Group = TestGroups.System)]
    public static Task TestMetadataAsync()
    {
        var first = new TrackInfo { Title = "First", Author = "Singer" };
        var second = new TrackInfo { Title = "  Next\r\nmix  " };
        var third = new TrackInfo { Author = "Other artist" };
        var blank = new TrackInfo { Title = " ", Author = "\t" };

        TestAssert.Equal("First", TrackCopyText.Format([first], TrackCopyField.Title, out int count));
        TestAssert.Equal(1, count);
        TestAssert.Equal("Singer", TrackCopyText.Format([first], TrackCopyField.Author, out count));
        TestAssert.Equal(1, count);
        TestAssert.Equal($"Next mix{Environment.NewLine}Singer — First{Environment.NewLine}Other artist",
            TrackCopyText.Format([blank, second, first, blank, third], TrackCopyField.FullTitle, out count));
        TestAssert.Equal(3, count);
        TestAssert.Equal(string.Empty, TrackCopyText.Format([blank], TrackCopyField.FullTitle, out count));
        TestAssert.Equal(0, count);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Track copy preserves URLs and omits invalid fallback IDs", Group = TestGroups.System)]
    public static Task TestLinksAsync()
    {
        const string url = "https://music.youtube.com/watch?v=dQw4w9WgXcQ&list=example";
        const string id = "kJQP7kiw5Fk";
        var stored = new TrackInfo { Id = id, Url = url };
        var fallback = new TrackInfo { Id = "yt_" + id, Url = " " };
        var local = new TrackInfo { Id = "local_12345" };
        var playlist = new TrackInfo { Id = "yt_pl_" + id };
        var invalid = new TrackInfo { Id = "short" };
        TestAssert.Equal($"{url}{Environment.NewLine}https://www.youtube.com/watch?v={id}",
            TrackCopyText.Format([local, stored, invalid, playlist, fallback, new()], TrackCopyField.Link, out int count));
        TestAssert.Equal(2, count);
        var multiline = new TrackInfo { Id = id, Url = "https://example.test/first\nsecond" };
        TestAssert.Equal($"https://www.youtube.com/watch?v={id}",
            TrackCopyText.Format([multiline], TrackCopyField.Link, out count));
        TestAssert.Equal(1, count);
        TestAssert.Equal(string.Empty, TrackCopyText.Format([local, new()], TrackCopyField.Link, out count));
        TestAssert.Equal(0, count);
        return Task.CompletedTask;
    }

    [TestMethod(TestCategory.Unit, "Track copy falls back or skips invalid stored links", Group = TestGroups.System)]
    public static Task TestInvalidStoredLinksAsync()
    {
        const string id = "kJQP7kiw5Fk";
        const string valid = "http://example.test/track?q=two%20words#mark";
        var fallback = new TrackInfo { Id = id, Url = "not-a-url" };
        var local = new TrackInfo { Id = "local_123", Url = "file:///C:/library/song.mp3" };
        var malformed = new TrackInfo { Id = "local_456", Url = "https://example.test/bad path" };
        var stored = new TrackInfo { Id = id, Url = valid };

        TestAssert.Equal($"https://www.youtube.com/watch?v={id}{Environment.NewLine}{valid}",
            TrackCopyText.Format([fallback, local, malformed, stored], TrackCopyField.Link, out int count));
        TestAssert.Equal(2, count);
        return Task.CompletedTask;
    }
}
