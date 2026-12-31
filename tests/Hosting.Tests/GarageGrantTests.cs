using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GarageProvisioner;
using Xunit;

namespace Garage.Hosting.Tests;

public sealed class GarageGrantTests
{
    private const string Photos = "sample-photos";
    private const string Reports = "sample-reports";
    private const string PhotosKey = "test-photos-key";
    private const string ReportsKey = "test-reports-key";
    private const string PhotosSecret = "test-photos-secret";
    private const string ReportsSecret = "test-reports-secret";
    private const string SharedKey = "test-legacy-key";
    private const string SharedSecret = "test-legacy-secret";
    private const string MigrationFlag = "GARAGE_ALLOW_NEW_KEYS_ON_EXISTING_BUCKETS";
    private static readonly Permissions ReadOnly = new(true, false, false);
    private static readonly Permissions ReadWrite = new(true, true, false);
    private static readonly Permissions LegacyOwner = new(true, true, true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedCredentialsMatchTheConsumerBeforeGrantingAccess(bool legacy)
    {
        using var garage = new GarageHandler();
        var environment = legacy ? BaseEnvironment() : ScopedEnvironment();
        if (legacy)
        {
            environment["GARAGE_BUCKETS"] = """["sample-photos"]""";
            environment["GARAGE_ACCESS_KEY_ID"] = SharedKey;
        }
        var variable = legacy ? "GARAGE_SECRET_ACCESS_KEY" : "GARAGE_BUCKET_0_SECRET_ACCESS_KEY";
        environment["GARAGE_CREDENTIALS_ESCAPED"] = "true";
        const string secret = "sample;\"quoted\"-secret";
        environment[variable] = secret;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ProvisionAsync(garage, environment));
        Assert.DoesNotContain(secret, error.ToString());
        Assert.Empty(garage.Mutations);

        var escaped = secret.Replace("\"", "\"\"");
        environment[variable] = escaped;
        var consumer = new DbConnectionStringBuilder { ConnectionString = $"SecretAccessKey=\"{escaped}\"" };
        await ProvisionAsync(garage, environment);
        Assert.Equal(consumer["SecretAccessKey"], Assert.Single(garage.Keys).Value.Secret);
    }

    [Fact]
    public async Task ScopedKeysHaveExactPermissionsAndAreReusedOnRestart()
    {
        using var garage = new GarageHandler();
        var environment = ScopedEnvironment();
        environment["GARAGE_BUCKET_GRANTS"] = """
            [{"bucketName":"sample-photos","access":"ReadWrite"},{"bucketName":"sample-reports","access":"ReadOnly"}]
            """;
        environment["GARAGE_BUCKET_1_ACCESS_KEY_ID"] = ReportsKey;
        environment["GARAGE_BUCKET_1_SECRET_ACCESS_KEY"] = ReportsSecret;

        await ProvisionAsync(garage, environment);

        Assert.Equal(PhotosSecret, garage.Keys[PhotosKey].Secret);
        Assert.Equal(ReportsSecret, garage.Keys[ReportsKey].Secret);
        Assert.Equal(new(Photos, ReadWrite), Assert.Single(garage.Keys[PhotosKey].Grants));
        Assert.Equal(new(Reports, ReadOnly), Assert.Single(garage.Keys[ReportsKey].Grants));
        Assert.All(garage.Keys.Values, key => Assert.False(key.CanCreateBuckets));
        Assert.Equal(2, garage.Mutations.Count(path => path == "/v2/AllowBucketKey"));
        var mutationCount = garage.Mutations.Count;

        await ProvisionAsync(garage, environment);

        Assert.Equal(mutationCount, garage.Mutations.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingGrantsRequireMigrationBeforeImportingOrAttachingAnotherKey(bool keyAlreadyImported)
    {
        using var garage = new GarageHandler();
        garage.Buckets.Add(Photos);
        garage.AddKey(SharedKey, SharedSecret).Grants.Add(Photos, LegacyOwner);
        if (keyAlreadyImported)
        {
            garage.AddKey(PhotosKey, PhotosSecret);
        }

        var environment = ScopedEnvironment();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ProvisionAsync(garage, environment));

        Assert.Contains(MigrationFlag, error.Message);
        Assert.Empty(garage.Mutations);
        Assert.Equal(keyAlreadyImported, garage.Keys.ContainsKey(PhotosKey));

        environment[MigrationFlag] = "true";
        await ProvisionAsync(garage, environment);

        Assert.Equal(LegacyOwner, garage.Keys[SharedKey].Grants[Photos]);
        Assert.Equal(ReadOnly, garage.Keys[PhotosKey].Grants[Photos]);
        Assert.Equal(keyAlreadyImported ? 0 : 1, garage.Mutations.Count(path => path == "/v2/ImportKey"));
        var mutationCount = garage.Mutations.Count;

        environment[MigrationFlag] = "false";
        await ProvisionAsync(garage, environment);

        Assert.Equal(mutationCount, garage.Mutations.Count);
    }

    [Fact]
    public async Task ExistingMatchingGrantCanBeExtendedToReadWriteWithOtherKeysPresent()
    {
        using var garage = new GarageHandler();
        garage.Buckets.Add(Photos);
        garage.AddKey(SharedKey, SharedSecret).Grants.Add(Photos, LegacyOwner);
        garage.AddKey(PhotosKey, PhotosSecret).Grants.Add(Photos, ReadOnly);

        await ProvisionAsync(garage, ScopedEnvironment("ReadWrite"));

        Assert.Equal("/v2/AllowBucketKey", Assert.Single(garage.Mutations));
        Assert.Equal(LegacyOwner, garage.Keys[SharedKey].Grants[Photos]);
        Assert.Equal(ReadWrite, garage.Keys[PhotosKey].Grants[Photos]);
    }

    [Theory]
    [InlineData("global", "can create buckets")]
    [InlineData("foreign", "permissions on another bucket")]
    [InlineData("owner", "permissions exceeding")]
    [InlineData("bucket-only owner", "permissions exceeding")]
    [InlineData("write", "permissions exceeding")]
    [InlineData("alias", "local alias")]
    [InlineData("expired", "has expired")]
    public async Task UnsafeExistingKeyIsRejectedWithoutAnyMutation(string problem, string expectedMessage)
    {
        using var garage = new GarageHandler();
        garage.Buckets.UnionWith([Photos, Reports]);
        var key = garage.AddKey(PhotosKey, PhotosSecret);
        switch (problem)
        {
            case "global":
                key.CanCreateBuckets = true;
                break;
            case "foreign":
                key.Grants.Add(Reports, ReadOnly);
                break;
            case "owner":
                key.Grants.Add(Photos, LegacyOwner);
                break;
            case "bucket-only owner":
                garage.BucketViewOverrides.Add((Photos, PhotosKey), LegacyOwner);
                break;
            case "write":
                key.Grants.Add(Photos, ReadWrite);
                break;
            case "alias":
                key.LocalAliases.Add(Reports, Photos);
                break;
            case "expired":
                key.Expired = true;
                break;
        }

        var environment = ScopedEnvironment();
        environment[MigrationFlag] = "true";
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ProvisionAsync(garage, environment));

        Assert.Contains(expectedMessage, error.Message);
        Assert.Empty(garage.Mutations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DifferentSecretIsRejectedEvenWhenKeyAppearsDuringImport(bool competingImport)
    {
        using var garage = new GarageHandler { ConflictingImportSecret = competingImport ? ReportsSecret : null };
        garage.Buckets.Add(Photos);
        if (!competingImport)
        {
            garage.AddKey(PhotosKey, ReportsSecret);
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ProvisionAsync(garage, ScopedEnvironment()));

        Assert.Contains("different secret", error.Message);
        Assert.DoesNotContain(PhotosSecret, error.ToString());
        Assert.DoesNotContain(ReportsSecret, error.ToString());
        Assert.DoesNotContain(PhotosKey, error.ToString());
        if (competingImport)
        {
            Assert.Equal("/v2/ImportKey", Assert.Single(garage.Mutations));
        }
        else
        {
            Assert.Empty(garage.Mutations);
        }

        Assert.Equal(ReportsSecret, garage.Keys[PhotosKey].Secret);
    }

    [Fact]
    public async Task CompetingBucketCreationWithGrantsRequiresMigrationBeforeImport()
    {
        using var garage = new GarageHandler { CompetingBucketCreation = true };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ProvisionAsync(garage, ScopedEnvironment()));

        Assert.Contains(MigrationFlag, error.Message);
        Assert.Equal("/v2/CreateBucket", Assert.Single(garage.Mutations));
        Assert.False(garage.Keys.ContainsKey(PhotosKey));
    }

    [Theory]
    [InlineData("/v2/CreateBucket")]
    [InlineData("/v2/ImportKey")]
    [InlineData("/v2/AllowBucketKey")]
    public async Task RestartRecoversEachMutationWhenItsResponseIsLost(string interruptedOperation)
    {
        using var garage = new GarageHandler { FailAfterMutation = interruptedOperation };

        await Assert.ThrowsAsync<HttpRequestException>(() => ProvisionAsync(garage, ScopedEnvironment()));
        await ProvisionAsync(garage, ScopedEnvironment());

        Assert.Equal(["/v2/CreateBucket", "/v2/ImportKey", "/v2/AllowBucketKey"], garage.Mutations);
        Assert.Equal(ReadOnly, garage.Keys[PhotosKey].Grants[Photos]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuccessfulAllowMustBeVerifiedAgainstBothAdminViews(bool hideKeyGrants)
    {
        using var garage = new GarageHandler { HideKeyGrants = hideKeyGrants };
        if (!hideKeyGrants)
        {
            garage.BucketViewOverrides.Add((Photos, PhotosKey), default);
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ProvisionAsync(garage, ScopedEnvironment()));

        Assert.Contains("did not confirm", error.Message);
        Assert.Equal(ReadOnly, garage.Keys[PhotosKey].Grants[Photos]);

        garage.HideKeyGrants = false;
        garage.BucketViewOverrides.Clear();
        await ProvisionAsync(garage, ScopedEnvironment());

        Assert.Single(garage.Mutations, path => path == "/v2/AllowBucketKey");
    }

    [Fact]
    public async Task LegacyModeRefusesToReplaceALostOwnerKeyBeforeMakingChanges()
    {
        using var garage = new GarageHandler();
        garage.Buckets.Add(Reports);
        garage.AddKey(SharedKey, SharedSecret).Grants.Add(Reports, LegacyOwner);
        var environment = BaseEnvironment();
        environment["GARAGE_BUCKETS"] = """["sample-photos","sample-reports"]""";
        environment["GARAGE_ACCESS_KEY_ID"] = PhotosKey;
        environment["GARAGE_SECRET_ACCESS_KEY"] = PhotosSecret;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ProvisionAsync(garage, environment));
        Assert.Contains("original shared", error.Message);
        Assert.Empty(garage.Mutations);
        Assert.Equal(LegacyOwner, garage.Keys[SharedKey].Grants[Reports]);
    }

    [Fact]
    public async Task LegacySharedCredentialsRetainOwnerAcrossBuckets()
    {
        using var garage = new GarageHandler();
        var environment = BaseEnvironment();
        environment["GARAGE_BUCKETS"] = """["sample-photos","sample-reports"]""";
        environment["GARAGE_ACCESS_KEY_ID"] = SharedKey;
        environment["GARAGE_SECRET_ACCESS_KEY"] = SharedSecret;

        await ProvisionAsync(garage, environment);

        var key = Assert.Single(garage.Keys);
        Assert.Equal(SharedKey, key.Key);
        Assert.Equal(SharedSecret, key.Value.Secret);
        Assert.Equal(LegacyOwner, key.Value.Grants[Photos]);
        Assert.Equal(LegacyOwner, key.Value.Grants[Reports]);
        garage.Mutations.Clear();
        await ProvisionAsync(garage, environment);
        Assert.Empty(garage.Mutations);
    }

    [Fact]
    public async Task ScopedModeWithNoBucketsDoesNotCreateAnApplicationKey()
    {
        using var garage = new GarageHandler();
        var environment = BaseEnvironment();
        environment["GARAGE_BUCKET_GRANTS"] = "[]";

        await ProvisionAsync(garage, environment);

        Assert.Empty(garage.Mutations);
    }

    [Theory]
    [InlineData("GARAGE_BUCKETS", "[]")]
    [InlineData("GARAGE_ACCESS_KEY_ID", "test-legacy-key")]
    [InlineData(MigrationFlag, "yes")]
    [InlineData("GARAGE_BUCKET_0_ACCESS_KEY_ID", "invalid key")]
    [InlineData("GARAGE_BUCKET_0_SECRET_ACCESS_KEY", "short")]
    [InlineData("GARAGE_BUCKET_0_SECRET_ACCESS_KEY", null)]
    [InlineData("GARAGE_BUCKET_1_ACCESS_KEY_ID", "test-unused-key")]
    [InlineData("GARAGE_BUCKET_GRANTS", "null")]
    [InlineData("GARAGE_BUCKET_GRANTS", "[null]")]
    [InlineData("GARAGE_BUCKET_GRANTS", "[\"sample-photos\"]")]
    [InlineData("GARAGE_BUCKET_GRANTS", "[{\"bucketName\":\"INVALID name\",\"access\":\"ReadOnly\"}]")]
    [InlineData("GARAGE_BUCKET_GRANTS", "[{\"bucketName\":\"sample-photos\",\"access\":2}]")]
    [InlineData("GARAGE_BUCKET_GRANTS", "[{\"bucketName\":\"sample-photos\",\"access\":\"Owner\"}]")]
    [InlineData("GARAGE_BUCKET_GRANTS", "[{\"bucketName\":\"sample-photos\",\"access\":\"ReadOnly\",\"access\":\"ReadWrite\"}]")]
    [InlineData("GARAGE_BUCKET_GRANTS", "[{\"bucketName\":\"sample-photos\",\"access\":\"ReadOnly\",\"secretAccessKey\":\"test-leaked-secret\"}]")]
    public void AmbiguousOrInvalidConfigurationIsRejectedWithoutExposingSecrets(string name, string? value)
    {
        var environment = ScopedEnvironment();
        if (value is null)
        {
            environment.Remove(name);
        }
        else
        {
            environment[name] = value;
        }

        var error = Assert.Throws<InvalidOperationException>(() => GarageProvisioningOptions.FromEnvironment(environment));

        Assert.DoesNotContain("test-leaked-secret", error.ToString());
        Assert.DoesNotContain(PhotosSecret, error.ToString());
    }

    [Theory]
    [InlineData(Photos, ReportsKey, "repeats a bucket name")]
    [InlineData(Reports, PhotosKey, "repeats a scoped key identifier")]
    public void DuplicateBucketsOrKeysAreRejected(string secondBucket, string secondKey, string expectedMessage)
    {
        var environment = ScopedEnvironment();
        environment["GARAGE_BUCKET_GRANTS"] = JsonSerializer.Serialize(new[]
        {
            new { bucketName = Photos, access = "ReadOnly" },
            new { bucketName = secondBucket, access = "ReadWrite" }
        });
        environment["GARAGE_BUCKET_1_ACCESS_KEY_ID"] = secondKey;
        environment["GARAGE_BUCKET_1_SECRET_ACCESS_KEY"] = ReportsSecret;

        var error = Assert.Throws<InvalidOperationException>(() => GarageProvisioningOptions.FromEnvironment(environment));

        Assert.Contains(expectedMessage, error.Message);
    }

    private static Dictionary<string, string> BaseEnvironment() => new()
    {
        ["GARAGE_ADMIN_URL"] = "http://garage/",
        ["GARAGE_ADMIN_TOKEN"] = "test-admin-token",
        ["GARAGE_CAPACITY_BYTES"] = "1000000",
        ["GARAGE_PROVISION_LAYOUT"] = "false"
    };

    private static Dictionary<string, string> ScopedEnvironment(string access = "ReadOnly")
    {
        var environment = BaseEnvironment();
        environment["GARAGE_BUCKET_GRANTS"] = JsonSerializer.Serialize(new[] { new { bucketName = Photos, access } });
        environment["GARAGE_BUCKET_0_ACCESS_KEY_ID"] = PhotosKey;
        environment["GARAGE_BUCKET_0_SECRET_ACCESS_KEY"] = PhotosSecret;
        return environment;
    }

    private static async Task ProvisionAsync(GarageHandler garage, Dictionary<string, string> environment)
    {
        using var http = new HttpClient(garage, disposeHandler: false) { BaseAddress = new Uri("http://garage/") };
        await new GarageAdminClient(http).EnsureBucketsAsync(GarageProvisioningOptions.FromEnvironment(environment), CancellationToken.None);
    }

    private readonly record struct Permissions(bool Read, bool Write, bool Owner)
    {
        public static Permissions FromJson(JsonElement json) => new(json.GetProperty("read").GetBoolean(),
            json.GetProperty("write").GetBoolean(), json.GetProperty("owner").GetBoolean());
    }

    private sealed class Key(string secret)
    {
        public string Secret { get; } = secret;
        public bool CanCreateBuckets { get; set; }
        public bool Expired { get; set; }
        public Dictionary<string, Permissions> Grants { get; } = [];
        public Dictionary<string, string> LocalAliases { get; } = [];
    }

    private sealed class GarageHandler : HttpMessageHandler
    {
        public HashSet<string> Buckets { get; } = [];
        public Dictionary<string, Key> Keys { get; } = [];
        public List<string> Mutations { get; } = [];
        public Dictionary<(string Bucket, string Key), Permissions> BucketViewOverrides { get; } = [];
        public string? FailAfterMutation { get; set; }
        public string? ConflictingImportSecret { get; init; }
        public bool CompetingBucketCreation { get; init; }
        public bool HideKeyGrants { get; set; }

        public Key AddKey(string id, string secret)
        {
            var key = new Key(secret);
            Keys.Add(id, key);
            return key;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                var query = uri.Query[1..].Split('&').Select(parameter => parameter.Split('=', 2))
                    .ToDictionary(parts => parts[0], parts => Uri.UnescapeDataString(parts[1]));
                return path switch
                {
                    "/v2/GetBucketInfo" when Buckets.Contains(query["globalAlias"]) => Json(BucketInfo(query["globalAlias"])),
                    "/v2/GetKeyInfo" when Keys.TryGetValue(query["id"], out var key) =>
                        Json(KeyInfo(query["id"], key, query.ContainsKey("showSecretKey"))),
                    "/v2/GetBucketInfo" or "/v2/GetKeyInfo" => new HttpResponseMessage(HttpStatusCode.NotFound),
                    _ => throw new InvalidOperationException($"Unexpected test request to {path}.")
                };
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Mutations.Add(path);
            var response = HandleMutation(path, body.RootElement);
            if (FailAfterMutation == path)
            {
                FailAfterMutation = null;
                response.Dispose();
                throw new HttpRequestException("Test transport lost the response.");
            }

            return response;
        }

        private HttpResponseMessage HandleMutation(string path, JsonElement body)
        {
            switch (path)
            {
                case "/v2/CreateBucket":
                    var alias = body.GetProperty("globalAlias").GetString()!;
                    Assert.True(Buckets.Add(alias));
                    if (CompetingBucketCreation)
                    {
                        AddKey(SharedKey, SharedSecret).Grants.Add(alias, LegacyOwner);
                        return new HttpResponseMessage(HttpStatusCode.Conflict);
                    }

                    return Json(BucketInfo(alias));
                case "/v2/ImportKey":
                    var id = body.GetProperty("accessKeyId").GetString()!;
                    var secret = body.GetProperty("secretAccessKey").GetString()!;
                    var imported = AddKey(id, ConflictingImportSecret ?? secret);
                    return ConflictingImportSecret is null
                        ? Json(KeyInfo(id, imported, showSecret: false))
                        : new HttpResponseMessage(HttpStatusCode.Conflict);
                case "/v2/AllowBucketKey":
                    var bucket = body.GetProperty("bucketId").GetString()!;
                    var key = Keys[body.GetProperty("accessKeyId").GetString()!];
                    Assert.Contains(bucket, Buckets);
                    var existing = key.Grants.GetValueOrDefault(bucket);
                    var requested = Permissions.FromJson(body.GetProperty("permissions"));
                    key.Grants[bucket] = new(existing.Read || requested.Read, existing.Write || requested.Write,
                        existing.Owner || requested.Owner);
                    return Json(BucketInfo(bucket));
                default:
                    throw new InvalidOperationException($"Unexpected test mutation to {path}.");
            }
        }

        private object BucketInfo(string bucket) => new
        {
            id = bucket,
            keys = Keys.Where(pair => pair.Value.Grants.ContainsKey(bucket) || pair.Value.LocalAliases.ContainsKey(bucket)
                    || BucketViewOverrides.ContainsKey((bucket, pair.Key)))
                .Select(pair => new
                {
                    accessKeyId = pair.Key,
                    permissions = BucketViewOverrides.GetValueOrDefault((bucket, pair.Key), pair.Value.Grants.GetValueOrDefault(bucket))
                })
        };

        private object KeyInfo(string id, Key key, bool showSecret) => new
        {
            accessKeyId = id,
            secretAccessKey = showSecret ? key.Secret : null,
            key.Expired,
            permissions = new { createBucket = key.CanCreateBuckets },
            buckets = key.Grants.Keys.Union(key.LocalAliases.Keys).Select(bucket => new
            {
                id = bucket,
                permissions = HideKeyGrants ? default : key.Grants.GetValueOrDefault(bucket),
                localAliases = key.LocalAliases.TryGetValue(bucket, out var alias) ? new[] { alias } : []
            })
        };

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
