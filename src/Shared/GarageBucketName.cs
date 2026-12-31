namespace Garage;

// Compiled into each package and the standalone provisioner so they agree on the wire format.
internal static class GarageBucketName
{
    public static bool IsValid(string name)
    {
        if (name.Length is < 3 or > 63 || !char.IsAsciiLetterOrDigit(name[0]) || !char.IsAsciiLetterOrDigit(name[^1])
            || name.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('-' or '.'))
            || name.Contains("..", StringComparison.Ordinal) || name.EndsWith("-s3alias", StringComparison.Ordinal))
            return false;

        // IPAddress.TryParse also treats numeric bucket names such as "123" as addresses.
        var parts = name.Split('.');
        return parts.Length != 4 || !parts.All(part => (part.Length == 1 || !part.StartsWith('0')) && byte.TryParse(part, out _));
    }
}
