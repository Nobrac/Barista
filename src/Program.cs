using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Barista.Services;

namespace Barista;

/// <summary>
/// The entry point, in front of WPF's own.
///
/// Nothing in <see cref="Main"/> may touch a WPF type: WPF loads native DLLs
/// that a single-file exe has just unpacked into the user's %TEMP%. The first
/// start therefore only makes the protected copy and starts that. See
/// <see cref="ProtectedCopy"/>.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // An ordinary build, many files in bin\: there is nothing to copy as
        // one file, and nothing is unpacked either.
        if (!IsSingleFile() || ProtectedCopy.IsIsolated())
            return RunWizard();

        try
        {
            if (args.Contains(ProtectedCopy.IsolatedSwitch, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"The protected copy was not started the way it should be ({Environment.ProcessPath}).");

            ProtectedCopy.StartCopy(args);
            return 0;
        }
        catch (Exception ex)
        {
            // Not a fallback to running from here: that is the situation the
            // copy exists to avoid, and it would happen without a word.
            MessageBoxW(0,
                "Barista runs from a folder only administrators can change, and could not set "
                + $"that up:\n\n{ex.Message}\n\nFolder: {ProtectedCopy.Root}\n\nNothing was installed.",
                "Barista", MB_ICONERROR);
            return 1;
        }
    }

    // Its own method, not inlined, so that App is not loaded before it is called.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWizard()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

#pragma warning disable IL3000 // empty in a single-file exe: exactly the question
    private static bool IsSingleFile() => typeof(Program).Assembly.Location.Length == 0;
#pragma warning restore IL3000

    private const uint MB_ICONERROR = 0x10;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int MessageBoxW(nint hWnd, string text, string caption, uint type);
}
