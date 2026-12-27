using GarageProvisioner;

var options = GarageProvisioningOptions.FromEnvironment();
using var httpClient = GarageAdminClient.CreateHttpClient(options);
var garage = new GarageAdminClient(httpClient);

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
if (options.ProvisionLayout)
{
    await garage.WaitForHealthAsync(allowUnconfiguredLayout: true, timeout.Token);
    await garage.EnsureSingleNodeLayoutAsync(options.CapacityBytes, timeout.Token);
}
await garage.WaitForHealthAsync(allowUnconfiguredLayout: false, timeout.Token);
await garage.EnsureBucketsAsync(options, timeout.Token);

Console.WriteLine("Garage provisioning completed.");
