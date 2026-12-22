using System.Text.RegularExpressions;

namespace PatchSync.CLI.Tests.Tui;

/// <summary>
/// The TUI is a thin shell (P7 global constraint): screens and panels only map state to renderables and keys to
/// messages; every action is an <c>IOwnerServices</c> call. These source scans keep business-logic APIs out of it.
/// </summary>
public sealed class TuiArchitectureTests
{
    /// <summary>APIs that mean business logic or I/O; none may appear in Screens, Panels or Integration.</summary>
    private static readonly string[] Banned =
    [
        "System.IO.File", "Directory.", "HttpClient", "PatchSync.CLI.Storage", "PatchSync.CLI.Build", "PatchSync.SDK",
        "WorkspaceManager", "ReleaseBuilder", "ProtectedData", "FileOperationsService",
    ];

    /// <summary>Unqualified file I/O (<c>File.Exists</c>, <c>File.OpenRead</c>, ...).</summary>
    private static readonly Regex FileApi = new(@"(?<![\w.])File\.", RegexOptions.CultureInvariant);

    /// <summary>
    /// What the TUI core may not use anywhere: concrete services or the workspace internals behind them. It reaches the
    /// services only through <c>IOwnerServices</c>.
    /// </summary>
    private static readonly string[] BannedInCore =
    [
        "new WorkspaceService", "new ReleaseService", "new KeyService", "new PlayerToolsService", "new QuickstartService",
        "OwnerServices.CreateDefault", "CredentialStoreFactory", "WorkspaceManager", "FileOperationsService", "PatchSync.SDK",
        "PatchSync.CLI.Storage", "PatchSync.CLI.Build", "ReleaseBuilder", "ProtectedData", "HttpClient",
    ];

    [Fact]
    public void Screens_AndIntegration_DoNotUseBusinessLogicApis()
    {
        var tui = Path.Combine(RepoRoot(), "PatchSync.CLI", "TUI");
        var files = new[] { "Screens", "Panels", "Integration" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(tui, folder), "*.cs", SearchOption.AllDirectories))
            .ToList();
        Assert.NotEmpty(files);

        var violations = new List<string>();
        foreach (var file in files)
        {
            var source = File.ReadAllText(file);
            violations.AddRange(Banned.Where(api => source.Contains(api, StringComparison.Ordinal))
                .Select(api => $"{Path.GetFileName(file)} uses {api}"));
            if (FileApi.IsMatch(source)) violations.Add($"{Path.GetFileName(file)} uses File.");
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void TuiCore_ReachesServicesOnlyThroughIOwnerServices()
    {
        var tui = Path.Combine(RepoRoot(), "PatchSync.CLI", "TUI");
        var files = Directory.EnumerateFiles(Path.Combine(tui, "Core"), "*.cs").Append(Path.Combine(tui, "Integration", "ServiceRunner.cs")).ToList();
        Assert.Contains(files, f => f.EndsWith("TuiApplication.cs", StringComparison.Ordinal));

        var violations = files
            .SelectMany(file => BannedInCore.Where(api => File.ReadAllText(file).Contains(api, StringComparison.Ordinal))
                .Select(api => $"{Path.GetFileName(file)} uses {api}"))
            .ToList();
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));

        Assert.Contains("IOwnerServices", File.ReadAllText(Path.Combine(tui, "Core", "TuiApplication.cs")), StringComparison.Ordinal);
    }

    /// <summary>File-system decisions (paths included) belong to the services; the TUI core only maps state to requests.</summary>
    [Fact]
    public void TuiCore_HasNoFileSystemApis()
    {
        var core = Path.Combine(RepoRoot(), "PatchSync.CLI", "TUI", "Core");
        var violations = Directory.EnumerateFiles(core, "*.cs")
            .SelectMany(file => File.ReadAllLines(file)
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && FileSystemApi.IsMatch(line))
                .Select(line => $"{Path.GetFileName(file)}: {line.Trim()}"))
            .ToList();
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    /// <summary>Unqualified <c>File.</c>, <c>Directory.</c> or <c>Path.</c> (not <c>ws.Path.Length</c>).</summary>
    private static readonly Regex FileSystemApi = new(@"(?<![\w.])(File|Directory|Path)\.", RegexOptions.CultureInvariant);

    [Fact]
    public void LegacyTuiServices_AreGone()
    {
        var integration = Path.Combine(RepoRoot(), "PatchSync.CLI", "TUI", "Integration");
        foreach (var name in new[] { "TuiBuildService.cs", "TuiPublishService.cs", "TuiBuildProgress.cs", "WizardOverlay.cs" })
            Assert.False(File.Exists(Path.Combine(integration, name)), $"{name} should be deleted");
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PatchSync.sln"))) return dir.FullName;
        }

        throw new InvalidOperationException("PatchSync.sln not found above the test output folder.");
    }
}
