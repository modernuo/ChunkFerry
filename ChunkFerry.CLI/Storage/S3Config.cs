namespace ChunkFerry.CLI.Storage;

/// <summary>Connection settings for an S3-compatible bucket, with the credentials resolved for one run. Never serialized.</summary>
public sealed class S3Config
{
    /// <summary>e.g. https://s3.amazonaws.com.</summary>
    public string? Endpoint { get; set; }

    /// <summary>e.g. us-east-1.</summary>
    public string? Region { get; set; }

    public string? Bucket { get; set; }

    public string? AccessKey { get; set; }

    public string? SecretKey { get; set; }

    /// <summary>Only for temporary credentials, sent and signed with every request. As secret as <see cref="SecretKey"/>.</summary>
    public string? SessionToken { get; set; }

    public string? Prefix { get; set; }

    /// <summary>Required by some S3-compatible providers.</summary>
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
