using Microsoft.AspNetCore.Hosting;
using PayOnce.Tests.Infrastructure;

namespace PayOnce.Tests;

public sealed class LiveModeTests
{
    [Fact]
    public async Task Live_mode_without_a_real_provider_refuses_to_start()
    {
        await using var app = new TestApp();
        await using var live = app.WithWebHostBuilder(b => b.UseSetting("Payments:Mode", "Live"));

        var error = Assert.Throws<InvalidOperationException>(() => live.CreateClient());
        Assert.Contains("IPaymentProvider", error.Message);
    }
}
