using Mosaic.Mobile.Core.Auth;

namespace Mosaic.Mobile.Tests;

public sealed class PairingLinkTests
{
    private const string Host = "mosaic.bansonic.top";

    private static readonly string Reference = new('A', PairingLink.ReferenceLength);

    [Fact]
    public void Connect_link_normalizes_to_the_canonical_pairing_url()
    {
        Assert.True(PairingLink.TryNormalize(
            $"https://{Host}/device/mobile/connect#{Reference}", Host, out var canonical, out var reference));

        Assert.Equal($"https://{Host}/device/mobile/connect#{Reference}", canonical);
        Assert.Equal(Reference, reference);
    }

    [Fact]
    public void Download_link_normalizes_to_the_same_pairing_url()
    {
        Assert.True(PairingLink.TryNormalize(
            $"https://{Host}/device/mobile#{Reference}", Host, out var canonical, out var reference));

        Assert.Equal($"https://{Host}/device/mobile/connect#{Reference}", canonical);
        Assert.Equal(Reference, reference);
    }

    [Fact]
    public void Scheme_less_link_is_upgraded_to_https()
    {
        Assert.True(PairingLink.TryNormalize(
            $"{Host}/device/mobile/connect#{Reference}", Host, out var canonical, out _));

        Assert.Equal($"https://{Host}/device/mobile/connect#{Reference}", canonical);
    }

    [Fact]
    public void Wrong_host_is_rejected()
    {
        Assert.False(PairingLink.TryNormalize(
            $"https://evil.test/device/mobile/connect#{Reference}", Host, out _, out _));
    }

    [Fact]
    public void Short_reference_is_rejected()
    {
        Assert.False(PairingLink.TryNormalize(
            $"https://{Host}/device/mobile/connect#{new string('A', 42)}", Host, out _, out _));
    }

    [Fact]
    public void Query_parameter_is_rejected()
    {
        Assert.False(PairingLink.TryNormalize(
            $"https://{Host}/device/mobile/connect?next=1#{Reference}", Host, out _, out _));
    }
}
