using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Garage;

namespace GarageProvisioner;

public sealed class GarageProvisioningOptions
{
    private const string SharedBucketsVariable = "GARAGE_BUCKETS";
    private const string SharedKeyIdVariable = "GARAGE_ACCESS_KEY_ID";
    private const string SharedSecretVariable = "GARAGE_SECRET_ACCESS_KEY";
    private const string BucketGrantsVariable = "GARAGE_BUCKET_GRANTS";
    private const string ScopedCredentialPrefix = "GARAGE_BUCKET_";
    private const string AllowNewKeysVariable = "GARAGE_ALLOW_NEW_KEYS_ON_EXISTING_BUCKETS";
    private const string EscapedCredentialsVariable = "GARAGE_CREDENTIALS_ESCAPED";

    private static readonly JsonSerializerOptions GrantJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public Uri AdminUrl { get; }
    public long CapacityBytes { get; }
    public bool ProvisionLayout { get; }
    internal string AdminToken { get; }
    internal GarageCredentials? SharedKey { get; private set; }
    internal string[] SharedBuckets { get; private set; } = [];
    internal GarageBucketGrant[] BucketGrants { get; private set; } = [];
    internal bool AllowNewKeysOnExistingBuckets { get; private set; }

    private GarageProvisioningOptions(Uri adminUrl, string adminToken, long capacityBytes, bool provisionLayout)
    {
        AdminUrl = adminUrl;
        AdminToken = adminToken;
        CapacityBytes = capacityBytes;
        ProvisionLayout = provisionLayout;
    }

    public static GarageProvisioningOptions FromEnvironment() => FromEnvironment(Environment.GetEnvironmentVariables());

    public static GarageProvisioningOptions FromEnvironment(IDictionary environment)
    {
        string Required(string name) => environment[name] is string value && !string.IsNullOrWhiteSpace(value)
            ? value : throw new InvalidOperationException($"{name} is required.");

        var escaped = environment.Contains(EscapedCredentialsVariable)
            && ParseFlag(Required(EscapedCredentialsVariable), EscapedCredentialsVariable);
        string Credential(string name)
        {
            var value = Required(name);
            if (!escaped || !value.Contains('"'))
                return value;
            if (value.Replace("\"\"", "").Contains('"'))
                throw new InvalidOperationException($"Double each embedded double quote in the published {name} input.");
            return value.Replace("\"\"", "\"");
        }

        if (!long.TryParse(Required("GARAGE_CAPACITY_BYTES"), NumberStyles.Integer, CultureInfo.InvariantCulture,
                out var capacity) || capacity <= 0)
        {
            throw new InvalidOperationException("GARAGE_CAPACITY_BYTES must be a positive integer.");
        }

        if (!Uri.TryCreate(Required("GARAGE_ADMIN_URL"), UriKind.Absolute, out var adminUrl)
            || adminUrl.Scheme is not ("http" or "https")
            || adminUrl.UserInfo.Length != 0 || adminUrl.Query.Length != 0 || adminUrl.Fragment.Length != 0)
        {
            throw new InvalidOperationException("GARAGE_ADMIN_URL must be an absolute HTTP or HTTPS URL without credentials, a query, or a fragment.");
        }

        var options = new GarageProvisioningOptions(adminUrl, Required("GARAGE_ADMIN_TOKEN"), capacity,
            ParseFlag(Required("GARAGE_PROVISION_LAYOUT"), "GARAGE_PROVISION_LAYOUT"));

        var indexedVariables = environment.Keys.Cast<string>()
            .Where(name => name.StartsWith(ScopedCredentialPrefix, StringComparison.Ordinal) && name != BucketGrantsVariable)
            .ToHashSet(StringComparer.Ordinal);

        var hasSharedConfiguration = environment.Contains(SharedBucketsVariable)
            || environment.Contains(SharedKeyIdVariable) || environment.Contains(SharedSecretVariable);
        var hasScopedConfiguration = environment.Contains(BucketGrantsVariable)
            || environment.Contains(AllowNewKeysVariable) || indexedVariables.Count > 0;
        if (hasSharedConfiguration && hasScopedConfiguration)
        {
            throw new InvalidOperationException("Shared Garage bucket configuration cannot be combined with scoped bucket configuration.");
        }

        if (hasSharedConfiguration)
        {
            options.SharedKey = new GarageCredentials(Credential(SharedKeyIdVariable), Credential(SharedSecretVariable));
            options.SharedBuckets = ParseArray<string>(Required(SharedBucketsVariable), SharedBucketsVariable);
            if (options.SharedBuckets.Any(string.IsNullOrWhiteSpace))
            {
                throw new InvalidOperationException($"{SharedBucketsVariable} must contain nonempty bucket names.");
            }

            return options;
        }

        options.AllowNewKeysOnExistingBuckets = environment.Contains(AllowNewKeysVariable)
            && ParseFlag(Required(AllowNewKeysVariable), AllowNewKeysVariable);
        var entries = ParseArray<GrantEntry>(Required(BucketGrantsVariable), BucketGrantsVariable, GrantJsonOptions);
        var bucketNames = new HashSet<string>(StringComparer.Ordinal);
        var accessKeyIds = new HashSet<string>(StringComparer.Ordinal);
        options.BucketGrants = new GarageBucketGrant[entries.Length];
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            if (entry?.BucketName is not { } bucketName || !GarageBucketName.IsValid(bucketName))
            {
                throw new InvalidOperationException($"{BucketGrantsVariable} entry {index} must have a valid bucketName.");
            }

            if (!bucketNames.Add(bucketName))
            {
                throw new InvalidOperationException($"{BucketGrantsVariable} entry {index} repeats a bucket name.");
            }

            var canWrite = entry.Access switch
            {
                "ReadOnly" => false,
                "ReadWrite" => true,
                _ => throw new InvalidOperationException($"{BucketGrantsVariable} entry {index} access must be ReadOnly or ReadWrite.")
            };

            var prefix = ScopedCredentialPrefix + index.ToString(CultureInfo.InvariantCulture);
            var keyIdVariable = prefix + "_ACCESS_KEY_ID";
            var secretVariable = prefix + "_SECRET_ACCESS_KEY";
            var keyId = Credential(keyIdVariable);
            var secret = Credential(secretVariable);
            if (keyId.Length < 8 || keyId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            {
                throw new InvalidOperationException($"{keyIdVariable} is not a valid Garage key identifier.");
            }

            if (secret.Length < 16 || secret.Any(c => c is < '!' or > '~'))
            {
                throw new InvalidOperationException($"{secretVariable} is not a valid Garage key secret.");
            }

            if (!accessKeyIds.Add(keyId))
            {
                throw new InvalidOperationException($"{keyIdVariable} repeats a scoped key identifier.");
            }

            options.BucketGrants[index] = new GarageBucketGrant(bucketName, canWrite, new GarageCredentials(keyId, secret));
            indexedVariables.Remove(keyIdVariable);
            indexedVariables.Remove(secretVariable);
        }

        if (indexedVariables.Count > 0)
        {
            throw new InvalidOperationException("Unexpected Garage bucket credential variables. Use zero-based indices from GARAGE_BUCKET_GRANTS.");
        }

        return options;
    }

    private static bool ParseFlag(string value, string variable) => bool.TryParse(value, out var flag)
        ? flag : throw new InvalidOperationException($"{variable} must be true or false.");

    private static T[] ParseArray<T>(string text, string variable, JsonSerializerOptions? options = null)
    {
        try
        {
            return JsonSerializer.Deserialize<T[]>(text, options)
                ?? throw new InvalidOperationException($"{variable} must be a JSON array.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"{variable} must be a valid JSON array.");
        }
    }

    private sealed class GrantEntry
    {
        public required string BucketName { get; init; }
        public required string Access { get; init; }
    }
}

internal sealed class GarageCredentials(string accessKeyId, string secretAccessKey)
{
    internal string AccessKeyId { get; } = accessKeyId;
    internal string SecretAccessKey { get; } = secretAccessKey;
}

internal sealed record GarageBucketGrant(string BucketName, bool CanWrite, GarageCredentials Key);
