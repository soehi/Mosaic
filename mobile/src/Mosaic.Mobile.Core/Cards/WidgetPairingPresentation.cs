namespace Mosaic.Mobile.Core.Cards;

/// <summary>What the widget says about an in-flight or failed pairing attempt.</summary>
/// <param name="Headline">The notice headline, or <c>null</c> to keep the account headline.</param>
/// <param name="Detail">The second line: the six-digit hint, retry guidance or failure reason.</param>
/// <param name="InProgress">Whether a claim or poll is still running.</param>
/// <param name="OffersRetry">Whether the scan action is the way to recover.</param>
public sealed record WidgetPairingNotice(string? Headline, string Detail, bool InProgress, bool OffersRetry);

/// <summary>
/// Selects the pairing notice independently of Android views so the signed-in
/// and signed-out paths stay testable. A signed-in account keeps its own
/// headline; a fresh failure only adds the recovery detail, and an old failure
/// stops covering the account once <see cref="SignedInFailureWindow"/> passes.
/// </summary>
public static class WidgetPairingPresentation
{
    /// <summary>How long a signed-in account shows a failed pairing attempt.</summary>
    public static readonly TimeSpan SignedInFailureWindow = TimeSpan.FromMinutes(10);

    public const string ExpiredMessage = "配对已失效，请在电脑上重新生成二维码后重新扫码。";

    public const string ConsumedMessage = "这组配对码已被使用，请在电脑上重新生成二维码后重新扫码。";

    public const string DeniedMessage = "配对请求已被拒绝，请在电脑上重新发起配对。";

    public const string FailedMessage = "配对失败，请重新扫码或检查服务器连接。";

    public const string CodeHeadlinePrefix = "配对码 ";

    public const string CodeDetail = "在电脑上输入这 6 位数字并批准";

    public const string InProgressHeadline = "正在获取配对码…";

    public const string InProgressDetail = "请保持电脑端配对窗口打开";

    public const string FailedHeadline = "配对未完成";

    /// <summary>
    /// Returns the notice to render, or <c>null</c> when the account view should
    /// stand. Signed-out accounts keep the original persistent failure notice;
    /// signed-in accounts see a failure for <see cref="SignedInFailureWindow"/>
    /// and then fall back to their account information.
    /// </summary>
    public static WidgetPairingNotice? Select(
        bool signedOut,
        string? code,
        bool isPairing,
        string? error,
        DateTimeOffset? errorAt,
        DateTimeOffset now)
    {
        if (!string.IsNullOrEmpty(code))
        {
            return new WidgetPairingNotice(CodeHeadlinePrefix + code, CodeDetail, InProgress: true, OffersRetry: false);
        }

        if (isPairing)
        {
            return new WidgetPairingNotice(InProgressHeadline, InProgressDetail, InProgress: true, OffersRetry: false);
        }

        if (string.IsNullOrEmpty(error))
        {
            return null;
        }

        if (signedOut)
        {
            return new WidgetPairingNotice(FailedHeadline, error, InProgress: false, OffersRetry: true);
        }

        // A failure recorded before this build has no timestamp. Treat it as
        // stale so an upgrade cannot pin an old error over the task list.
        return errorAt is { } at && now - at <= SignedInFailureWindow
            ? new WidgetPairingNotice(Headline: null, error, InProgress: false, OffersRetry: true)
            : null;
    }
}
