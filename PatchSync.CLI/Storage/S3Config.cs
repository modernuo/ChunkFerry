namespace PatchSync.CLI.Storage;

/// <summary>Connection settings for an S3-compatible bucket, with the credentials resolved for one run. Never serialized.</summary>
public sealed class S3Config
{
    /// <summary>S3 endpoint URL (e.g. https://s3.amazonaws.com).</summary>
    public string? Endpoint { get; set; }

    /// <summary>S3 region (e.g. us-east-1).</summary>
    public string? Region { get; set; }

    /// <summary>Bucket name.</summary>
    public string? Bucket { get; set; }

    /// <summary>Access key ID.</summary>
    public string? AccessKey { get; set; }

    /// <summary>Secret access key.</summary>
    public string? SecretKey { get; set; }

    /// <summary>Key prefix for every upload.</summary>
    public string? Prefix { get; set; }

    /// <summary>Path-style URLs instead of virtual-hosted style (required by some S3-compatible providers).</summary>
    public bool PathStyle { get; set; } = true;

    /// <summary>Public base URL players download from.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>Endpoint, bucket and both keys are set.</summary>
    public bool IsComplete =>
        !string.IsNullOrEmpty(Endpoint) &&
        !string.IsNullOrEmpty(Bucket) &&
        !string.IsNullOrEmpty(AccessKey) &&
        !string.IsNullOrEmpty(SecretKey);
}
