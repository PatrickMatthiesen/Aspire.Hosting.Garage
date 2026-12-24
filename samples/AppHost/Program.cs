using Aspire.Hosting;
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);
builder.AddDockerComposeEnvironment("compose").WithDashboard(false);
var storage = builder.AddGarage("storage");
if (!builder.Configuration.GetValue<bool>("UseEphemeralStorage"))
{
    storage.WithDataVolume("garage-integration-sample-data");
}

// Exercise the provisioner in this checkout, including before its image is released.
storage.Resource.Provisioner.WithDockerfile("../..");

var photos = storage.AddBucket("photos", "sample-photos");
var documents = storage.AddBucket("documents", "sample-documents");
builder.AddDotnetProject("probe", "../Probe/Probe.csproj")
    .WithReference(photos)
    .WithReference(documents)
    .WaitFor(storage);
builder.Build().Run();
