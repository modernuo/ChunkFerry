using System.Diagnostics;

namespace ChunkFerry.Tests.Packaging;

public class VersionTests
{
    [Fact]
    public void VersionPrefix_Is_1_0_0()
    {
        var props = File.ReadAllText(Path.Combine(RepoRoot(), "Directory.Build.props"));
        Assert.Contains("<VersionPrefix>1.0.0</VersionPrefix>", props);
    }

    [Fact]
    public void CheckVersionScript_AcceptsMatchingTag_RejectsMismatch_AcceptsRcSuffix()
    {
        Assert.SkipUnless(BashAvailable(), "bash is unavailable");

        var stable = RunScript("v1.0.0");
        Assert.Equal(0, stable.ExitCode);
        Assert.Equal("", stable.Stdout.Trim());

        var mismatch = RunScript("v1.0.1");
        Assert.Equal(1, mismatch.ExitCode);
        Assert.Contains("1.0.0", mismatch.Stderr);

        var rc = RunScript("v1.0.0-rc.1");
        Assert.Equal(0, rc.ExitCode);
        Assert.Equal("rc.1", rc.Stdout.Trim());

        Assert.Equal(1, RunScript("vbogus").ExitCode);
    }

    private static (int ExitCode, string Stdout, string Stderr) RunScript(string tag)
    {
        var psi = new ProcessStartInfo("bash")
        {
            WorkingDirectory = RepoRoot(), RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add("tools/release/check-version.sh");
        psi.ArgumentList.Add(tag);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output, err.Result);
    }

    private static bool BashAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("bash", "-c \"exit 0\"")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ChunkFerry.sln"))) return dir.FullName;
        throw new InvalidOperationException("ChunkFerry.sln not found above the test binaries.");
    }
}
