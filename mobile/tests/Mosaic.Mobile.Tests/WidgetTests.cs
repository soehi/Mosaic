using Mosaic.Mobile.Core.Cards;

namespace Mosaic.Mobile.Tests;

/// <summary>
/// Pins the pairing notice the widget shows above the account view. The signed-in
/// path must surface expired and consumed credentials without replacing the
/// account headline, while the signed-out path keeps its original behavior.
/// </summary>
public sealed class WidgetTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Signed_in_expired_credential_keeps_account_headline_and_shows_recovery()
    {
        var notice = WidgetPairingPresentation.Select(
            signedOut: false,
            code: null,
            isPairing: false,
            error: WidgetPairingPresentation.ExpiredMessage,
            errorAt: Now.AddSeconds(-30),
            now: Now);

        Assert.NotNull(notice);
        Assert.Null(notice.Headline);
        Assert.Contains("配对已失效", notice.Detail);
        Assert.Contains("重新扫码", notice.Detail);
        Assert.False(notice.InProgress);
        Assert.True(notice.OffersRetry);
    }

    [Fact]
    public void Signed_in_consumed_credential_shows_a_recoverable_notice()
    {
        var notice = WidgetPairingPresentation.Select(
            signedOut: false,
            code: null,
            isPairing: false,
            error: WidgetPairingPresentation.ConsumedMessage,
            errorAt: Now.AddSeconds(-30),
            now: Now);

        Assert.NotNull(notice);
        Assert.Null(notice.Headline);
        Assert.Contains("已被使用", notice.Detail);
        Assert.Contains("重新扫码", notice.Detail);
        Assert.False(notice.InProgress);
        Assert.True(notice.OffersRetry);
    }

    [Fact]
    public void Signed_out_path_keeps_the_original_failure_notice()
    {
        var notice = WidgetPairingPresentation.Select(
            signedOut: true,
            code: null,
            isPairing: false,
            error: WidgetPairingPresentation.FailedMessage,
            errorAt: null,
            now: Now);

        Assert.NotNull(notice);
        Assert.Equal(WidgetPairingPresentation.FailedHeadline, notice.Headline);
        Assert.Equal(WidgetPairingPresentation.FailedMessage, notice.Detail);
        Assert.False(notice.InProgress);
        Assert.True(notice.OffersRetry);
        Assert.Null(WidgetPairingPresentation.Select(true, null, false, null, null, Now));
    }

    [Fact]
    public void Signed_in_without_a_failure_keeps_the_account_view()
    {
        Assert.Null(WidgetPairingPresentation.Select(false, null, false, null, null, Now));
    }

    [Fact]
    public void Stale_signed_in_failure_stops_covering_the_account()
    {
        var stale = Now - WidgetPairingPresentation.SignedInFailureWindow - TimeSpan.FromSeconds(1);

        Assert.Null(WidgetPairingPresentation.Select(
            signedOut: false,
            code: null,
            isPairing: false,
            error: WidgetPairingPresentation.ExpiredMessage,
            errorAt: stale,
            now: Now));
    }

    [Fact]
    public void Signed_in_pairing_code_and_claim_still_replace_the_account_view()
    {
        var code = WidgetPairingPresentation.Select(false, "123456", false, null, null, Now);
        Assert.NotNull(code);
        Assert.Equal(WidgetPairingPresentation.CodeHeadlinePrefix + "123456", code.Headline);
        Assert.True(code.InProgress);
        Assert.False(code.OffersRetry);

        var claiming = WidgetPairingPresentation.Select(false, null, true, null, null, Now);
        Assert.NotNull(claiming);
        Assert.Equal(WidgetPairingPresentation.InProgressHeadline, claiming.Headline);
        Assert.True(claiming.InProgress);
        Assert.False(claiming.OffersRetry);
    }
}
