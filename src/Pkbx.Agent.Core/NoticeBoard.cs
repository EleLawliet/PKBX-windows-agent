using Pkbx.Protocol;

namespace Pkbx.Agent.Core;

/// <summary>
/// Which of the latest state's notices show now (protocol §5 rule 11): each until its own
/// <c>expiresAt</c> on the server clock, and a session's notices only while that session runs.
/// </summary>
public static class NoticeBoard
{
    private static readonly string[] SessionPrefixes = ["time-", "balance-", "next-"];

    public static IReadOnlyList<Notice> Visible(IReadOnlyList<Notice> notices, DateTimeOffset serverNow, string? runningSessionId) =>
        [.. notices.Where(n => n.ExpiresAt > serverNow && BelongsTo(n, runningSessionId))];

    /// <summary>When the next of these notices expires, so the view can be published again then; null if none will.</summary>
    public static DateTimeOffset? NextExpiry(IReadOnlyList<Notice> notices, DateTimeOffset serverNow) =>
        notices.Where(n => n.ExpiresAt > serverNow).Select(n => (DateTimeOffset?)n.ExpiresAt).Min();

    /// <summary>A session's notice goes with its lock or move; staff messages and anything else stay.</summary>
    private static bool BelongsTo(Notice notice, string? runningSessionId)
    {
        var prefix = SessionPrefixes.FirstOrDefault(p => notice.Id.StartsWith(p, StringComparison.Ordinal));
        return prefix is null || (runningSessionId is not null && notice.Id == prefix + runningSessionId);
    }
}
