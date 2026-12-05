using System.Reflection;
using Mosaic.Auth.Contracts;
using Mosaic.Auth.Core;

namespace Mosaic.Auth.Core.Tests;

public sealed class PairingContractTests
{
    [Fact]
    public void Pairing_implementations_override_the_request_key_start_overload()
    {
        // Default interface methods silently hide a missing overload; require real methods.
        foreach (var name in new[]
        {
            "Mosaic.Auth.Core.Internal.MobilePairingService",
            "Mosaic.Auth.Core.Internal.GuardedMobilePairingApi",
        })
        {
            var type = typeof(AuthModule).Assembly.GetType(name, throwOnError: true)!;
            var method = type.GetMethod("StartAsync", BindingFlags.Public | BindingFlags.Instance,
                [typeof(string), typeof(CancellationToken)]);
            Assert.NotNull(method);
            Assert.Equal(type, method!.DeclaringType);
        }
    }
}
