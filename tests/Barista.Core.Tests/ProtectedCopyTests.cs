using System.Diagnostics;
using Barista.Services;
using Xunit;

namespace Barista.Core.Tests;

/// <summary>
/// What RunOnce starts as administrator without asking, and what the elevated
/// wizard takes over from the user's environment.
/// </summary>
public class ProtectedCopyTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "app");
    private static readonly string Home = Path.Combine(Root, "0123456789abcdef");
    private static readonly string Exe = Path.Combine(Home, "Barista.exe");

    private static Func<string, string?> Env(string? extract)
        => name => name == ProtectedCopy.ExtractVariable ? extract : null;

    [Fact]
    public void Only_the_copy_with_its_own_runtime_folder_counts_as_isolated()
    {
        var runtime = Path.Combine(Home, "runtime");
        Assert.True(ProtectedCopy.IsIsolated(Exe, Root, Env(runtime)));

        // From Downloads, in a subfolder, under another name.
        Assert.False(ProtectedCopy.IsIsolated(Path.Combine(Path.GetTempPath(), "Barista.exe"), Root, Env(runtime)));
        Assert.False(ProtectedCopy.IsIsolated(Path.Combine(Home, "runtime", "Barista.exe"), Root, Env(runtime)));
        Assert.False(ProtectedCopy.IsIsolated(Path.Combine(Home, "other.exe"), Root, Env(runtime)));
        Assert.False(ProtectedCopy.IsIsolated(Path.Combine(Home, "..", "..", "Barista.exe"), Root, Env(runtime)));
        Assert.False(ProtectedCopy.IsIsolated(null, Root, Env(runtime)));

        // The right exe, but its DLLs unpacked where the user said.
        Assert.False(ProtectedCopy.IsIsolated(Exe, Root, Env(null)));
        Assert.False(ProtectedCopy.IsIsolated(Exe, Root, Env(Path.GetTempPath())));
    }

    [Fact]
    public void The_copy_starts_without_the_users_runtime_settings()
    {
        // ProcessStartInfo.Environment starts as a copy of this process's own.
        var planted = new[] { "CORECLR_PROFILER_PATH", "DOTNET_STARTUP_HOOKS", "COMPlus_GCName", "COR_PROFILER" };
        foreach (var name in planted) Environment.SetEnvironmentVariable(name, "x");
        try
        {
            var psi = ProtectedCopy.StartInfo(Home, ["/resume", "/isolated"], startedFrom: "here");

            Assert.All(planted, name => Assert.False(psi.Environment.ContainsKey(name), name));
            Assert.Equal(Path.Combine(Home, "runtime"), psi.Environment[ProtectedCopy.ExtractVariable]);
            Assert.Equal("here", psi.Environment[ProtectedCopy.StartedFromVariable]);
            Assert.Equal(["/resume", "/isolated"], psi.ArgumentList);
            Assert.Equal(Exe, psi.FileName);
            Assert.False(psi.UseShellExecute);
        }
        finally
        {
            foreach (var name in planted) Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public void RunOnce_is_not_armed_from_anywhere_else()
        // The test runner is not the protected copy.
        => Assert.Null(ProtectedCopy.ResumeCommand());

    [Fact]
    public void The_RunOnce_command_fits_and_skips_AutoRun()
    {
        var command = ProtectedCopy.ResumeCommand(@"C:\Windows\System32\cmd.exe",
            @"C:\Program Files\TheAdminCafe\Barista\app\0123456789abcdef\resume.cmd");

        Assert.StartsWith("\"C:\\Windows\\System32\\cmd.exe\" /d /c \"\"", command);
        Assert.True(command.Length <= 260, "RunOnce ignores commands over 260 characters");
    }

    [Fact]
    public async Task The_resume_script_clears_what_the_user_planted()
    {
        if (!OperatingSystem.IsWindows()) return;

        var dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "barista resume " + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // The real script, except that the last line writes the environment
            // down instead of starting the wizard with it.
            var script = ProtectedCopy.ResumeScript(Environment.SystemDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            var start = script.LastIndexOf("start \"\"", StringComparison.Ordinal);
            Assert.True(start > 0);
            var path = Path.Combine(dir, "resume.cmd");
            File.WriteAllText(path, script[..start] + "set > \"%~dp0out.txt\"\r\n");

            var psi = new ProcessStartInfo
            {
                FileName = SystemTools.Cmd,
                Arguments = $"/d /c \"\"{path}\"\"",
                UseShellExecute = false,
            };
            foreach (var name in new[] { "CORECLR_ENABLE_PROFILING", "coreclr_profiler_path", "DOTNET_STARTUP_HOOKS",
                                         "COMPlus_GCName", "COR_PROFILER", ProtectedCopy.ExtractVariable })
                psi.Environment[name] = @"C:\Users\Public\evil & calc.dll";
            psi.Environment["ComSpec"] = @"C:\Users\Public\evil.exe";

            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
            var env = File.ReadAllText(Path.Combine(dir, "out.txt"));

            Assert.DoesNotContain("evil", env);
            Assert.DoesNotContain("CORECLR_", env, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("STARTUP_HOOKS", env, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"{ProtectedCopy.ExtractVariable}={Path.Combine(dir, "runtime")}", env,
                StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(Path.Combine(dir, "names.txt")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Scripts_do_not_look_for_modules_in_the_users_folders()
    {
        if (!OperatingSystem.IsWindows()) return;

        var script = Path.Combine(Path.GetTempPath(), $"barista-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(script,
            "\"path=$env:PSModulePath\"\r\n\"hooks=$env:DOTNET_STARTUP_HOOKS\"\r\n"
            + "\"from=$((Get-Command Get-LocalUser).Module.Path)\"\r\nexit 0\r\n");
        Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", "x");
        try
        {
            var lines = new List<string>();
            var result = await ProcessRunner.RunScriptAsync(script, null, l => { lock (lines) lines.Add(l); });
            var all = string.Join("\n", lines);

            Assert.True(result.Ok, all);
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.DoesNotContain(profile, lines.Single(l => l.StartsWith("path=")), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("hooks=", lines);
            Assert.StartsWith("from=" + Environment.SystemDirectory, lines.Single(l => l.StartsWith("from=")),
                StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", null);
            File.Delete(script);
        }
    }
}
