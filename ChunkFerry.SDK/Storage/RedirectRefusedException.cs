using System.Net;

namespace ChunkFerry.SDK.Storage;

/// <summary>A redirect ChunkFerry will not follow (HTTPS to HTTP, or too many hops). Never transient.</summary>
internal sealed class RedirectRefusedException(string message, HttpStatusCode? status)
    : HttpRequestException(message, null, status);
