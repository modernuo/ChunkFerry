using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Tests.Commands;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary>Entered credentials (CLI prompt, TUI form): saved only when the owner agreed, always used for the session.</summary>
public sealed class CredentialEntryTests
{
    private static readonly S3Credentials Entered = new() { AccessKey = "AKID", SecretKey = "secret" };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Apply_SavesOnlyWhenAsked_AndAlwaysUsesThemForTheSession(bool save)
    {
        var services = new RecordingServices();

        var result = CredentialEntry.Apply(services, Entered, save);

        Assert.True(result.Ok);
        Assert.Equal(save, result.Data!.Saved);
        Assert.Equal("test store", result.Data.Store);
        Assert.Equal(save ? 1 : 0, services.SavedCredentials.Count);
        Assert.Same(Entered, Assert.Single(services.SessionCredentials));
    }

    [Fact]
    public void Apply_StoreFailure_IsAWarning_AndTheSessionStillUsesThem()
    {
        var services = new RecordingServices { SaveThrows = new IOException("disk full") };

        var result = CredentialEntry.Apply(services, Entered, save: true);

        Assert.True(result.Ok);
        Assert.False(result.Data!.Saved);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal("credentials.warning", warning.Code);
        Assert.Contains("disk full", warning.Message);
        Assert.DoesNotContain("secret", warning.Message);
        Assert.Single(services.SessionCredentials);
    }

    [Fact]
    public void Apply_Save_KeepsAHandWrittenCloudflareToken()
    {
        var services = new RecordingServices
        {
            Stored = CredentialLoad.Found(new S3Credentials { AccessKey = "OLD", SecretKey = "old", CloudflareToken = "cf-token" }),
        };

        CredentialEntry.Apply(services, Entered, save: true);

        var saved = Assert.Single(services.SavedCredentials);
        Assert.Equal(("AKID", "secret", "cf-token"), (saved.AccessKey, saved.SecretKey, saved.CloudflareToken));
        Assert.Null(Entered.CloudflareToken); // the entered credentials are not changed
    }

    [Fact]
    public void Apply_Save_AnEnteredTokenWins()
    {
        var services = new RecordingServices
        {
            Stored = CredentialLoad.Found(new S3Credentials { CloudflareToken = "stored" }),
        };

        CredentialEntry.Apply(services, new S3Credentials { AccessKey = "A", SecretKey = "S", CloudflareToken = "typed" }, save: true);

        Assert.Equal("typed", Assert.Single(services.SavedCredentials).CloudflareToken);
    }

    /// <summary>A session token belongs to its own keys: an old one is dropped, one entered with the new keys is kept.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("new-token")]
    public void Apply_Save_NeverMixesSessionTokens(string? entered)
    {
        var services = new RecordingServices
        {
            Stored = CredentialLoad.Found(new S3Credentials
                { AccessKey = "OLD", SecretKey = "old", SessionToken = "old-token", CloudflareToken = "cf-token" }),
        };

        CredentialEntry.Apply(services, new S3Credentials { AccessKey = "A", SecretKey = "S", SessionToken = entered }, save: true);

        Assert.Equal(entered, Assert.Single(services.SavedCredentials).SessionToken);
    }
}
