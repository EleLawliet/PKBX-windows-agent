using Pkbx.Protocol;

namespace Pkbx.Agent.Core.Tests;

public class NoticeBoardTests
{
    private static readonly DateTimeOffset T = DateTimeOffset.Parse("2026-12-03T18:00:00Z");

    private static Notice N(string id, double expiresInSeconds, NoticeLevel level = NoticeLevel.Info) =>
        new(id, "notice.staff", new Dictionary<string, string>(), level, T.AddSeconds(expiresInSeconds));

    [Fact]
    public void A_notice_is_visible_until_its_own_expiry()
    {
        IReadOnlyList<Notice> notices = [N("staff-1", 3)];

        Assert.Single(NoticeBoard.Visible(notices, T.AddMilliseconds(2_999), null));
        Assert.Empty(NoticeBoard.Visible(notices, T.AddSeconds(3), null));
    }

    [Fact]
    public void Session_notices_go_with_the_session_staff_messages_stay()
    {
        IReadOnlyList<Notice> notices = [N("time-ses_1", 60, NoticeLevel.Warning), N("staff-7", 60)];

        Assert.Equal(["staff-7"], NoticeBoard.Visible(notices, T, null).Select(n => n.Id));
        Assert.Equal(["time-ses_1", "staff-7"], NoticeBoard.Visible(notices, T, "ses_1").Select(n => n.Id));
        Assert.Equal(["staff-7"], NoticeBoard.Visible(notices, T, "ses_2").Select(n => n.Id));
    }

    [Fact]
    public void Balance_and_next_notices_are_session_notices_too()
    {
        IReadOnlyList<Notice> notices = [N("balance-ses_1", 60), N("next-ses_1", 60), N("other-1", 60)];

        Assert.Equal(["other-1"], NoticeBoard.Visible(notices, T, null).Select(n => n.Id));
    }

    [Fact]
    public void Next_expiry_is_the_earliest_visible_one()
    {
        IReadOnlyList<Notice> notices = [N("staff-1", 60), N("staff-2", 3), N("staff-3", -1)];
        Assert.Equal(T.AddSeconds(3), NoticeBoard.NextExpiry(notices, T));
    }

    [Fact]
    public void Next_expiry_is_null_with_nothing_left()
    {
        Assert.Null(NoticeBoard.NextExpiry([N("staff-1", -1)], T));
        Assert.Null(NoticeBoard.NextExpiry([], T));
    }
}
