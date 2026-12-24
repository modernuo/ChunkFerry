namespace ChunkFerry.CLI.Services;

/// <summary>Something a running service operation reports while it works; never part of the result.</summary>
public abstract record OwnerEvent(string Operation);

/// <summary><paramref name="Done"/> of <paramref name="Total"/> units of <paramref name="Phase"/>, optionally naming the current item.</summary>
public sealed record OwnerProgress(string Operation, string Phase, long Done, long Total, string? Item) : OwnerEvent(Operation);

/// <summary>A one-line message for the operator; <paramref name="Warning"/> marks it as a warning.</summary>
public sealed record OwnerNotice(string Operation, string Message, bool Warning) : OwnerEvent(Operation);
