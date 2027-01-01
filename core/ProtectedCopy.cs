using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Barista.Services;

/// <summary>
/// The copy of Barista.exe under Program Files, and starting it cleanly.
///
/// The exe is usually started from Downloads, where every process of the user
/// can write, and it runs elevated. Two things went wrong there:
///
///   * RunOnce pointed at that file. Whoever replaced it before the next logon
///     had their own program run as administrator, without a prompt.
///   * A single-file exe unpacks WPF's native DLLs into %TEMP%\.net and loads
///     them from there. That folder belongs to the user as well.
///
/// So the first start does nothing but copy itself into a folder only
/// administrators can write to, start the copy and end. The copy unpacks its
/// DLLs next to itself, and RunOnce names the copy. Nothing of WPF is loaded
/// before that: see Program.cs.
///
/// What this cannot cover is the very first start. Whoever can replace the
/// download can do so before it is checked and run; comparing SHA256SUMS and
/// reading the UAC prompt is what stands there.
/// </summary>
public static class ProtectedCopy
{
    private const string ExeName = "Barista.exe";
    private const string ResumeName = "resume.cmd";
    private const string RuntimeName = "runtime";

    /// <summary>Where the .NET host unpacks a single-file exe's native DLLs.</summary>
    public const string ExtractVariable = "DOTNET_BUNDLE_EXTRACT_BASE_DIR";

    /// <summary>
    /// The folder the first start came from, for the developer build that looks
    /// for Doppio and Ristretto next to itself.
    /// </summary>
    public const string StartedFromVariable = "BARISTA_STARTED_FROM";

    /// <summary>
    /// Tells the copy that it was started by this class, so a copy that still
    /// finds something wrong says so instead of starting itself for ever.
    /// </summary>
    public const string IsolatedSwitch = "/isolated";

    /// <summary>
    /// Variables with these prefixes configure the .NET runtime, up to loading
    /// any DLL as a profiler. A user can set them for all their programs, the
    /// elevated ones included, under HKCU\Environment.
    /// </summary>
    private static readonly string[] RuntimePrefixes = ["DOTNET_", "CORECLR_", "COMPLUS_", "COR_"];

    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "TheAdminCafe", "Barista", "app");

    public static string FolderFor(string sha256) => Path.Combine(Root, sha256[..16]);

    /// <summary>
    /// The copy's own folder if <paramref name="exePath"/> is such a copy,
    /// otherwise null. Exactly Root\&lt;id&gt;\Barista.exe, nothing deeper.
    /// </summary>
    public static string? HomeOf(string? exePath, string root)
    {
        if (exePath is not { Length: > 0 }) return null;
        var full = Path.GetFullPath(exePath);
        var folder = Path.GetDirectoryName(full);
        if (folder is null
            || !Path.GetFileName(full).Equals(ExeName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetDirectoryName(folder), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
            return null;
        return folder;
    }

    /// <summary>Whether this process is the copy, with its DLLs unpacked next to it.</summary>
    public static bool IsIsolated(string? exePath, string root, Func<string, string?> environment)
        => HomeOf(exePath, root) is { } home
           && string.Equals(environment(ExtractVariable), Path.Combine(home, RuntimeName),
               StringComparison.OrdinalIgnoreCase);

    public static bool IsIsolated()
        => IsIsolated(Environment.ProcessPath, Root, Environment.GetEnvironmentVariable);

    public static string? StartedFrom()
        => Environment.GetEnvironmentVariable(StartedFromVariable) is { Length: > 0 } s ? s : null;

    /// <summary>
    /// Copies the running exe if it is not the copy already, and starts the
    /// copy with a clean environment. The caller ends afterwards.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void StartCopy(IEnumerable<string> args)
    {
        var running = Environment.ProcessPath
            ?? throw new InvalidOperationException("Could not find this program's own file.");

        var home = HomeOf(running, Root);
        var startedFrom = home is null ? Path.GetDirectoryName(running) : null;
        home ??= CopyFrom(running);

        WriteResumeScript(home);
        ProtectedFolder.Lock(Path.Combine(home, RuntimeName));

        using var _ = Process.Start(StartInfo(home, args, startedFrom))
            ?? throw new InvalidOperationException("Could not start the protected copy.");
    }

    public static ProcessStartInfo StartInfo(string home, IEnumerable<string> args, string? startedFrom)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(home, ExeName),
            WorkingDirectory = home,
            UseShellExecute = false,
        };
        foreach (var a in args.Where(a => !a.Equals(IsolatedSwitch, StringComparison.OrdinalIgnoreCase)))
            psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(IsolatedSwitch);

        RemoveRuntimeVariables(psi.Environment);
        psi.Environment[ExtractVariable] = Path.Combine(home, RuntimeName);
        psi.Environment.Remove(StartedFromVariable);
        if (startedFrom is { Length: > 0 })
            psi.Environment[StartedFromVariable] = startedFrom;
        return psi;
    }

    public static void RemoveRuntimeVariables(IDictionary<string, string?> environment)
    {
        var names = environment.Keys
            .Where(k => RuntimePrefixes.Any(p => k.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (var name in names) environment.Remove(name);
    }

    [SupportedOSPlatform("windows")]
    private static string CopyFrom(string running)
    {
        // Held open without write or delete sharing while it is hashed and
        // copied, so it cannot be swapped halfway through.
        using var source = new FileStream(running, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant();
        var home = FolderFor(hash);

        ProtectedFolder.Lock(Root);
        ProtectedFolder.Lock(home);

        var target = Path.Combine(home, ExeName);
        if (!File.Exists(target) || PayloadVerifier.Sha256OfFile(target) != hash)
        {
            var partial = target + ".new";
            File.Delete(partial);
            source.Position = 0;
            using (var copy = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                source.CopyTo(copy);
            if (PayloadVerifier.Sha256OfFile(partial) != hash)
                throw new IOException($"The copy in {home} does not match the original. Is the disk full?");
            File.Move(partial, target, overwrite: true);
        }

        RemoveOlderCopies(except: home);
        return home;
    }

    /// <summary>
    /// Copies of earlier versions. Left alone while a run is pending, because
    /// RunOnce may name one of them, and while one is still running.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void RemoveOlderCopies(string except)
    {
        if (StateStore.HasPendingRun()) return;
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            if (dir.Equals(except, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                // The exe first: this throws while it runs, before anything
                // else of that copy is gone.
                File.Delete(Path.Combine(dir, ExeName));
                Directory.Delete(dir, recursive: true);
            }
            catch { /* next time */ }
        }
    }

    // --- coming back after a reboot ------------------------------------------

    /// <summary>
    /// The RunOnce command, or null when this process is not the protected
    /// copy (a plain "dotnet build"). Then nothing is armed: the record is on
    /// disk, and starting Barista by hand finds it.
    /// </summary>
    public static string? ResumeCommand()
    {
        if (!IsIsolated()) return null;
        var script = Path.Combine(HomeOf(Environment.ProcessPath, Root)!, ResumeName);
        return File.Exists(script) ? ResumeCommand(SystemTools.Cmd, script) : null;
    }

    // /d: no AutoRun, which is a value under HKCU. cmd strips the outer pair
    // of quotes after /c.
    public static string ResumeCommand(string cmd, string script) => $"\"{cmd}\" /d /c \"\"{script}\"\"";

    /// <summary>
    /// RunOnce starts its command as administrator without asking, and with the
    /// user's environment. A profiler set there would be loaded into Barista
    /// before its first line runs, so a batch file, which .NET settings mean
    /// nothing to, clears them first.
    ///
    /// The names go through a file because "for /f" over a command starts
    /// another cmd.exe, one without /d. Only %~dp0 is used for paths, so the
    /// script is plain ASCII whatever Program Files is called.
    /// </summary>
    public static string ResumeScript(string systemDirectory, string windowsDirectory)
    {
        var names = $"\"%~dp0names.txt\"";
        var sb = new StringBuilder();
        sb.Append("@echo off\r\n");
        sb.Append("setlocal DisableDelayedExpansion\r\n");
        sb.Append($"set \"ComSpec={systemDirectory}\\cmd.exe\"\r\n");
        sb.Append($"set \"SystemRoot={windowsDirectory}\"\r\n");
        sb.Append($"set \"windir={windowsDirectory}\"\r\n");
        sb.Append($"type nul > {names}\r\n");
        foreach (var prefix in RuntimePrefixes)
            sb.Append($"set {prefix} >> {names} 2>nul\r\n");
        sb.Append($"for /f \"usebackq delims==\" %%v in ({names}) do set \"%%v=\"\r\n");
        sb.Append($"del {names}\r\n");
        sb.Append($"set \"{StartedFromVariable}=\"\r\n");
        sb.Append($"set \"{ExtractVariable}=%~dp0{RuntimeName}\"\r\n");
        sb.Append($"start \"\" \"%~dp0{ExeName}\" /resume {IsolatedSwitch}\r\n");
        return sb.ToString();
    }

    [SupportedOSPlatform("windows")]
    private static void WriteResumeScript(string home)
        => File.WriteAllText(Path.Combine(home, ResumeName),
            ResumeScript(Environment.SystemDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.Windows)),
            Encoding.ASCII);
}
