using System.Net;
using GarageProvisioner;
using Xunit;

namespace Garage.Hosting.Tests;

public sealed class GarageAdminClientTests
{
    [Fact]
    public async Task OnlyLayoutBootstrapCanProceedWithoutQuorum()
    {
        var health = new HealthHandler();
        using var http = new HttpClient(health) { BaseAddress = new Uri("http://garage/") };
        var admin = new GarageAdminClient(http);

        await admin.WaitForHealthAsync(allowUnconfiguredLayout: true, CancellationToken.None);
        Assert.Equal(1, health.Requests);
        await admin.WaitForHealthAsync(allowUnconfiguredLayout: false, CancellationToken.None);
        Assert.Equal(3, health.Requests);
    }

    private sealed class HealthHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/health", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(++Requests < 3
                ? HttpStatusCode.ServiceUnavailable
                : HttpStatusCode.OK));
        }
    }
}
