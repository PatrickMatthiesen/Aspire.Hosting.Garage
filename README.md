# Garage for Aspire

Use [Garage](https://garagehq.deuxfleurs.fr/) S3 object storage in an Aspire application. Start a local server with provisioned buckets or reference buckets on an existing server.

Both packages support .NET 10 and 11. Install `Subjective.Aspire.Hosting.Garage` in the AppHost with Aspire 17.0.2 or later. Install `Subjective.Aspire.Garage` in each .NET service that wants a keyed S3 client. Only locally hosted Garage requires a container runtime. The default Garage image is pinned to v2.6.0.

**Upgrading a persistent local server from preview.7 or earlier?** Read [Migrate a shared key](#migrate-a-shared-key) before starting it. New local buckets use separate keys by default.

## Local Garage

This example uses `Aspire.Hosting.Dotnet` to register the API project.

```csharp
using Aspire.Hosting;

var garage = builder.AddGarage("storage").WithDataVolume();
var photos = garage.AddBucket("photos", "place-photos");

builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithReference(photos)
    .WaitFor(photos);
```

The API receives `ConnectionStrings:photos` with the S3 endpoint, credentials, region, bucket name, and path-style setting. The same resource graph supports local development and Docker Compose publication.

`WaitFor(garage)` waits for Garage health and successful provisioning of the declared buckets and credentials. You can also use `WaitFor(photos)` to wait on a bucket. The provisioner can assign the initial layout while Garage reports HTTP 503. It waits for HTTP 200 before setting up keys and buckets. Compose consumers wait for the provisioner to exit successfully.

## Use a bucket in a .NET service

Register the logical resource name from the AppHost. The key `photos` resolves to the physical bucket `place-photos`. The client package reads `ConnectionStrings:photos` and configures the AWS SDK for S3 with the endpoint, credentials, signing region and path-style setting.

```csharp
using Amazon.S3.Model;
using Garage.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.AddGarageBucket("photos", addHealthCheck: true);

var app = builder.Build();
app.MapHealthChecks("/health");
app.MapGet("/photos", async ([FromKeyedServices("photos")] GarageBucket photos, CancellationToken ct) =>
{
    var page = await photos.Client.ListObjectsV2Async(
        new ListObjectsV2Request { BucketName = photos.BucketName, MaxKeys = 100 }, ct);
    return page.S3Objects?.Select(item => item.Key) ?? [];
});
app.Run();
```

Each name gets a keyed singleton. The host disposes its S3 client on shutdown. Register additional buckets with separate calls to `AddGarageBucket`. Outside a request, resolve a bucket with `services.GetRequiredKeyedService<GarageBucket>("photos")`.

To customize the AWS SDK client, pass a callback at registration. It runs once when the keyed client is created, after the connection settings are applied.

```csharp
builder.AddGarageBucket("avatars", configureClient: config =>
    config.RequestChecksumCalculation = Amazon.Runtime.RequestChecksumCalculation.WHEN_REQUIRED);
```

Health checks are off by default. When enabled, `garage-photos` sends a signed `HeadBucket` request when the health check runs. The key must have access to the bucket. A successful check doesn't verify write access.

## Existing Garage

Use `AddExistingGarage` with an S3 endpoint and application credentials. The server, buckets, key and permissions must already exist. The integration starts no containers, requires no admin token and makes no requests to Garage. It leaves the cluster layout, keys, buckets and permissions unchanged.

```csharp
using Aspire.Hosting;

var garage = builder.AddExistingGarage("storage");
var photos = garage.AddBucket("photos", "place-photos");

builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithReference(photos);
```

The short form registers four required parameters under `existing-{name}-*`, including two secrets. Set `Parameters:existing-storage-url` to the full S3 service URL reachable by the consumer, such as `https://s3.example.org:9443`. Set `Parameters:existing-storage-region` to the server's S3 signing region. Supply the credentials through a secret store such as AppHost user secrets.

All buckets on one existing server reference use the same credentials. Their permissions are controlled by the external server. For separate access, create one reference per externally granted key. The explicit overload lets references share endpoint and region parameters while using different credential pairs.

```csharp
var url = builder.AddParameter("s3-url");
var region = builder.AddParameter("s3-region");
var archive = builder.AddExistingGarage("archive-storage", url, region,
    builder.AddParameter("archive-key-id", secret: true),
    builder.AddParameter("archive-secret-key", secret: true))
    .AddBucket("archive", "place-archive");
```

Both modes provide `ConnectionStrings:photos` with the same fields in the same order. For example, with placeholder credentials and region `garage` the value is

```text
ServiceUrl="https://s3.example.org:9443";AccessKeyId="example";SecretAccessKey="example";Region="garage";ForcePathStyle=true;BucketName=place-photos
```

Parse the string with `DbConnectionStringBuilder` so parameter values can contain semicolons. During `aspire run`, supply raw values. The AppHost escapes embedded double quotes automatically.

Published templates substitute values after the AppHost exits. For both existing and local storage, double each embedded double quote in S3 parameter values. For example, supply `ab""cd` for `ab"cd`. The matching local provisioner decodes these inputs before creating keys and rejects unpaired quotes. Generated credentials need no changes. For existing storage you can also supply a complete connection string via `AddConnectionString`.

`WithReference` supplies configuration only. Aspire skips `WaitFor` on existing servers and buckets because they have no startup or health check. Let the consumer handle retries or check S3 access if availability matters at startup. If you already have the complete connection string in AppHost configuration, `builder.AddConnectionString("photos")` with `WithReference` also works.

### Switch modes without changing the consumer

```csharp
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;

IResourceBuilder<IResourceWithConnectionString> photos =
    builder.Configuration.GetValue<bool>("UseExistingStorage")
        ? builder.AddExistingGarage("storage").AddBucket("photos", "place-photos")
        : builder.AddGarage("storage").WithDataVolume().AddBucket("photos", "place-photos");

builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithReference(photos)
    .WaitFor(photos);
```

### Switch the sample to existing storage

Set the four parameters above in the sample AppHost configuration. For example, use the following keys in the user secrets for `samples/AppHost`, replacing the placeholders with credentials that can list both buckets.

```json
{
  "Parameters:existing-storage-url": "https://s3.example.org:9443",
  "Parameters:existing-storage-region": "garage",
  "Parameters:existing-storage-access-key-id": "<access key ID>",
  "Parameters:existing-storage-secret-access-key": "<secret access key>"
}
```

Run the sample from the repository root with your existing bucket names.

```sh
dotnet run --project samples/AppHost -- --UseExistingStorage=true --PhotosBucket=place-photos --DocumentsBucket=place-documents
```

The probe makes a read-only `ListObjectsV2` request for at most one key per bucket. The default names are `sample-photos` and `sample-documents`. Omit `UseExistingStorage` to return to the local upload, download and delete check. Keep the `existing-storage-` prefix so local provisioning uses its own credentials.

## Local configuration

Pass `GarageResourceOptions` from the `Garage.Hosting` namespace to `AddGarage` to configure the region, capacity, custom TOML (`ConfigPath` or `ConfigContents`), and provisioner image. Standard Aspire methods configure endpoints, images, and volumes.

Use a named endpoint to choose a host port. The container's S3 port remains 3900:

```csharp
garage.WithEndpoint("s3", endpoint => endpoint.Port = 9000);
```

The other endpoint names are `admin` and `rpc`. `Port` controls the host port; `TargetPort` must match the service's listener inside the container. Changing endpoint metadata does not rewrite custom TOML. Keep the default container ports and data paths unless you also configure Garage and its mounts to match.

`WithDataVolume` uses `/var/lib/garage` inside the container. To use a host directory instead, call `WithBindMount("./garage-data", GarageResource.DataPath)`.

### Bucket permissions and administration

Each local bucket receives its own persisted read/write key without owner access. For read-only access, use `GarageBucketAccess.ReadOnly` from `Garage.Hosting`.

```csharp
var archive = garage.AddBucket("archive", "place-archive", GarageBucketAccess.ReadOnly);
builder.AddDotnetProject("reader", "../Reader/Reader.csproj")
    .WithReference(archive).WaitFor(archive);
```

Generated key parameters use `{server}-{resource}-access-key-id` and `{server}-{resource}-secret-access-key`. Retain both values and the data volume across deployments. Keep the resource names stable. You can also pass a pair of secret parameters as `accessKeyId` and `secretAccessKey` to `AddBucket`. Use a separate pair per bucket. Provisioning refuses a mismatched secret or a key with broader grants than requested. To reduce access, supply a fresh dedicated key and migrate explicitly.

The local server no longer supplies an admin connection string through `WithReference(garage)`. Only opt trusted administration tools into the admin URL and token.

```csharp
var admin = garage.AddAdmin("storage-admin");
builder.AddDotnetProject("tools", "../Tools/Tools.csproj")
    .WithReference(admin).WaitFor(garage);
```

### Migrate a shared key

1. Keep your volume and saved parameter values. To continue using the previous shared owner key, call `builder.AddGarage("storage", new GarageResourceOptions { UseLegacySharedKey = true })`. This preserves `storage-access-key-id` and `storage-secret-access-key`. If a bucket already has grants, legacy mode requires the original owner credentials. It cannot apply per-bucket permissions.
2. To migrate, disable legacy mode and set `AllowNewKeysOnExistingBuckets = true` in `GarageResourceOptions` for the migration run. Review the declared buckets and credentials first. This authorizes adding new grants alongside existing ones. Otherwise the provisioner refuses to attach a new key to a bucket that already has grants.
3. Keep the new per-bucket credentials, turn the migration flag off and verify each consumer. The old key and its grants remain active. Retire that key separately once all users have switched.

The sample accepts `--UseLegacySharedKey=true` or `--AllowNewKeysOnExistingBuckets=true` in local mode. Use the provisioner image matching the hosting package version.

The default configuration runs one node with replication factor one. Set `ProvisionSingleNodeLayout = false` to manage the layout yourself. Custom TOML must match the configured region, endpoints, and data paths.

## Development

- `src/Hosting` — Aspire resources and builder extensions.
- `src/Client` — keyed S3 clients and optional health checks.
- `src/Provisioner` — bucket and key setup container.
- `tests/Hosting.Tests` — integration configuration tests.
- `samples` — AppHost with an S3 upload/download check.

Use the .NET 11 SDK to build this repository. Run `dotnet test` for the tests that work without Docker. Set `GARAGE_INTEGRATION_TESTS=true` before running `dotnet test` to include the Docker test that CI runs. It starts the sample with temporary storage and checks authenticated uploads, downloads and deletes in both buckets.

With Docker and the Aspire CLI installed, run `aspire start` from the repository root. The sample builds the provisioner from the checkout and keeps data in the `garage-integration-sample-data` volume. Look for a `GARAGE_PROBE_OK` line for each bucket in the probe logs.

Run `aspire publish -o artifacts/compose` to generate Docker Compose files. Supply the probe and provisioner image names and the Garage parameters in the generated `.env` file before starting Compose. Keep the same credentials when reusing a volume.

Releases publish preview packages to [NuGet.org](https://www.nuget.org/packages/Subjective.Aspire.Hosting.Garage) and [GitHub Releases](https://github.com/PatrickMatthiesen/Aspire.Hosting.Garage/releases), alongside the matching provisioner container. The release workflow uses NuGet Trusted Publishing with the `Subjective` account and a policy bound to `release.yml`. The policy must allow both `Subjective.Aspire.Hosting.Garage` and `Subjective.Aspire.Garage`.

The package and assembly name identify the independent publisher. Builder extensions use `Aspire.Hosting` and resource types use `Aspire.Hosting.ApplicationModel`, following Aspire's custom hosting integration conventions. Options and implementation helpers use `Garage.Hosting`. To migrate from the earlier GitHub packages, replace the package reference and update any `using Aspire.Hosting.Garage;` imports to these namespaces.
