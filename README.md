# Garage for Aspire

Use [Garage](https://garagehq.deuxfleurs.fr/) S3 object storage in an Aspire application. Start a local server with provisioned buckets or reference buckets on an existing server.

The hosting package supports .NET 10 and 11 with Aspire 17.0.2 or later. Only locally hosted Garage requires a container runtime. The default Garage image is pinned to v2.6.0.

## Local Garage

Reference `Subjective.Aspire.Hosting.Garage` in your AppHost. The example also uses `Aspire.Hosting.Dotnet` to register the API project.

```csharp
using Aspire.Hosting;

var garage = builder.AddGarage("storage").WithDataVolume();
var photos = garage.AddBucket("photos", "place-photos");

builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithReference(photos)
    .WaitFor(garage);
```

The API receives `ConnectionStrings:photos` with the S3 endpoint, credentials, region, bucket name, and path-style setting. The same resource graph supports local development and Docker Compose publication.

`WaitFor(garage)` waits for Garage health and successful provisioning of the declared buckets and credentials. You can also use `WaitFor(photos)` to wait on a bucket. The provisioner can assign the initial layout while Garage reports HTTP 503. It waits for HTTP 200 before setting up keys and buckets. Compose consumers wait for the provisioner to exit successfully.

## Existing Garage

Use `AddExistingGarage` with an S3 endpoint and application credentials. The server, buckets, key and permissions must already exist. The integration starts no containers, requires no admin token and makes no requests to Garage. It leaves the cluster layout, keys, buckets and permissions unchanged.

```csharp
using Aspire.Hosting;

var garage = builder.AddExistingGarage("storage",
    builder.AddParameter("existing-storage-url"),
    builder.AddParameter("existing-storage-region"),
    builder.AddParameter("existing-storage-access-key-id", secret: true),
    builder.AddParameter("existing-storage-secret-access-key", secret: true));
var photos = garage.AddBucket("photos", "place-photos");

builder.AddDotnetProject("api", "../Api/Api.csproj")
    .WithReference(photos);
```

Set `Parameters:existing-storage-url` to the full S3 service URL reachable by the consumer, such as `https://s3.example.org:9443`. Set `Parameters:existing-storage-region` to the server's S3 signing region. Supply the two credential parameters through a secret store such as AppHost user secrets. The secret access key requires `secret: true`. All buckets on this reference use the same credentials.

Both modes provide `ConnectionStrings:photos` with the same fields in the same order. For example, with placeholder credentials and region `garage` the value is

```text
ServiceUrl=https://s3.example.org:9443;AccessKeyId=example;SecretAccessKey=example;Region=garage;ForcePathStyle=true;BucketName=place-photos
```

`WithReference` supplies configuration only. Aspire skips `WaitFor` on existing servers and buckets because they have no startup or health check. Let the consumer handle retries or check S3 access if availability matters at startup.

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

Credentials are generated by default; `AddGarage` also accepts explicit secret parameters. Retain the credentials and data volume across deployments. All declared buckets share the application key.

The default configuration runs one node with replication factor one. Set `ProvisionSingleNodeLayout = false` to manage the layout yourself. Custom TOML must match the configured region, endpoints, and data paths.

## Development

- `src/Hosting` — Aspire resources and builder extensions.
- `src/Provisioner` — bucket and key setup container.
- `tests/Hosting.Tests` — integration configuration tests.
- `samples` — AppHost with an S3 upload/download check.

Use the .NET 11 SDK to build this repository. Run `dotnet test` for the tests that work without Docker. Set `GARAGE_INTEGRATION_TESTS=true` before running `dotnet test` to include the Docker test that CI runs. It starts the sample with temporary storage and checks authenticated uploads, downloads and deletes in both buckets.

With Docker and the Aspire CLI installed, run `aspire start` from the repository root. The sample builds the provisioner from the checkout and keeps data in the `garage-integration-sample-data` volume. Look for a `GARAGE_PROBE_OK` line for each bucket in the probe logs.

Run `aspire publish -o artifacts/compose` to generate Docker Compose files. Supply the probe and provisioner image names and the Garage parameters in the generated `.env` file before starting Compose. Keep the same credentials when reusing a volume.

Releases publish preview packages to [NuGet.org](https://www.nuget.org/packages/Subjective.Aspire.Hosting.Garage) and [GitHub Releases](https://github.com/PatrickMatthiesen/Aspire.Hosting.Garage/releases), alongside the matching provisioner container. The release workflow uses NuGet Trusted Publishing with the `Subjective` account and a policy bound to `release.yml`. The policy must allow the package ID `Subjective.Aspire.Hosting.Garage`.

The package and assembly name identify the independent publisher. Builder extensions use `Aspire.Hosting` and resource types use `Aspire.Hosting.ApplicationModel`, following Aspire's custom hosting integration conventions. Options and implementation helpers use `Garage.Hosting`. To migrate from the earlier GitHub packages, replace the package reference and update any `using Aspire.Hosting.Garage;` imports to these namespaces.
