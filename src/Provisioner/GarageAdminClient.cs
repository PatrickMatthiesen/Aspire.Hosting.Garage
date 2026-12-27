using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GarageProvisioner;

public sealed class GarageAdminClient(HttpClient httpClient)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task WaitForHealthAsync(bool allowUnconfiguredLayout, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                using var response = await httpClient.GetAsync("health", cancellationToken);
                // A fresh node reports 503 until we assign its layout. After that, require quorum.
                if (response.StatusCode == HttpStatusCode.OK ||
                    (allowUnconfiguredLayout && response.StatusCode == HttpStatusCode.ServiceUnavailable))
                {
                    return;
                }

                lastError = new HttpRequestException($"Garage health returned HTTP {(int)response.StatusCode}.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(500 * Math.Pow(2, attempt), 5_000)), cancellationToken);
        }

        throw new InvalidOperationException("Garage did not reach the required health state before the provisioning timeout.", lastError);
    }

    public async Task EnsureSingleNodeLayoutAsync(long capacityBytes, CancellationToken cancellationToken)
    {
        using var status = await GetJsonAsync("v2/GetClusterStatus", cancellationToken);
        var nodes = status.RootElement.GetProperty("nodes");
        if (nodes.GetArrayLength() != 1)
            throw new InvalidOperationException("Automatic layout provisioning requires exactly one node. Disable it for an existing cluster.");
        var node = nodes.EnumerateArray().FirstOrDefault(item => item.GetProperty("isUp").GetBoolean());
        if (node.ValueKind == JsonValueKind.Undefined)
        {
            throw new InvalidOperationException("Garage reported no connected node to assign to the development layout.");
        }

        if (node.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.Object
            && role.TryGetProperty("capacity", out var capacity) && capacity.ValueKind == JsonValueKind.Number)
        {
            return;
        }

        var nodeId = node.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("Garage returned a node without an identifier.");
        using var layout = await GetJsonAsync("v2/GetClusterLayout", cancellationToken);
        var currentVersion = layout.RootElement.GetProperty("version").GetUInt64();

        await PostJsonAsync("v2/UpdateClusterLayout", new
        {
            roles = new[] { new { id = nodeId, zone = "local", capacity = capacityBytes, tags = Array.Empty<string>() } }
        }, cancellationToken);
        await PostJsonAsync("v2/ApplyClusterLayout", new { version = currentVersion + 1 }, cancellationToken);
    }

    private async Task EnsureLegacyBucketsAsync(GarageCredentials sharedKey, string[] bucketNames, CancellationToken cancellationToken)
    {
        // Check the whole installation first. Losing the AppHost secrets must not create another owner.
        using var key = await GetOptionalJsonAsync(KeyInfoPath(sharedKey.AccessKeyId), cancellationToken);
        if (key is not null)
            ValidateSecret(key.RootElement, sharedKey.SecretAccessKey);

        var pending = new List<(string Name, string? Id)>();
        var owner = new BucketPermissions(true, true, true);
        foreach (var name in bucketNames)
        {
            using var bucket = await GetOptionalJsonAsync(BucketInfoPath(name), cancellationToken);
            if (bucket is null)
            {
                pending.Add((name, null));
                continue;
            }

            var grants = bucket.RootElement.GetProperty("keys").EnumerateArray();
            if (!grants.Any(entry => BucketPermissions.ReadFrom(entry).HasAny))
            {
                pending.Add((name, ReadBucketId(bucket.RootElement)));
                continue;
            }

            if (key is null || !grants.Any(entry => entry.GetProperty("accessKeyId").GetString() == sharedKey.AccessKeyId
                && BucketPermissions.ReadFrom(entry) == owner))
            {
                throw new InvalidOperationException($"Restore the original shared Garage credentials for '{name}' or explicitly migrate to dedicated keys.");
            }
        }

        if (key is null)
        {
            using var imported = await ImportKeyAsync(sharedKey.AccessKeyId, sharedKey.SecretAccessKey, cancellationToken);
        }
        foreach (var (name, id) in pending)
        {
            using var created = id is null ? await CreateBucketAsync(name, cancellationToken) : null;
            var bucketId = id ?? ReadBucketId(created!.RootElement);
            using var allowed = await AllowBucketKeyAsync(bucketId, sharedKey.AccessKeyId, owner, cancellationToken);
        }
    }

    public async Task EnsureBucketsAsync(GarageProvisioningOptions options, CancellationToken cancellationToken)
    {
        if (options.SharedKey is { } sharedKey)
        {
            await EnsureLegacyBucketsAsync(sharedKey, options.SharedBuckets, cancellationToken);
            return;
        }

        var bucketIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var grant in options.BucketGrants)
        {
            await EnsureScopedGrantAsync(grant, options.AllowNewKeysOnExistingBuckets, bucketIds, cancellationToken);
        }
    }

    private async Task EnsureScopedGrantAsync(GarageBucketGrant grant, bool allowNewKeys, HashSet<string> bucketIds,
        CancellationToken cancellationToken)
    {
        var state = await ReadScopedGrantAsync(grant, allowNewKeys, expectedBucketId: null, cancellationToken);
        if (state.BucketId is null)
        {
            string? createdBucketId = null;
            try
            {
                using var created = await CreateBucketAsync(grant.BucketName, cancellationToken);
                createdBucketId = ReadBucketId(created.RootElement);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                // Another request created the bucket. Apply the same migration check to its current grants.
            }

            state = await ReadScopedGrantAsync(grant, allowNewKeys, createdBucketId, cancellationToken);
        }

        var bucketId = state.BucketId ?? throw new InvalidOperationException($"Garage bucket '{grant.BucketName}' could not be found after creation.");
        if (!bucketIds.Add(bucketId))
        {
            throw new InvalidOperationException($"Garage bucket '{grant.BucketName}' resolves to a bucket already configured in another scoped grant.");
        }

        if (!state.KeyExists)
        {
            try
            {
                using var imported = await ImportKeyAsync(grant.Key.AccessKeyId, grant.Key.SecretAccessKey, cancellationToken);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                // Verify the competing import before using the key. A deleted key also conflicts but is unusable.
            }

            state = await ReadScopedGrantAsync(grant, allowNewKeys, bucketId, cancellationToken);
            if (!state.KeyExists)
            {
                throw new InvalidOperationException($"Garage did not return a usable key for bucket '{grant.BucketName}' after import.");
            }
        }

        if (state.HasExactGrant)
        {
            return;
        }

        using var allowed = await AllowBucketKeyAsync(bucketId, grant.Key.AccessKeyId, RequiredPermissions(grant), cancellationToken);
        var verified = await ReadScopedGrantAsync(grant, allowNewKeys, bucketId, cancellationToken);
        if (!verified.HasExactGrant)
        {
            throw new InvalidOperationException($"Garage did not confirm the requested permissions for bucket '{grant.BucketName}'.");
        }
    }

    private async Task<(string? BucketId, bool KeyExists, bool HasExactGrant)> ReadScopedGrantAsync(
        GarageBucketGrant grant, bool allowNewKeys, string? expectedBucketId, CancellationToken cancellationToken)
    {
        using var bucket = await GetOptionalJsonAsync(BucketInfoPath(grant.BucketName), cancellationToken);
        var bucketId = bucket is null ? null : ReadBucketId(bucket.RootElement);
        if (expectedBucketId is not null && bucketId != expectedBucketId)
        {
            throw new InvalidOperationException($"Garage bucket '{grant.BucketName}' changed during provisioning.");
        }

        var bucketPermissions = default(BucketPermissions);
        var hasOtherGrants = false;
        if (bucket is not null)
        {
            foreach (var keyInfo in bucket.RootElement.GetProperty("keys").EnumerateArray())
            {
                var permissions = BucketPermissions.ReadFrom(keyInfo);
                if (keyInfo.GetProperty("accessKeyId").GetString() == grant.Key.AccessKeyId)
                {
                    RejectExcessPermissions(grant, permissions);
                    bucketPermissions = permissions;
                }
                else
                {
                    hasOtherGrants |= permissions.HasAny;
                }
            }
        }

        using var key = await GetOptionalJsonAsync(KeyInfoPath(grant.Key.AccessKeyId), cancellationToken);
        var keyPermissions = default(BucketPermissions);
        if (key is not null)
        {
            keyPermissions = ValidateScopedKey(key.RootElement, grant, bucketId);
        }
        else if (bucketPermissions.HasAny)
        {
            throw new InvalidOperationException($"Garage lists a grant for bucket '{grant.BucketName}' whose key could not be found.");
        }

        if (hasOtherGrants && !bucketPermissions.HasAny && !keyPermissions.HasAny && !allowNewKeys)
        {
            throw new InvalidOperationException($"Garage bucket '{grant.BucketName}' has existing grants. Set GARAGE_ALLOW_NEW_KEYS_ON_EXISTING_BUCKETS=true to attach another key.");
        }

        var required = RequiredPermissions(grant);
        return (bucketId, key is not null, keyPermissions == required && bucketPermissions == required);
    }

    private static BucketPermissions ValidateScopedKey(JsonElement key, GarageBucketGrant grant, string? bucketId)
    {
        if (key.GetProperty("accessKeyId").GetString() != grant.Key.AccessKeyId)
        {
            throw new InvalidOperationException("Garage returned a different access key than requested.");
        }

        ValidateSecret(key, grant.Key.SecretAccessKey);
        if (key.TryGetProperty("expired", out var expired) && expired.GetBoolean())
        {
            throw new InvalidOperationException($"The configured Garage key for bucket '{grant.BucketName}' has expired.");
        }

        if (key.GetProperty("permissions").GetProperty("createBucket").GetBoolean())
        {
            throw new InvalidOperationException($"The configured Garage key for bucket '{grant.BucketName}' can create buckets.");
        }

        var targetPermissions = default(BucketPermissions);
        foreach (var bucket in key.GetProperty("buckets").EnumerateArray())
        {
            var permissions = BucketPermissions.ReadFrom(bucket);
            if (ReadBucketId(bucket) == bucketId)
            {
                RejectExcessPermissions(grant, permissions);
                targetPermissions = permissions;
                continue;
            }

            if (permissions.HasAny)
            {
                throw new InvalidOperationException($"The configured Garage key for bucket '{grant.BucketName}' has permissions on another bucket.");
            }

            if (bucket.GetProperty("localAliases").EnumerateArray().Any(alias => alias.GetString() == grant.BucketName))
            {
                throw new InvalidOperationException($"The configured Garage key has a local alias that directs '{grant.BucketName}' to another bucket.");
            }
        }

        return targetPermissions;
    }

    private static void RejectExcessPermissions(GarageBucketGrant grant, BucketPermissions permissions)
    {
        if (permissions.Owner || (permissions.Write && !grant.CanWrite))
        {
            throw new InvalidOperationException($"The configured Garage key has permissions exceeding the requested grant for bucket '{grant.BucketName}'.");
        }
    }

    private static void ValidateSecret(JsonElement key, string secretAccessKey)
    {
        var existingSecret = key.GetProperty("secretAccessKey").GetString();
        if (existingSecret is null || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(existingSecret), Encoding.UTF8.GetBytes(secretAccessKey)))
        {
            throw new InvalidOperationException("The configured Garage access key already exists with a different secret. Refusing to rotate or expose either value.");
        }
    }

    private static string KeyInfoPath(string accessKeyId) =>
        $"v2/GetKeyInfo?id={Uri.EscapeDataString(accessKeyId)}&showSecretKey=true";

    private static string BucketInfoPath(string bucketName) =>
        $"v2/GetBucketInfo?globalAlias={Uri.EscapeDataString(bucketName)}";

    private static string ReadBucketId(JsonElement bucket) => bucket.GetProperty("id").GetString() is { Length: > 0 } id
        ? id : throw new InvalidOperationException("Garage returned a bucket without its identifier.");

    private static BucketPermissions RequiredPermissions(GarageBucketGrant grant) => new(true, grant.CanWrite, false);

    private Task<JsonDocument> ImportKeyAsync(string accessKeyId, string secretAccessKey, CancellationToken cancellationToken) =>
        PostJsonAsync("v2/ImportKey", new { accessKeyId, secretAccessKey, name = "Aspire application storage" }, cancellationToken);

    private Task<JsonDocument> CreateBucketAsync(string bucketName, CancellationToken cancellationToken) =>
        PostJsonAsync("v2/CreateBucket", new { globalAlias = bucketName }, cancellationToken);

    private Task<JsonDocument> AllowBucketKeyAsync(string bucketId, string accessKeyId, BucketPermissions permissions,
        CancellationToken cancellationToken) =>
        PostJsonAsync("v2/AllowBucketKey", new
        {
            bucketId,
            accessKeyId,
            permissions = new { permissions.Read, permissions.Write, permissions.Owner }
        }, cancellationToken);

    private readonly record struct BucketPermissions(bool Read, bool Write, bool Owner)
    {
        public bool HasAny => Read || Write || Owner;

        public static BucketPermissions ReadFrom(JsonElement entry)
        {
            var permissions = entry.GetProperty("permissions");
            return new(permissions.GetProperty("read").GetBoolean(), permissions.GetProperty("write").GetBoolean(),
                permissions.GetProperty("owner").GetBoolean());
        }
    }

    private async Task<JsonDocument?> GetOptionalJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response);
        return await ReadJsonAsync(response, cancellationToken);
    }

    private async Task<JsonDocument> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(path, cancellationToken);
        await EnsureSuccessAsync(response);
        return await ReadJsonAsync(response, cancellationToken);
    }

    private async Task<JsonDocument> PostJsonAsync(string path, object body, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(path, body, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response);
        return await ReadJsonAsync(response, cancellationToken);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var requestPath = response.RequestMessage?.RequestUri?.AbsolutePath ?? "Garage admin API";
        await response.Content.LoadIntoBufferAsync();
        throw new HttpRequestException($"Garage admin request '{requestPath}' failed with HTTP {(int)response.StatusCode}.", null, response.StatusCode);
    }

    public static HttpClient CreateHttpClient(GarageProvisioningOptions options)
    {
        var client = new HttpClient { BaseAddress = new Uri(options.AdminUrl.ToString().TrimEnd('/') + "/") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.AdminToken);
        client.Timeout = TimeSpan.FromSeconds(15);
        return client;
    }
}
